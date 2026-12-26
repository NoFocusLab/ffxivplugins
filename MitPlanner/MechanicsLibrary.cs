using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MitPlanner;

/// <summary>
/// What each boss ability does, from BossMod Reborn's fight modules (Data/mechanics.json, built by
/// .github/scripts/sync_mechanics.py; license text inside the file and in THIRD_PARTY_NOTICES.md).
/// It only fills timeline lines nothing else tagged. No game types here: MitPlanner.Check links it.
/// </summary>
public sealed class MechanicsLibrary
{
    private sealed record Ability(uint Id, string Name, MechanicType Type);
    private sealed record Module(uint[] Duties, Ability[] Abilities);

    private readonly Dictionary<uint, (MechanicType Type, Module Module)> byId = new();
    private readonly List<Module> modules = new();

    public static MechanicsLibrary Empty => new();

    public static MechanicsLibrary Parse(string json)
    {
        var library = new MechanicsLibrary();
        using var doc = JsonDocument.Parse(json);
        foreach (var fight in doc.RootElement.GetProperty("fights").EnumerateArray())
        {
            var abilities = new List<Ability>();
            foreach (var a in fight.GetProperty("actions").EnumerateArray())
            {
                // Mit Planner has no Spread: like cactbot's spread call-outs, it's a movement mechanic.
                var kind = a.GetProperty("kind").GetString();
                if (kind == "Spread") kind = nameof(MechanicType.Mechanic);
                if (Enum.TryParse<MechanicType>(kind, out var type))
                    abilities.Add(new Ability(a.GetProperty("id").GetUInt32(), a.GetProperty("name").GetString() ?? "", type));
            }
            var module = new Module(fight.GetProperty("duties").EnumerateArray().Select(d => d.GetUInt32()).ToArray(), abilities.ToArray());
            library.modules.Add(module);
            foreach (var a in module.Abilities)
                if (!library.byId.TryGetValue(a.Id, out var have) || a.Type.Rank() < have.Type.Rank())
                    library.byId[a.Id] = (a.Type, module);
        }
        return library;
    }

    /// <summary>
    /// Tags for the timeline's untagged lines: by the line's ability ids, else by ability name among this fight's
    /// modules (those that know one of its ids, plus those of the same duty). "Enrage" lines are left alone:
    /// the library calls them raid-wides and no mit saves one.
    /// </summary>
    /// <param name="duty">The fight's ContentFinderCondition row (0 if not known).</param>
    /// <param name="tagged">Whether a label already has a tag.</param>
    public Dictionary<string, MechanicType> Tags(Timeline timeline, uint duty, Func<string, bool> tagged)
    {
        var lines = new Dictionary<string, HashSet<uint>>(StringComparer.Ordinal);
        foreach (var e in timeline.Events)
        {
            if (e.Hidden) continue;
            if (!lines.TryGetValue(e.Label, out var ids)) lines[e.Label] = ids = new HashSet<uint>();
            if (e.IdPattern != null) ids.UnionWith(Ids(e.IdPattern));
        }

        var mine = new HashSet<Module>(ReferenceEqualityComparer.Instance);
        foreach (var id in lines.Values.SelectMany(v => v))
            if (byId.TryGetValue(id, out var known)) mine.Add(known.Module);
        if (duty != 0) mine.UnionWith(modules.Where(m => m.Duties.Contains(duty)));

        var byName = new Dictionary<string, MechanicType>(StringComparer.Ordinal);
        foreach (var a in mine.SelectMany(m => m.Abilities))
        {
            var name = Plain(a.Name);
            if (name.Length > 0 && (!byName.TryGetValue(name, out var have) || a.Type.Rank() < have.Rank())) byName[name] = a.Type;
        }

        var tags = new Dictionary<string, MechanicType>(StringComparer.Ordinal);
        foreach (var (label, ids) in lines)
        {
            if (tagged(label) || label.Contains("enrage", StringComparison.OrdinalIgnoreCase)) continue;
            var types = ids.Where(byId.ContainsKey).Select(i => byId[i].Type).ToList();
            if (types.Count > 0) tags[label] = types.MinBy(t => t.Rank());
            else if (byName.TryGetValue(Plain(label), out var type)) tags[label] = type;
        }
        return tags;
    }

    /// <summary>The ids a line syncs on. Almost always a plain list; "4A9[67]" forms are matched against every id.</summary>
    private IEnumerable<uint> Ids(Regex pattern)
    {
        var text = pattern.ToString();
        var parts = text["^(?:".Length..^")$".Length].Split('|');
        var ids = new List<uint>(parts.Length);
        foreach (var part in parts)
        {
            if (!uint.TryParse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id))
                return byId.Keys.Where(k => pattern.IsMatch(k.ToString("X", CultureInfo.InvariantCulture)));
            ids.Add(id);
        }
        return ids;
    }

    /// <summary>"P1LightOfJudgmentAOE", "Light of Judgment x2" and the like, down to bare letters.</summary>
    private static string Plain(string name)
    {
        name = Regex.Replace(name, @"\([^)]*\)|\s+x\d.*", "");
        name = Regex.Replace(name, @"(AOE|Visual|Ability|Cast|First|Rest|\d+)+$", "");
        return Regex.Replace(name.ToLowerInvariant(), "[^a-z]", "");
    }
}
