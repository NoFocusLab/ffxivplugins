using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CombatPilot.Sim;

/// <summary>
/// The level sweep (CombatPilot.Sim/levels.json): each job listed there at every sync level from its
/// start (50, 60, 70, 80, 90, 100), on the striking dummy at two GCDs and on trash packs of 2-6 enemies.
/// Checked at each level: no planner errors, the opener for that level (if any) plays, little lost GCD
/// time, no AoE on one target while its single-target version is ready (aoeOf), more damage at the
/// faster GCD, and potency/s at or above the recorded floor. Across levels: damage never drops from one
/// sync level to the next, and never drops as the pack grows.
/// </summary>
public static class LevelSweep
{
    public sealed class Config
    {
        public List<int> Levels { get; set; } = new() { 50, 60, 70, 80, 90, 100 };
        public List<int> Packs { get; set; } = new() { 2, 3, 4, 5, 6 };
        public double Gcd { get; set; } = 2.5;
        /// <summary>Seconds faster for the second GCD.</summary>
        public double Gcd2Step { get; set; } = 0.10;
        public double MaxLostGcdSeconds { get; set; } = 1.5;
        public Dictionary<string, JobConfig> Jobs { get; set; } = new();
    }

    public sealed class CrossException
    {
        /// <summary>The largest drop allowed, in percent.</summary>
        public double MaxDropPercent { get; set; }
        public string Reason { get; set; } = "";
    }

    public sealed class JobConfig
    {
        /// <summary>The job's first level (Dark Knight 30, Gunbreaker 60, Reaper 70, Viper 80...): below it the job can't be played.</summary>
        public int Start { get; set; } = 1;
        /// <summary>GCD by level where traits speed it up (Monk's Greased Lightning): level -> seconds. Empty: the sweep's GCD.</summary>
        public Dictionary<int, double> GcdAt { get; set; } = new();
        /// <summary>Recorded potency/s floors: level -> fight (dummy, pack2..pack6) -> potency/s.</summary>
        public Dictionary<int, Dictionary<string, double>> Floors { get; set; } = new();
        public string Note { get; set; } = "";
        /// <summary>
        /// Known drops from one level to the next that the cross-level check allows, each with its reason
        /// (a deliberate exception, written where it's reviewed): "pack2:60" = pack2 at 60 against the level below.
        /// </summary>
        public Dictionary<string, CrossException> CrossExceptions { get; set; } = new();

        public double GcdFor(int level, double baseGcd) =>
            GcdAt.Count == 0 || !GcdAt.Keys.Any(k => k <= level) ? baseGcd : GcdAt[GcdAt.Keys.Where(k => k <= level).Max()];
    }

    private static string FilePath() => Path.Combine(Data.Root(), "CombatPilot.Sim", "levels.json");

    public static Config Load() =>
        File.Exists(FilePath())
            ? JsonConvert.DeserializeObject<Config>(File.ReadAllText(FilePath()), new JsonSerializerSettings { ObjectCreationHandling = ObjectCreationHandling.Replace }) ?? new()
            : new();

    public static IEnumerable<int> LevelsFor(string job, JobConfig cfg) => Load().Levels.Where(l => l >= cfg.Start);

    /// <summary>One job at one level. Metrics: "JOB LEVEL FIGHT POTENCY/S". True when it failed.</summary>
    public static bool RunUnit(string jobName, int level, TextWriter o, List<string> metrics)
    {
        var all = Load();
        var cfg = all.Jobs.TryGetValue(jobName, out var c) ? c : new JobConfig();
        var def = Data.Job(jobName);
        var job = Data.Bind(def, level, out var problems);
        var gcd = cfg.GcdFor(level, all.Gcd);
        var gcd2 = Math.Round(gcd - all.Gcd2Step, 2);
        var fails = problems.Select(p => "data: " + p).ToList();
        var floors = cfg.Floors.TryGetValue(level, out var f) ? f : new();

        var dummy = new FightTimeline { Duration = 300 };
        var sim = new FightSim(job, dummy, gcd);
        var r = sim.Run();
        var r2 = new FightSim(job, new FightTimeline { Duration = 300 }, gcd2).Run();
        // The opener picked at this level must play at every level up to the next sync level (an action
        // upgraded mid-band, Inner Beast -> Fell Cleave at 54, would drop its steps).
        var opener = sim.CheckOpener(level);
        var bandEnd = all.Levels.Where(l => l > level).DefaultIfEmpty(level + 1).Min() - 1;
        for (var lv = level + 1; lv <= bandEnd && opener.Count == 0; lv++)
            opener = new FightSim(Data.Bind(def, lv, out _), new FightTimeline { Duration = 60 }, gcd).CheckOpener(lv).Select(p => $"at {lv}: {p}").ToList();
        var line = $"{jobName} {level}: dummy {r.PotencyPerSecond:0.0} at {gcd:0.00} ({r2.PotencyPerSecond:0.0} at {gcd2:0.00})";
        metrics.Add($"{jobName} {level} dummy {r.PotencyPerSecond:0.0}");
        fails.AddRange(opener.Select(p => "opener: " + p));
        Check("dummy", r, floors, fails, all.MaxLostGcdSeconds);
        fails.AddRange(r2.Errors.Take(3).Select(p => $"planner at {gcd2:0.00}: " + p));
        if (r.AoeOnOne.Count > 0) fails.Add("AoE on one target while its single-target version was ready: " + string.Join(", ", r.AoeOnOne.Take(5)));
        if (r2.PotencyPerSecond <= r.PotencyPerSecond)
            fails.Add($"faster GCD {gcd2:0.00} does less damage: {r2.PotencyPerSecond:0.0} potency/s vs {r.PotencyPerSecond:0.0} at {gcd:0.00}");

        foreach (var n in all.Packs)
        {
            var path = Path.Combine(Data.Root(), "CombatPilot.Sim", "fights", $"pack{n}.json");
            var rp = new FightSim(job, FightTimeline.Load(path), gcd).Run();
            line += $", pack{n} {rp.PotencyPerSecond:0.0}";
            metrics.Add($"{jobName} {level} pack{n} {rp.PotencyPerSecond:0.0}");
            Check($"pack{n}", rp, floors, fails, all.MaxLostGcdSeconds);
        }
        o.WriteLine(line);
        o.WriteLine("  per minute (dummy): " + string.Join(", ", r.PerMinute().OrderByDescending(x => x.Value).Take(14).Select(x => $"{x.Key} {x.Value:0.0}")));
        if (fails.Count == 0) { o.WriteLine($"  PASS {jobName} level {level}"); return false; }
        foreach (var x in fails) o.WriteLine($"  FAIL {jobName} level {level}: {x}");
        o.WriteLine($"::error title=Level check {jobName} {level}::{string.Join("; ", fails)}");
        return true;
    }

    private static void Check(string name, SimResult r, Dictionary<string, double> floors, List<string> fails, double maxLost)
    {
        fails.AddRange(r.Errors.Take(3).Select(p => $"{name} planner: " + p));
        if (r.LostGcdSeconds > maxLost) fails.Add($"{name}: lost GCD time {r.LostGcdSeconds:0.0}s, expected at most {maxLost:0.0}s");
        if (floors.TryGetValue(name, out var fl) && r.PotencyPerSecond < fl - 1e-9)
            fails.Add($"{name}: {r.PotencyPerSecond:0.0} potency/s, below the recorded floor {fl:0.0}");
    }

    /// <summary>Across levels and pack sizes. Returns the number of failures.</summary>
    public static int CrossChecks(List<string> metrics, TextWriter o)
    {
        var rows = metrics.Select(m => m.Split(' ')).Select(p => (Job: p[0], Level: int.Parse(p[1]), Fight: p[2], Pps: double.Parse(p[3], System.Globalization.CultureInfo.InvariantCulture))).ToList();
        var failures = 0;
        var cfg = Load();
        foreach (var jg in rows.GroupBy(x => x.Job))
        {
            var fails = new List<string>();
            // A higher level never does less damage (a level only adds actions and traits). 1% for the planner's noise.
            foreach (var fg in jg.GroupBy(x => x.Fight))
            {
                var byLevel = fg.OrderBy(x => x.Level).ToList();
                for (var i = 1; i < byLevel.Count; i++)
                {
                    var allowed = 1.0;
                    if (cfg.Jobs.TryGetValue(jg.Key, out var jc) && jc.CrossExceptions.TryGetValue($"{fg.Key}:{byLevel[i].Level}", out var ex))
                        allowed = Math.Max(allowed, ex.MaxDropPercent);
                    if (byLevel[i].Pps < byLevel[i - 1].Pps * (1 - allowed / 100))
                        fails.Add($"{fg.Key}: level {byLevel[i].Level} does less than level {byLevel[i - 1].Level} ({byLevel[i].Pps:0.0} vs {byLevel[i - 1].Pps:0.0} potency/s)");
                }
            }
            // More enemies never means less damage in all.
            foreach (var lg in jg.GroupBy(x => x.Level))
            {
                var packs = lg.Where(x => x.Fight.StartsWith("pack")).OrderBy(x => int.Parse(x.Fight[4..])).ToList();
                for (var i = 1; i < packs.Count; i++)
                    if (packs[i].Pps < packs[i - 1].Pps * 0.99)
                        fails.Add($"level {lg.Key}: {packs[i].Fight} does less than {packs[i - 1].Fight} ({packs[i].Pps:0.0} vs {packs[i - 1].Pps:0.0} potency/s)");
            }
            if (fails.Count == 0) { o.WriteLine($"  PASS {jg.Key} across levels and pack sizes"); continue; }
            failures++;
            foreach (var x in fails) o.WriteLine($"  FAIL {jg.Key} across levels: {x}");
            o.WriteLine($"::error title=Level sweep {jg.Key}::{string.Join("; ", fails)}");
        }
        return failures;
    }

    /// <summary>
    /// "levels WAR [--write]": the job at every sync level (a table to read); --write records the floors
    /// (98% of today's potency/s) in levels.json, adding the job if it isn't listed.
    /// </summary>
    public static int Table(string[] args)
    {
        var jobName = args[0];
        var write = args.Contains("--write");
        var all = Load();
        var cfg = all.Jobs.TryGetValue(jobName, out var c) ? c : new JobConfig();
        var results = new Dictionary<int, Dictionary<string, double>>();
        var units = Program.RunUnits(all.Levels.Where(l => l >= cfg.Start).Select(l => $"level:{jobName}:{l}").ToList());
        var failed = units.Any(u => u.Failed);
        foreach (var u in units)
        {
            Console.Write(u.Text);
            results[int.Parse(u.Unit.Split(':')[2])] = u.Metrics.Select(x => x.Split(' ')).ToDictionary(p => p[2], p => double.Parse(p[3], System.Globalization.CultureInfo.InvariantCulture));
        }
        var cross = CrossChecks(results.SelectMany(l => l.Value.Select(f => $"{jobName} {l.Key} {f.Key} {f.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}")).ToList(), Console.Out);
        if (!write) return failed || cross > 0 ? 1 : 0;
        var doc = JObject.Parse(File.Exists(FilePath()) ? File.ReadAllText(FilePath()) : "{}");
        if (doc["jobs"] is not JObject jobs) doc["jobs"] = jobs = new JObject();
        if (jobs[jobName] is not JObject entry) jobs[jobName] = entry = new JObject { ["start"] = cfg.Start };
        var fl = new JObject();
        foreach (var (lv, fights) in results.OrderBy(x => x.Key))
            fl[lv.ToString()] = new JObject(fights.Select(x => new JProperty(x.Key, Math.Floor(x.Value * 0.98 * 10) / 10)));
        entry["floors"] = fl;
        // Jobs in name order, so the file diffs cleanly.
        doc["jobs"] = new JObject(jobs.Properties().OrderBy(p => p.Name));
        using var sw = new StringWriter();
        using (var jw = new JsonTextWriter(sw) { Formatting = Formatting.Indented, Indentation = 1 }) doc.WriteTo(jw);
        File.WriteAllText(FilePath(), sw.ToString() + "\n");
        Console.WriteLine($"Floors for {jobName} written to levels.json.");
        return 0;
    }
}
