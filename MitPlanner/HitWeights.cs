using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MitPlanner;

public enum DamageKind { Unknown, Physical, Magical, Other }

/// <summary>How hard one hit lands: median share of max HP before mitigation, how many it hits, its damage type.</summary>
public sealed record HitInfo(float Raw, float Targets, bool TankOnly, DamageKind Kind);

/// <summary>
/// "How hard each mechanic hits" (the owner, Dec 20 2026: "All mits should be weighted by how hard it hits").
/// Read from hitweights.json (tools/build_hit_weights.py, from FFLogs top kills), keyed by territory and
/// timeline line ("Killer Voice#1"). Plans weigh each hit by it: where cooldowns can't cover every hit, the
/// heavy ones get them. A hit with no data gets an [Estimate] by its type (<see cref="Default"/>).
/// The table also tags heavy hits cactbot left untagged (<see cref="DerivedTags"/>).
/// </summary>
public sealed class HitWeights
{
    public static readonly HitWeights Empty = new("", new());

    public string Source { get; }
    private readonly Dictionary<uint, Dictionary<string, HitInfo>> fights;

    private HitWeights(string source, Dictionary<uint, Dictionary<string, HitInfo>> fights)
    {
        Source = source;
        this.fights = fights;
    }

    public bool Has(uint territory) => fights.ContainsKey(territory);
    public int Count => fights.Values.Sum(f => f.Count);

    public static HitWeights Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var source = root.TryGetProperty("source", out var s) ? s.GetString() ?? "" : "";
        var result = new Dictionary<uint, Dictionary<string, HitInfo>>();
        if (root.TryGetProperty("fights", out var fs))
            foreach (var f in fs.EnumerateObject())
            {
                if (!uint.TryParse(f.Name, out var territory) || !f.Value.TryGetProperty("hits", out var hits)) continue;
                var map = new Dictionary<string, HitInfo>(StringComparer.Ordinal);
                foreach (var h in hits.EnumerateObject())
                {
                    var v = h.Value;
                    var kind = (v.TryGetProperty("type", out var ty) ? ty.GetString() : null) switch
                    {
                        "physical" => DamageKind.Physical,
                        "magical" => DamageKind.Magical,
                        "other" => DamageKind.Other,
                        _ => DamageKind.Unknown,
                    };
                    map[h.Name] = new HitInfo(
                        v.TryGetProperty("raw", out var r) ? (float)r.GetDouble() : 0,
                        v.TryGetProperty("targets", out var t) ? (float)t.GetDouble() : 0,
                        v.TryGetProperty("tankOnly", out var to) && to.GetBoolean(),
                        kind);
                }
                result[territory] = map;
            }
        return new HitWeights(source, result);
    }

    private static readonly Regex Paren = new(@"\s*\([^)]*\)", RegexOptions.Compiled);
    private static string Base(string label) => Paren.Replace(label, "").Trim();

    /// <summary>
    /// The hit for a timeline line: by its key, else the nearest weighted line with the same name (minus any
    /// "(castbar)"-style note) from 0.5s before to 3.5s after it (a cast-bar line comes before its hit).
    /// </summary>
    public HitInfo? For(uint territory, Timeline timeline, TimelineEvent ev)
    {
        if (!fights.TryGetValue(territory, out var map)) return null;
        if (map.TryGetValue(ev.Key, out var hit)) return hit;
        var name = Base(ev.Label);
        HitInfo? best = null;
        var bestGap = float.MaxValue;
        foreach (var e in timeline.Events)
        {
            var gap = e.Time - ev.Time;
            if (gap < -0.5f || gap > 3.5f || e == ev || Base(e.Label) != name) continue;
            if (map.TryGetValue(e.Key, out var h) && Math.Abs(gap) < bestGap) { best = h; bestGap = Math.Abs(gap); }
        }
        return best;
    }

    /// <summary>
    /// Tags for heavy hits the table shows but cactbot left untagged: on 6+ players at 30%+ of max HP a raid-wide,
    /// on 3-5 players at 50%+ a stack, tanks only at 60%+ a tank buster (both tanks: shared). Only for labels with
    /// no tag (or cactbot's "mechanic"); curated tags and your own always win. Skipped when a tagged line of the
    /// same name lands within 3.5s (a tagged cast bar for the same hit).
    /// </summary>
    public Dictionary<string, MechanicType> DerivedTags(uint territory, Timeline timeline, Func<string, MechanicType> current,
        Func<string, bool> curated)
    {
        var tags = new Dictionary<string, MechanicType>(StringComparer.Ordinal);
        if (!fights.TryGetValue(territory, out var map)) return tags;
        foreach (var e in timeline.Events)
        {
            if (e.Hidden || !map.TryGetValue(e.Key, out var h)) continue;
            var now = current(e.Label);
            if (now is not (MechanicType.Other or MechanicType.Mechanic) || curated(e.Label)) continue;
            MechanicType? type =
                h.TankOnly && h.Raw >= 0.6f ? (h.Targets >= 2 ? MechanicType.SharedTankBuster : MechanicType.TankBuster)
                : h.Targets >= 6 && h.Raw >= 0.3f ? MechanicType.Raidwide
                : h.Targets >= 3 && h.Raw >= 0.5f ? MechanicType.Stack
                : null;
            if (type == null) continue;
            var name = Base(e.Label);
            var castbar = timeline.Events.Any(x => x != e && Base(x.Label) == name && Math.Abs(x.Time - e.Time) <= 3.5f &&
                                                   current(x.Label) is not (MechanicType.Other or MechanicType.Mechanic));
            if (castbar) continue;
            if (!tags.TryGetValue(e.Label, out var have) || type.Value.Rank() < have.Rank()) tags[e.Label] = type.Value;
        }
        return tags;
    }

    /// <summary>[Estimate] Share of max HP for a hit with no data, by type: what plans weigh it at.</summary>
    public static float Default(MechanicType type) => type switch
    {
        MechanicType.TankBuster or MechanicType.SharedTankBuster => 1.0f,
        MechanicType.Raidwide => 0.6f,
        MechanicType.Stack => 0.4f,
        _ => 0.3f,
    };

    /// <summary>
    /// How much of a hit a mit takes off, for its damage type: Feint 10% physical / 5% magical, Addle the reverse,
    /// Dark Missionary / Heart of Light 5% / 10%, Magick Barrier magic only, Dark Mind 10% / 20%. Others: their value.
    /// An unknown or "other" type counts the average of the two.
    /// </summary>
    public static float Effect(uint actionId, DamageKind kind, float value)
    {
        (float Phys, float Magic)? split = actionId switch
        {
            DpsKits.Feint => (0.10f, 0.05f),
            DpsKits.Addle => (0.05f, 0.10f),
            16471 or 16160 => (0.05f, 0.10f),   // Dark Missionary, Heart of Light
            DpsKits.MagickBarrier => (0f, 0.10f),
            3634 => (0.10f, 0.20f),             // Dark Mind
            _ => null,
        };
        if (split is not { } s) return value;
        return kind switch
        {
            DamageKind.Physical => s.Phys,
            DamageKind.Magical => s.Magic,
            _ => (s.Phys + s.Magic) / 2,
        };
    }
}
