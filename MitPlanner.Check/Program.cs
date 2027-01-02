using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MitPlanner.Check;

/// <summary>
/// Offline check of Mit Planner's generated plans (see README.md). For every fight checked and
/// every tank job, both tanks' Default plans are generated with the plugin's own code, then:
///   - the cooldown check (PlanCheck) must find no conflicts: nothing double-booked, recasts and charges respected;
///   - coverage: no buster is left without a heavy mit (Big/Rampart) when one could have been planned,
///     and no raid-wide without Reprisal / party mit when one could have been planned.
/// Healer plans (HealerCoverage): at 100 and at the older sync levels, no double-booked cooldown or gauge stack, nothing
/// pressed without what has to go first, heals after their hit, and no hit short of mits that were available.
/// Exit code 1 if anything fails. Current-tier fights with no buster tagged are reported as warnings.
/// </summary>
public static class Program
{
    /// <summary>Current tier, patch 7.55: AAC Heavyweight (Savage) and the Dawntrail extremes, newest first.</summary>
    public static readonly uint[] CurrentTier = { 1321, 1323, 1325, 1327, 1362, 1308, 1306, 1296, 1271 };

    private const int Level = 100;

    private static bool CoverageCases()
    {
        IEnumerable<(string Name, float Left)> Status(string name, float left) => new[] { (name, left) };
        bool Covers(uint action, bool done, float hit, params IEnumerable<(string Name, float Left)>[] on) => PlanCoverage.Confirmed(action, done, hit, on);
        var ok = !Covers(7432, false, 2, Status("Divine Benison", 10)) &&
                 !Covers(7432, true, 2, Status("Divine Benison", 1)) &&
                 !Covers(7432, true, 2, Status("Divine Benison", 0)) &&
                 !Covers(7432, true, 2, Status("", 0)) &&
                 !Covers(16536, true, 2, Status("Temperance", 10), Status("", 0)) &&
                 !Covers(16534, true, 2, Status("Afflatus Rapture", 10)) &&
                  Covers(7432, true, 2, Status("Divine Benison", 10)) &&
                  Covers(186, true, 2, Status("Galvanize", 10), Status("Galvanize", 12));
        Console.WriteLine($"Observed mitigation coverage (8 cases): {(ok ? "PASS" : "FAIL")}");
        return ok;
    }

    private sealed class ResourceTestEnv : IPlanEnv
    {
        public int MaxCharges(uint id) => 1;
        public float PressBefore(PlanEntry p) => p.LeadSeconds;
    }

    private static bool OathCases()
    {
        var tl = Timeline.Parse("oath test", "10 \"Early\"\n30 \"First\"\n32 \"Second\"\n35 \"--untargetable--\"\n55 \"--targetable--\"\n60 \"After\"\n76 \"Enough\"");
        var cat = new[] { new CatalogEntry(3542, "Sheltron", 0, 35, 5, false), new CatalogEntry(7382, "Intervention", 0, 62, 10, true) };
        PlanEntry E(string label, uint id = 3542, TargetCondition condition = TargetCondition.Always) => new() { EventKey = label + "#1", ActionId = id, LeadSeconds = 0, Condition = condition };
        var env = new ResourceTestEnv();
        bool HasOath(PlanEntry[] es, PlanEntry e) => PlanCheck.Run(tl, es, cat, env).TryGetValue(e.Id, out var c) && c.Gauge == "Oath (estimate)";
        var early = E("Early"); var first = E("First", 3542, TargetCondition.IfTargeted);
        var sent = E("First", 7382, TargetCondition.IfNotTargeted); var second = E("Second", 7382);
        var after = E("After"); var enough = E("Enough");
        var ok = HasOath(new[] { early }, early) &&
                 PlanCheck.Run(tl, new[] { first, sent }, cat, env).Count == 0 &&
                 HasOath(new[] { first, second }, second) &&
                 HasOath(new[] { first, after }, after) &&
                 PlanCheck.Run(tl, new[] { first, enough }, cat, env).Count == 0 &&
                 PlanCheck.Run(tl, new[] { early }, Array.Empty<CatalogEntry>(), env).Count == 0;
        Console.WriteLine($"Paladin Oath planning (6 cases): {(ok ? "PASS" : "FAIL")}");
        return ok;
    }

    private static bool PendingWindowCases()
    {
        var ok = true;
        foreach (var headsUp in new[] { 0, 1, 3, 10 })
        {
            var assessed = Shared.PendingMitigation.AssessWindow(1.9, 4.9, headsUp, 0);
            Console.WriteLine($"Pending 4.9s hit, 1.9s due, heads-up {headsUp}: {(assessed ? "PASS" : "FAIL")}");
            ok &= assessed && Shared.PendingMitigation.DisplayWindow(1.9, headsUp) == (headsUp >= 3);
            var raid = Shared.PendingMitigation.AssessWindow(1.5, 4.5, headsUp, 0);
            Console.WriteLine($"Pending 4.5s raid, 1.5s due, heads-up {headsUp}: {(raid ? "PASS" : "FAIL")}");
            ok &= raid && Shared.PendingMitigation.DisplayWindow(1.5, headsUp) == (headsUp >= 3);
        }
        ok &= !Shared.PendingMitigation.AssessWindow(8, 11, 0, 0);
        return ok;
    }

    public static int Main(string[] args)
    {
        if (args.Contains("--pending-window-only")) return PendingWindowCases() ? 0 : 1;
        if (!PendingWindowCases()) return 1;
        var cmd = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "check";
        var md = args.Contains("--md");
        var all = args.Contains("--all");
        var verbose = args.Contains("--verbose");
        var only = args.SkipWhile(a => a != "--fight").Skip(1).FirstOrDefault();
        var weightsPath = args.SkipWhile(a => a != "--weights").Skip(1).FirstOrDefault();
        if (cmd != "check")
        {
            Console.Error.WriteLine("Usage: check [--md] [--all] [--every] [--no-library] [--verbose] [--fight <territory>] [--weights <hitweights.json> | --no-weights]");
            return 2;
        }

        if (!CoverageCases() || !OathCases()) return 1;
        var root = FindRoot();
        var fights = LoadFights(root);
        var data = LoadActions(Path.Combine(root, "MitPlanner.Check", "mit_actions.json"));
        // Hit sizes (the plugin's bundled table unless --weights or --no-weights): weigh hits, tag heavy untagged ones.
        weightsPath ??= args.Contains("--no-weights") ? null : Path.Combine(root, "MitPlanner", "Data", "hitweights.json");
        var weights = weightsPath != null && File.Exists(weightsPath) ? HitWeights.Parse(File.ReadAllText(weightsPath)) : HitWeights.Empty;
        Console.WriteLine(weights.Count > 0 ? $"Hit sizes: {weights.Count} hits ({weights.Source})" : "Hit sizes: none (estimates by type)");

        IEnumerable<(FightDefinition Fight, bool Current)> todo = fights
            .Where(f => CurrentTier.Contains(f.Fight.TerritoryId) ||
                        (all && f.Fight.Path.StartsWith("07-dt/") && (f.Fight.Path.Contains("/raid/r") && f.Fight.Path.EndsWith("s") ||
                                                                       f.Fight.Path.Contains("-ex"))))
            .Select(f => (f.Fight, CurrentTier.Contains(f.Fight.TerritoryId)))
            .OrderBy(f => f.Item2 ? Array.IndexOf(CurrentTier, f.Fight.TerritoryId) : 100)
            .ThenByDescending(f => f.Fight.TerritoryId);
        if (args.Contains("--every")) todo = fights.Select(f => (f.Fight, CurrentTier.Contains(f.Fight.TerritoryId)));
        var library = args.Contains("--no-library") ? MechanicsLibrary.Empty
            : MechanicsLibrary.Parse(File.ReadAllText(Path.Combine(root, "MitPlanner", "Data", "mechanics.json")));
        if (only != null) todo = todo.Where(f => f.Fight.TerritoryId.ToString() == only);

        var failures = new List<string>();
        var warnings = new List<string>();
        var table = new List<string[]>();
        var dpsTable = new List<string[]>();
        var healerTable = new List<string[]>();
        var pressesPath = Path.Combine(root, "MitPlanner", "Data", "healerpresses.json");
        var presses = args.Contains("--no-presses") ? HealerPresses.Empty : HealerPresses.Parse(File.ReadAllText(pressesPath));
        foreach (var (fight, current) in todo)
        {
            var timeline = Timeline.Parse(fight.Name, fights.First(f => f.Fight == fight).Text);
            MechanicType Tag(string label) => fight.DefaultTags.TryGetValue(label, out var t) ? t : MechanicType.Other;
            var derived = weights.DerivedTags(fight.TerritoryId, timeline, Tag,
                label => CuratedFights.ByTerritory.TryGetValue(fight.TerritoryId, out var c) && c.Tags.ContainsKey(label));
            foreach (var (label, type) in derived) fight.DefaultTags[label] = type;
            if (verbose && derived.Count > 0)
                Console.WriteLine($"{fight.Name}: tagged from hit sizes: {string.Join(", ", derived.Select(d => $"{d.Key} = {d.Value}"))}");
            // As the plugin, but without game data: no duty, so names are matched only in modules that share an id.
            var fromLibrary = library.Tags(timeline, 0, fight.DefaultTags.ContainsKey);
            foreach (var (label, type) in fromLibrary) fight.DefaultTags[label] = type;
            if (verbose && fromLibrary.Count > 0)
                Console.WriteLine($"{fight.Name}: tagged from the library: {string.Join(", ", fromLibrary.Select(d => $"{d.Key} = {d.Value}"))}");
            var ctx = new PlanContext(Tag, 3f, new OfflineEnv(data, Level), Level, PartyMakeup.Unknown,
                weights.Has(fight.TerritoryId) ? e => weights.For(fight.TerritoryId, timeline, e) : null, presses,
                weights.Has(fight.TerritoryId) ? e => weights.Near(fight.TerritoryId, e, Tag(e.Label)) : null);
            var nBusters = PlanGenerator.FirstPass(ctx, timeline, MechanicType.TankBuster).Count +
                           PlanGenerator.FirstPass(ctx, timeline, MechanicType.SharedTankBuster).Count;
            if (nBusters == 0 && current) warnings.Add($"{fight.Name} ({fight.TerritoryId}): no mechanic tagged as a tank buster.");
            // Curated labels that no longer match the timeline (cactbot renamed a line): the tag does nothing.
            if (CuratedFights.ByTerritory.TryGetValue(fight.TerritoryId, out var curated))
                foreach (var label in curated.Tags.Keys.Where(l => timeline.Events.All(e => e.Label != l)))
                    warnings.Add($"{fight.Name} ({fight.TerritoryId}): curated label \"{label}\" isn't in the timeline any more.");

            foreach (var job in TankKits.Jobs)
            {
                var kit = TankKits.For(job)!;
                var abbr = Abbr(job);
                var catalog = data.Catalog(abbr, Level);
                var pair = PlanGenerator.GenerateTankPair(ctx, fight, timeline, kit, catalog);
                for (var r = 0; r < 2; r++)
                {
                    var conflicts = PlanCheck.Run(timeline, pair.Plans[r], catalog, ctx.Env);
                    foreach (var c in conflicts.Values)
                        failures.Add($"{fight.Name} {abbr} {(r == 0 ? "MT" : "OT")}: {catalog.First(x => x.ActionId == c.Entry.ActionId).Name} on {c.Entry.EventKey} " +
                                     $"at {c.PlannedAt:0.0}s, back only at {c.ReadyAt:0.0}s");
                }
                // Same checks with two regen healers (the comp that changes tank raid-wide plans).
                var regen = ctx with { Party = new PartyMakeup(true, false, true) };
                var rpair = PlanGenerator.GenerateTankPair(regen, fight, timeline, kit, catalog);
                for (var r = 0; r < 2; r++)
                    foreach (var c in PlanCheck.Run(timeline, rpair.Plans[r], catalog, regen.Env).Values)
                        failures.Add($"{fight.Name} {abbr} {(r == 0 ? "MT" : "OT")} (regen healers): {c.Entry.ActionId} on {c.Entry.EventKey} back only at {c.ReadyAt:0.0}s");
                foreach (var row in Coverage.Analyze(regen, fight, timeline, kit, rpair.Plans, catalog).Where(x => x.Missed != null))
                    failures.Add($"{fight.Name} {abbr} (regen healers): {row.Event.Key} left without {row.Missed} although it was available");

                var rows = Coverage.Analyze(ctx, fight, timeline, kit, pair.Plans, catalog);
                foreach (var row in rows.Where(x => x.Missed != null))
                    failures.Add($"{fight.Name} {abbr}: {row.Event.Key} ({(row.Tank switch { 0 => "MT", 1 => "OT", _ => "raid-wide" })}) " +
                                 $"left without {row.Missed} although it was available");
                if (verbose)
                {
                    Console.WriteLine($"--- {fight.Name} {abbr}");
                    foreach (var row in rows)
                        Console.WriteLine($"  {row.Event.FightTime,7:0.0}s {row.Event.Key,-40} {(row.Tank switch { 0 => "MT", 1 => "OT", _ => "RW" })} " +
                                          $"{(row.Covered ? "ok  " : "GAP ")} {string.Join(", ", row.Mits)}{(row.Missed != null ? $"  MISSED {row.Missed}" : "")}");
                    for (var r = 0; r < 2; r++)
                        foreach (var n in pair.Notes[r].Skip(0)) Console.WriteLine($"  [{(r == 0 ? "MT" : "OT")} note] {n}");
                }

                var mt = rows.Where(x => x.Tank == 0).ToList();
                var ot = rows.Where(x => x.Tank == 1).ToList();
                var rw = rows.Where(x => x.Tank == -1).ToList();
                table.Add(new[]
                {
                    current ? fight.Name : fight.Name + " (older)", abbr,
                    Pct(mt, ctx), Pct(ot, ctx), Pct(rw, ctx),
                    rows.Count(x => x.Missed != null).ToString(),
                });
            }

            foreach (var job in HealerKits.Jobs)
                foreach (var level in HealerLevels)
                {
                    var abbr = Abbr(job);
                    var catalog = data.Catalog(abbr, level);
                    var hctx = ctx with { Level = level, Env = new OfflineEnv(data, level) };
                    var result = PlanGenerator.Generate(hctx, fight, timeline, job, TankRole.MainTank, catalog);
                    var who = $"{fight.Name} ({fight.TerritoryId}) {abbr}{(level == Level ? "" : $" at {level}")}";
                    foreach (var c in PlanCheck.Run(timeline, result.Plan, catalog, hctx.Env).Values)
                        failures.Add($"{who}: {catalog.First(x => x.ActionId == c.Entry.ActionId).Name} on {c.Entry.EventKey} at {c.PlannedAt:0.0}s, " +
                                     (c.Gauge != null ? $"no {c.Gauge} left" : $"back only at {c.ReadyAt:0.0}s"));
                    var report = HealerCoverage.Analyze(hctx, fight, timeline, HealerKits.For(job)!, result.Plan, catalog);
                    failures.AddRange(report.Problems.Select(p => $"{who}: {p}"));
                    if (level != Level) continue;
                    if (verbose)
                    {
                        Console.WriteLine($"--- {who}");
                        foreach (var row in report.Rows)
                            Console.WriteLine($"  {row.Event.FightTime,7:0.0}s {row.Event.Key,-36} {row.Size,4:0%} {row.Layers}/{row.Wanted}  {string.Join(", ", row.Up)}" +
                                              (row.Heals.Count > 0 ? $"  | after: {string.Join(", ", row.Heals)}" : ""));
                        foreach (var n in result.Notes) Console.WriteLine($"  [note] {n}");
                    }
                    var hits = report.Rows.Where(r => !r.Buster).ToList();
                    var tb = report.Rows.Where(r => r.Buster).ToList();
                    healerTable.Add(new[]
                    {
                        current ? fight.Name : fight.Name + " (older)", abbr,
                        Of(tb, r => r.Layers > 0), Of(hits, r => r.Layers > 0), Of(hits, r => r.Layers >= r.Wanted),
                        $"{report.BurstsHealed}/{report.Bursts}", report.GcdPresses.ToString(), result.Plan.Count.ToString(),
                    });
                }

            // DPS: every raid-wide gets the job's party mits as often as their recasts allow.
            foreach (var job in DpsKits.Jobs)
            {
                var kit = DpsKits.For(job)!;
                var abbr = Abbr(job);
                var catalog = data.Catalog(abbr, Level);
                var result = PlanGenerator.Generate(ctx, fight, timeline, job, TankRole.MainTank, catalog);
                foreach (var c in PlanCheck.Run(timeline, result.Plan, catalog, ctx.Env).Values)
                    failures.Add($"{fight.Name} {abbr}: {catalog.First(x => x.ActionId == c.Entry.ActionId).Name} on {c.Entry.EventKey} " +
                                 $"at {c.PlannedAt:0.0}s, back only at {c.ReadyAt:0.0}s");
                var rows = Coverage.AnalyzeDps(ctx, fight, timeline, kit, result.Plan, catalog);
                foreach (var row in rows.Where(x => x.Missed != null))
                    failures.Add($"{fight.Name} {abbr}: {row.Event.Key} left without {row.Missed} although it was available");
                if (verbose)
                {
                    Console.WriteLine($"--- {fight.Name} {abbr}");
                    foreach (var row in rows)
                        Console.WriteLine($"  {row.Event.FightTime,7:0.0}s {row.Event.Key,-40} {row.Type,-9} {string.Join(", ", row.Mits)}");
                    foreach (var n in result.Notes) Console.WriteLine($"  [note] {n}");
                }
                var first = catalog.First(x => x.ActionId == kit.Raidwide[0]).Name;
                var withFirst = rows.Count(r => r.Mits.Contains(first));
                dpsTable.Add(new[]
                {
                    current ? fight.Name : fight.Name + " (older)", abbr,
                    rows.Count == 0 ? "-" : $"{100 * withFirst / rows.Count}% ({withFirst}/{rows.Count}){Share(rows, r => r.Mits.Contains(first), ctx)} {first}",
                    kit.Raidwide.Length > 1 && catalog.Any(x => x.ActionId == kit.Raidwide[1])
                        ? $"{rows.Count(r => r.Mits.Contains(catalog.First(x => x.ActionId == kit.Raidwide[1]).Name))}/{rows.Count} {catalog.First(x => x.ActionId == kit.Raidwide[1]).Name}"
                        : "-",
                    rows.Count(x => x.Missed != null).ToString(),
                });
            }
        }

        Print(table, md, new[] { "Fight", "Tank", "MT busters with Big/Rampart", "OT busters (shared)", "Raid-wides with Reprisal + party mit", "Missed" });
        Console.WriteLine();
        Print(dpsTable, md, new[] { "Fight", "DPS", "Raid-wides with the role party mit", "Job extra", "Missed" });
        Console.WriteLine();
        Print(healerTable, md, new[] { "Fight", "Healer", "Busters shielded", "Raid-wides covered", "Raid-wides fully covered for their size", "Big hits healed after", "GCDs", "Presses" });
        foreach (var w in warnings) Console.WriteLine($"WARN {w}");
        foreach (var f in failures) Console.WriteLine($"FAIL {f}");
        Console.WriteLine(failures.Count == 0 ? $"{table.Count} fight x tank, {dpsTable.Count} fight x DPS and {healerTable.Count} fight x healer checks: PASS" : $"{failures.Count} failure(s)");
        return failures.Count == 0 ? 0 : 1;
    }

    /// <summary>Healer plans are also built at these sync levels (ultimates, older savage), where kits and charges differ.</summary>
    private static readonly int[] HealerLevels = { Level, 90, 80, 70, 60, 50 };

    private static string Of(List<HealerRow> rows, Func<HealerRow, bool> ok) =>
        rows.Count == 0 ? "-" : $"{100 * rows.Count(ok) / rows.Count}% ({rows.Count(ok)}/{rows.Count})";

    private static string Pct(List<CoverageRow> rows, PlanContext ctx) =>
        rows.Count == 0 ? "-" : $"{100 * rows.Count(r => r.Covered) / rows.Count}% ({rows.Count(r => r.Covered)}/{rows.Count}){Share(rows, r => r.Covered, ctx)}";

    /// <summary>With hit sizes loaded: the share of the damage (sum of hit sizes) that the covered hits make up.</summary>
    private static string Share(List<CoverageRow> rows, Func<CoverageRow, bool> covered, PlanContext ctx)
    {
        if (ctx.Hit == null || rows.Count == 0) return "";
        var total = rows.Sum(r => ctx.Weight(r.Event));
        return total <= 0 ? "" : $", {100 * rows.Where(covered).Sum(r => ctx.Weight(r.Event)) / total:0}% of damage";
    }

    private static void Print(List<string[]> table, bool md, string[] head)
    {
        if (md)
        {
            Console.WriteLine("| " + string.Join(" | ", head) + " |");
            Console.WriteLine("|" + string.Concat(head.Select(_ => "---|")));
            foreach (var row in table) Console.WriteLine("| " + string.Join(" | ", row) + " |");
            return;
        }
        var widths = head.Select((h, i) => Math.Max(h.Length, table.Count == 0 ? 0 : table.Max(r => r[i].Length))).ToArray();
        Console.WriteLine(string.Join("  ", head.Select((h, i) => h.PadRight(widths[i]))));
        foreach (var row in table) Console.WriteLine(string.Join("  ", row.Select((c, i) => c.PadRight(widths[i]))));
    }

    private static string Abbr(uint job) => job switch
    {
        19 => "PLD", 21 => "WAR", 32 => "DRK", 37 => "GNB",
        20 => "MNK", 22 => "DRG", 30 => "NIN", 34 => "SAM", 39 => "RPR", 41 => "VPR",
        23 => "BRD", 31 => "MCH", 38 => "DNC", 25 => "BLM", 27 => "SMN", 35 => "RDM", 42 => "PCT",
        24 => "WHM", 28 => "SCH", 33 => "AST", 40 => "SGE",
        _ => job.ToString(),
    };

    private static string FindRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "MitPlanner", "Timelines", "cactbot.zip"))) return dir.FullName;
                dir = dir.Parent;
            }
        }
        throw new DirectoryNotFoundException("Run from inside the repo (MitPlanner/Timelines/cactbot.zip not found).");
    }

    // ================================================================ fights (as Fights.cs loads them, minus game data)

    private sealed class IndexEntry
    {
        public uint territory { get; set; }
        public string zoneKey { get; set; } = "";
        public string path { get; set; } = "";
        public string category { get; set; } = "";
        public Dictionary<string, string> tags { get; set; } = new();
        public bool trusted { get; set; } = true;
    }

    private static List<(FightDefinition Fight, string Text)> LoadFights(string root)
    {
        var result = new List<(FightDefinition, string)>();
        using var zip = ZipFile.OpenRead(Path.Combine(root, "MitPlanner", "Timelines", "cactbot.zip"));
        string Read(string name)
        {
            using var r = new StreamReader(zip.GetEntry(name)!.Open());
            return r.ReadToEnd();
        }
        var index = JsonSerializer.Deserialize<List<IndexEntry>>(Read("index.json"))!;
        var learnedDir = Path.Combine(root, "MitPlanner", "Timelines", "Learned");
        var learned = Directory.Exists(learnedDir)
            ? Directory.GetFiles(learnedDir, "*.json")
                .Select(f => (Entry: JsonSerializer.Deserialize<IndexEntry>(File.ReadAllText(f))!, Txt: Path.ChangeExtension(f, ".txt")))
                .Where(l => l.Entry.trusted && File.Exists(l.Txt) && index.All(i => i.territory != l.Entry.territory))
                .ToList()
            : new();

        foreach (var (e, text) in index.Select(e => (e, (string?)null)).Concat(learned.Select(l => (l.Entry, (string?)File.ReadAllText(l.Txt)))))
        {
            var tags = new Dictionary<string, MechanicType>(StringComparer.Ordinal);
            foreach (var (label, type) in e.tags)
                if (Enum.TryParse<MechanicType>(type, out var t)) tags[label] = t;
            if (CuratedFights.ByTerritory.TryGetValue(e.territory, out var curated))
                foreach (var (label, t) in curated.Tags) tags[label] = t;
            var name = Regex.Replace(e.zoneKey, "(?<=[a-z0-9])(?=[A-Z])", " ");
            var fight = new FightDefinition(e.territory, name, text == null ? e.category : "Learned", e.path, tags);
            result.Add((fight, text ?? Read($"timelines/{e.path}.txt")));
        }
        return result;
    }

    // ================================================================ action data

    private sealed class ActionRow
    {
        public uint id { get; set; }
        public string name { get; set; } = "";
        public int level { get; set; }
        public float recast { get; set; }
        public int charges { get; set; } = 1;
        public bool canTargetParty { get; set; }
        public float cast { get; set; }
        public bool gcd { get; set; }
        public bool ground { get; set; }
    }

    private sealed class ActionData
    {
        public Dictionary<string, List<ActionRow>> ByJob { get; init; } = new();
        public Dictionary<uint, ActionRow> ById { get; init; } = new();

        public IReadOnlyList<CatalogEntry> Catalog(string job, int level) => ByJob[job]
            .Where(a => a.level <= level)
            .Select(a => new CatalogEntry(a.id, UpgradeName(a, level), 0, a.level, Traits.Recast(a.id, level, a.recast), a.canTargetParty,
                IsGcd: a.gcd, CastSeconds: a.cast, IsGround: a.ground))
            .ToList();

        // Display names at the planned level (the IDs stay the base ones, as in game).
        private static string UpgradeName(ActionRow a, int level) => (a.id, level) switch
        {
            (17, >= 92) => "Guardian", (44, >= 92) => "Damnation", (3636, >= 92) => "Shadowed Vigil", (16148, >= 92) => "Great Nebula",
            (3542, >= 82) => "Holy Sheltron", (3551, >= 82) => "Bloodwhetting", (16161, >= 82) => "Heart of Corundum",
            _ => a.name,
        };
    }

    private static ActionData LoadActions(string path)
    {
        var byJob = JsonSerializer.Deserialize<Dictionary<string, List<ActionRow>>>(File.ReadAllText(path))!;
        return new ActionData
        {
            ByJob = byJob,
            ById = byJob.Values.SelectMany(v => v).GroupBy(a => a.id).ToDictionary(g => g.Key, g => g.First()),
        };
    }

    /// <summary>Game data from the file: charges from the sheet, press times as Timing.cs has them, at base speed.</summary>
    private sealed class OfflineEnv : IPlanEnv
    {
        private readonly ActionData data;
        private readonly int level;
        public OfflineEnv(ActionData data, int level) { this.data = data; this.level = level; }
        public int MaxCharges(uint actionId) => data.ById.TryGetValue(actionId, out var a) ? Traits.Charges(actionId, level, Math.Max(1, a.charges)) : 1;
        public float PressBefore(PlanEntry entry) => data.ById.TryGetValue(entry.ActionId, out var a)
            ? HealerKits.PressBefore(a.id, entry.LeadSeconds, a.cast, HealerKits.Prereq(a.id) != 0 ? data.ById[HealerKits.Eukrasia].recast : 0,
                a.gcd || HealerKits.AlsoRollsGcd(a.id), 2.5f)
            : entry.LeadSeconds;
    }
}
