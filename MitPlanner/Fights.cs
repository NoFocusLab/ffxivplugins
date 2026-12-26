using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lumina.Excel.Sheets;

namespace MitPlanner;

/// <summary>
/// Every fight cactbot has a timeline for, from the bundle built by
/// .github/scripts/sync_cactbot.py (refreshed weekly by CI). Only the small index is read at
/// startup; each fight's timeline is unpacked and parsed the first time it's needed.
/// Default tags = cactbot trigger responses, then <see cref="CuratedFights"/> on top, then hit sizes and
/// <see cref="MechanicsLibrary"/> for what's still untagged. Learned tags and your own edits go on top in game.
/// </summary>
public static class Fights
{
    private const string BundleResource = "MitPlanner.Timelines.cactbot.zip";

    // Timelines we built ourselves from Combat Recorder logs (tools/build_timeline.py) for fights
    // cactbot has none for. Embedded as MitPlanner.Learned.<territory>.txt / .json; only entries
    // marked "trusted" (every boss seen dying at least twice) are used.
    private const string LearnedPrefix = "learned/";
    private const string LearnedResource = "MitPlanner.Learned.";

    private static readonly Lazy<IReadOnlyList<FightDefinition>> AllLazy = new(LoadIndex);
    private static readonly Dictionary<uint, Timeline> Cache = new();

    public static IReadOnlyList<FightDefinition> All => AllLazy.Value;

    public static FightDefinition? ForTerritory(uint territoryId) =>
        All.FirstOrDefault(f => f.TerritoryId == territoryId);

    public static Timeline Load(FightDefinition fight)
    {
        lock (Cache)
        {
            if (Cache.TryGetValue(fight.TerritoryId, out var t)) return t;
            t = Timeline.Parse(fight.Name, fight.Path.StartsWith(LearnedPrefix)
                ? ReadLearned(fight.Path[LearnedPrefix.Length..] + ".txt")
                : ReadEntry($"timelines/{fight.Path}.txt"));
            AddNameTags(fight, t);
            AddHitTags(fight, t);
            AddLibraryTags(fight, t);
            Cache[fight.TerritoryId] = t;
            return t;
        }
    }

    // ================================================================ hit sizes

    /// <summary>
    /// How hard each hit lands (share of max HP), from public top FFLogs kills: bundled as Data/hitweights.json
    /// (built by tools/build_hit_weights.py). A hitweights.json in this plugin's settings folder overrides it.
    /// Fights with no data weigh hits by type (<see cref="HitWeights.Default"/>).
    /// </summary>
    public const string HitWeightsFile = "hitweights.json";
    private const string HitWeightsResource = "MitPlanner.Data.hitweights.json";
    private static readonly Lazy<HitWeights> WeightsLazy = new(LoadWeights);
    public static HitWeights Weights => WeightsLazy.Value;

    private const string PressesResource = "MitPlanner.Data.healerpresses.json";
    private static readonly Lazy<HealerPresses> PressesLazy = new(LoadPresses);
    /// <summary>What top healers press on each big hit (bundled table); healer plans start from it.</summary>
    public static HealerPresses Presses => PressesLazy.Value;

    private static HealerPresses LoadPresses()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PressesResource)
                ?? throw new FileNotFoundException($"Missing embedded {PressesResource}");
            using var reader = new StreamReader(stream);
            return HealerPresses.Parse(reader.ReadToEnd());
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Healer presses: no table; healer plans go by hit size alone.");
            return HealerPresses.Empty;
        }
    }

    private static HitWeights LoadWeights()
    {
        var path = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), HitWeightsFile);
        try
        {
            if (File.Exists(path))
            {
                var local = HitWeights.Parse(File.ReadAllText(path));
                Plugin.Log.Info($"Hit sizes: {local.Count} hits from {path} (overrides the bundled table; {local.Source}).");
                return local;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Hit sizes: couldn't read {path}; using the bundled table.");
        }
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(HitWeightsResource)
                ?? throw new FileNotFoundException($"Missing embedded {HitWeightsResource}");
            using var reader = new StreamReader(stream);
            var w = HitWeights.Parse(reader.ReadToEnd());
            Plugin.Log.Info($"Hit sizes: {w.Count} hits from the bundled table ({w.Source}); other fights weigh hits by type.");
            return w;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Hit sizes: no table; plans weigh hits by type (estimates).");
            return HitWeights.Empty;
        }
    }

    /// <summary>Tags for heavy hits cactbot left untagged (see <see cref="HitWeights.DerivedTags"/>). Your edits still win.</summary>
    private static void AddHitTags(FightDefinition fight, Timeline timeline)
    {
        try
        {
            if (!Weights.Has(fight.TerritoryId)) return;
            var derived = Weights.DerivedTags(fight.TerritoryId, timeline,
                label => fight.DefaultTags.TryGetValue(label, out var t) ? t : MechanicType.Other,
                label => CuratedFights.ByTerritory.TryGetValue(fight.TerritoryId, out var c) && c.Tags.ContainsKey(label));
            foreach (var (label, type) in derived) fight.DefaultTags[label] = type;
            if (derived.Count > 0)
                Plugin.Log.Info($"{fight.Name}: {derived.Count} tags from hit sizes: " +
                                string.Join(", ", derived.Select(d => $"{d.Key} = {d.Value}")));
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Hit-size tagging failed for {fight.Name}");
        }
    }

    // ================================================================ mechanics library

    private const string LibraryResource = "MitPlanner.Data.mechanics.json";
    private static readonly Lazy<MechanicsLibrary> LibraryLazy = new(LoadLibrary);

    private static MechanicsLibrary LoadLibrary()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(LibraryResource)
                ?? throw new FileNotFoundException($"Missing embedded {LibraryResource}");
            using var reader = new StreamReader(stream);
            return MechanicsLibrary.Parse(reader.ReadToEnd());
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Mechanics library: couldn't load it; lines cactbot left untagged stay untagged.");
            return MechanicsLibrary.Empty;
        }
    }

    /// <summary>Last, so it only fills lines that nothing else tagged.</summary>
    private static void AddLibraryTags(FightDefinition fight, Timeline timeline)
    {
        try
        {
            var duty = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(fight.TerritoryId)?.ContentFinderCondition.RowId ?? 0;
            var added = LibraryLazy.Value.Tags(timeline, duty, fight.DefaultTags.ContainsKey);
            foreach (var (label, type) in added)
            {
                fight.DefaultTags[label] = type;
                fight.LibraryLabels.Add(label);
            }
            if (added.Count > 0) Plugin.Log.Info($"{fight.Name}: {added.Count} tags from the mechanics library");
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Library tagging failed for {fight.Name}");
        }
    }

    // ================================================================ bundle

    private sealed class IndexEntry
    {
        public uint territory { get; set; }
        public string zoneKey { get; set; } = "";
        public string path { get; set; } = "";
        public string category { get; set; } = "";
        public Dictionary<string, string> tags { get; set; } = new();
        public Dictionary<string, List<string>> triggerIds { get; set; } = new();
        public Dictionary<string, string> headMarkers { get; set; } = new();
    }

    private static string ReadEntry(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(BundleResource)
            ?? throw new FileNotFoundException($"Missing embedded {BundleResource}");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var entry = zip.GetEntry(name) ?? throw new FileNotFoundException($"{name} not in timeline bundle");
        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private static string ReadLearned(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(LearnedResource + name)
            ?? throw new FileNotFoundException($"Missing learned timeline {name}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed class LearnedEntry
    {
        public uint territory { get; set; }
        public string zoneKey { get; set; } = "";
        public Dictionary<string, string> tags { get; set; } = new();
        public Dictionary<string, List<string>> triggerIds { get; set; } = new();
        public bool trusted { get; set; }
    }

    private static IEnumerable<IndexEntry> LearnedIndex(HashSet<uint> covered)
    {
        var asm = Assembly.GetExecutingAssembly();
        foreach (var res in asm.GetManifestResourceNames().Where(n => n.StartsWith(LearnedResource) && n.EndsWith(".json")))
        {
            LearnedEntry? e = null;
            try { e = JsonSerializer.Deserialize<LearnedEntry>(ReadLearned(res[LearnedResource.Length..])); }
            catch (Exception ex) { Plugin.Log.Warning(ex, $"Bad learned timeline index {res}"); }
            if (e == null || !e.trusted || covered.Contains(e.territory)) continue;
            yield return new IndexEntry
            {
                territory = e.territory, zoneKey = e.zoneKey, path = LearnedPrefix + e.territory,
                category = "Learned", tags = e.tags, triggerIds = e.triggerIds,
            };
        }
    }

    private static IReadOnlyList<FightDefinition> LoadIndex()
    {
        List<IndexEntry> index;
        try
        {
            index = JsonSerializer.Deserialize<List<IndexEntry>>(ReadEntry("index.json")) ?? new();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Couldn't read the timeline bundle");
            return Array.Empty<FightDefinition>();
        }
        index.AddRange(LearnedIndex(index.Select(e => e.territory).ToHashSet()).ToList());

        var fights = new List<FightDefinition>(index.Count);
        foreach (var e in index)
        {
            var tags = new Dictionary<string, MechanicType>(StringComparer.Ordinal);
            foreach (var (label, type) in e.tags)
                if (Enum.TryParse<MechanicType>(type, out var t)) tags[label] = t;

            IReadOnlyDictionary<string, uint>? markers = null;
            if (CuratedFights.ByTerritory.TryGetValue(e.territory, out var curated))
            {
                foreach (var (label, t) in curated.Tags) tags[label] = t;
                markers = curated.HeadMarkers;
            }

            var triggerIds = new Dictionary<MechanicType, uint[]>();
            foreach (var (type, ids) in e.triggerIds)
                if (Enum.TryParse<MechanicType>(type, out var t))
                    triggerIds[t] = ids.Select(i => uint.TryParse(i, NumberStyles.HexNumber, null, out var n) ? n : 0).Where(n => n != 0).ToArray();
            var markerKinds = new Dictionary<uint, MechanicType>();
            foreach (var (id, type) in e.headMarkers)
                if (uint.TryParse(id, NumberStyles.HexNumber, null, out var n) && Enum.TryParse<MechanicType>(type, out var t))
                    markerKinds[n] = t;

            fights.Add(new FightDefinition(e.territory, GameName(e.territory, e.zoneKey), e.category, e.path, tags, markers,
                triggerIds, markerKinds, SyncLevel(e.territory)));
        }

        // Newest expansion first, then by content type and name.
        return fights
            .OrderByDescending(f => ExpansionOrder(f.Path))
            .ThenBy(f => f.Category, StringComparer.Ordinal)
            .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// cactbot triggers often fire on a cast id while the timeline syncs on the damage id (a
    /// different action with the same name). Fill untagged lines whose label matches the NAME of a
    /// trigger's ability. Runs once per fight, at first load. Curated tags were applied before.
    /// </summary>
    private static void AddNameTags(FightDefinition fight, Timeline timeline)
    {
        if (fight.TriggerIds == null || fight.TriggerIds.Count == 0) return;
        try
        {
            var actions = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>(Dalamud.Game.ClientLanguage.English);
            var byName = new Dictionary<string, MechanicType>(StringComparer.OrdinalIgnoreCase);
            foreach (var (type, ids) in fight.TriggerIds)
                foreach (var id in ids)
                {
                    var name = actions.GetRowOrDefault(id)?.Name.ExtractText();
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (!byName.TryGetValue(name, out var have) || type.Rank() < have.Rank()) byName[name] = type;
                }

            var added = 0;
            foreach (var label in timeline.Events.Where(e => !e.Hidden).Select(e => e.Label).Distinct())
            {
                if (fight.DefaultTags.ContainsKey(label)) continue;
                foreach (var part in LabelParts(label))
                {
                    if (!byName.TryGetValue(part, out var type)) continue;
                    fight.DefaultTags[label] = type;
                    added++;
                    break;
                }
            }
            if (added > 0) Plugin.Log.Info($"{fight.Name}: {added} more tags matched by ability name");
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Name tagging failed for {fight.Name}");
        }
    }

    /// <summary>"Brutal Burn (damage)" -> "Brutal Burn"; "Grand Entrance x8" -> "Grand Entrance"; "A/B" -> A, B.</summary>
    private static IEnumerable<string> LabelParts(string label)
    {
        var clean = Regex.Replace(label, @"\s*\([^)]*\)", "");
        foreach (var part in clean.Split('/'))
        {
            var p = Regex.Replace(part, @"(\s+x\d+|\s+\d+|\?)\s*$", "").Trim();
            if (p.Length > 0) yield return p;
        }
    }

    private static int ExpansionOrder(string path) =>
        int.TryParse(path.Split('-')[0], out var n) ? n : 0;

    /// <summary>
    /// The duty's name from game data (Duty Finder name, so "(Savage)"/"(Extreme)" are kept),
    /// falling back to the zone's place name, then to cactbot's zone key split into words.
    /// </summary>
    private static string GameName(uint territory, string zoneKey)
    {
        try
        {
            var row = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory);
            if (row is { } tt)
            {
                var duty = tt.ContentFinderCondition.ValueNullable?.Name.ExtractText();
                if (!string.IsNullOrWhiteSpace(duty)) return Capitalize(duty);
                var place = tt.PlaceName.ValueNullable?.Name.ExtractText();
                if (!string.IsNullOrWhiteSpace(place)) return Capitalize(place);
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"No game name for zone {territory}");
        }
        return Regex.Replace(zoneKey, "(?<=[a-z0-9])(?=[A-Z])", " ");
    }

    /// <summary>The duty's level sync from the Duty Finder entry (0 if none / not a duty).</summary>
    private static int SyncLevel(uint territory)
    {
        try
        {
            var tt = Plugin.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory);
            return tt?.ContentFinderCondition.ValueNullable?.ClassJobLevelSync ?? 0;
        }
        catch (Exception) { return 0; }
    }

    // Duty names start lower-case in game data ("the Cinder Drift").
    private static string Capitalize(string s) => char.ToUpperInvariant(s[0]) + s[1..];
}
