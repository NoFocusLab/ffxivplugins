using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CombatPilot.Engine;
using Newtonsoft.Json;
using SimState = CombatPilot.Engine.Sim;

namespace CombatPilot.Sim;

/// <summary>
/// dotnet run --project CombatPilot.Sim -- check                 every expectations file (CI; SIM_LEVELS=1 adds the level sweep)
/// dotnet run --project CombatPilot.Sim -- check-levels          the level sweep only (expect/levels.json)
/// dotnet run --project CombatPilot.Sim -- levels WAR [--write]   one job at every sync level; --write records its floors
/// dotnet run --project CombatPilot.Sim -- run DRG [fight.json]  one job on a fight (default: 5-min dummy), report to stdout
/// dotnet run --project CombatPilot.Sim -- heal-replay SGE log.jsonl.gz [p2]  heal planner vs the real healer in a Combat Recorder log
/// dotnet run --project CombatPilot.Sim -- heal-table logs/ [--set SGE.SingleOgcd=0.6]  the replay summary over many logs
/// dotnet run --project CombatPilot.Sim -- heal-live fights/     scores the plugin's own shadow logs (*.heal.tsv) from the game
/// dotnet run --project CombatPilot.Sim -- heal-tune SGE logs/  search the job's heal thresholds (prints only)
/// dotnet run --project CombatPilot.Sim -- heal-check [SGE]      heal look-ahead on Mit Planner's savage/extreme timelines (report)
/// Exit code 1 when an expectation fails.
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        EngineLog.Warning = (ex, msg) => Console.Error.WriteLine($"{msg}: {ex.Message}");
        var cmd = args.Length > 0 ? args[0] : "check";
        try
        {
            return cmd switch
            {
                "run" => Run(args[1], args.Length > 2 ? args[2] : null),
                "trace" => TraceRun(args[1], double.Parse(args[2]), double.Parse(args[3])),
                "heal-replay" => HealReplay.Run(args[1], args[2], args.Length > 3 ? args[3] : null),
                "heal-table" => HealReplay.Table(args.Skip(1).ToArray()),
                "heal-live" => HealReplay.Live(args.Skip(1).ToArray()),
                "heal-tune" => HealReplay.Tune(args[1], args.Skip(2).ToArray()),
                "heal-check" => HealCheck.Run(args.Length > 1 ? args[1] : null),
                "integration-healing" => HealingIntegrationCases.Run(Console.Out) ? 1 : 0,
                "paired-integration" => PairedCandidateCases.Run(args.Skip(1).ToArray()),
                "dispatch-integration" => DispatchIntegrationCases.Run(Console.Out) ? 1 : 0,
                "worker" => Worker(args[1], int.Parse(args[2]), int.Parse(args[3])),
                "check-levels" => CheckAll(levelsOnly: true),
                "levels" => LevelSweep.Table(args.Skip(1).ToArray()),
                "opener" => OpenerTest(args[1], int.Parse(args[2])),
                "derive-opener" => DeriveOpener(args[1], int.Parse(args[2]), args[3], double.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture), args.Length > 5 ? int.Parse(args[5]) : 8),
                _ => CheckAll(),
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 2;
        }
    }

    /// <summary>dotnet run -- trace NIN 55 75: every decision between those times, with what was weighed.</summary>
    private static int TraceRun(string jobName, double from, double to)
    {
        var job = Data.Bind(Data.Job(jobName), int.TryParse(Environment.GetEnvironmentVariable("SIM_LEVEL"), out var tl) ? tl : 100, out _);
        var e = JsonConvert.DeserializeObject<Expectations>(File.ReadAllText(Path.Combine(Data.Root(), "CombatPilot.Sim", "expect", $"{jobName}.dummy-5min.json")))!;
        // SIM_FIGHT=CombatPilot.Sim/fights/pack5.json traces that fight instead of the dummy.
        var fight = Environment.GetEnvironmentVariable("SIM_FIGHT") is { } fp ? FightTimeline.Load(fp) : Fight(null, Math.Max(to + 1, 60));
        var sim = new FightSim(job, fight, double.TryParse(Environment.GetEnvironmentVariable("SIM_GCD"), out var tg) ? tg : e.GcdLength) { Trace = true };
        var r = sim.Run();
        foreach (var u in r.Log.Where(u => u.At >= from && u.At <= to)) Console.WriteLine($"{u.At,7:0.00} {(u.Gcd ? "GCD " : "oGCD")} {u.Name}");
        Console.WriteLine("---- decisions");
        foreach (var l in sim.TraceLines) if (double.TryParse(l.Trim().Split(' ')[0], out var t) && t >= from && t <= to) Console.WriteLine(l);
        return 0;
    }

    /// <summary>
    /// dotnet run -- opener WAR 70: the opener picked at that level checked step by step, and the dummy
    /// with it against the planner opening on its own (first 40 s of each), at the sweep's GCD (SIM_GCD to change; SIM_SECONDS for a shorter fight).
    /// </summary>
    private static int OpenerTest(string jobName, int level)
    {
        var job = Data.Bind(Data.Job(jobName), level, out _);
        var cfg = LevelSweep.Load();
        var gcd = double.TryParse(Environment.GetEnvironmentVariable("SIM_GCD"), out var g) ? g
            : (cfg.Jobs.TryGetValue(jobName, out var jc) ? jc.GcdFor(level, cfg.Gcd) : cfg.Gcd);
        var op = job.Def.Openers.FirstOrDefault(o => o.MinLevel <= level);
        Console.WriteLine($"{jobName} {level} at {gcd:0.00}: opener {(op == null ? "none" : $"\"{op.Name}\" (from {op.MinLevel})")}");
        // SIM_SECONDS=60: a shorter fight, where the opener itself decides the difference.
        var seconds = double.TryParse(Environment.GetEnvironmentVariable("SIM_SECONDS"), out var sec) ? sec : 300;
        var with = new FightSim(job, Fight(null, seconds), gcd);
        foreach (var p in with.CheckOpener(level)) Console.WriteLine("  problem: " + p);
        var a = with.Run();
        var b = new FightSim(job, Fight(null, seconds), gcd).Run(opener: false);
        var ab = new FightSim(job, new FightTimeline { Duration = seconds, StandardPartyBuffsFrom = 7 }, gcd).Run();
        var bb = new FightSim(job, new FightTimeline { Duration = seconds, StandardPartyBuffsFrom = 7 }, gcd).Run(opener: false);
        Console.WriteLine($"  with opener {a.PotencyPerSecond:0.0} potency/s, planner from the pull {b.PotencyPerSecond:0.0}; with party buffs every 2 min from 7 s: {ab.PotencyPerSecond:0.0} vs {bb.PotencyPerSecond:0.0}");
        foreach (var (name, r) in new[] { ("opener", a), ("planner", b) })
            Console.WriteLine($"  {name}: " + string.Join(" ", r.Log.Where(u => u.At < 40).Select(u => (u.Gcd ? "| " : "+ ") + u.Name)));
        return 0;
    }

    /// <summary>
    /// dotnet run -- derive-opener PLD 70 "Holy Spirit" 1.75 8: an opener for that level from the planner itself:
    /// the pre-pull action on the pull, then the planner's next GCDs (with the oGCDs it weaves) on the dummy with
    /// party buffs every 2 minutes from 7 s, printed as a job-file opener.
    /// </summary>
    private static int DeriveOpener(string jobName, int level, string prepull, double prepullAt, int gcds)
    {
        var job = Data.Bind(Data.Job(jobName), level, out _);
        var cfg = LevelSweep.Load();
        var gcd = cfg.Jobs.TryGetValue(jobName, out var jc) ? jc.GcdFor(level, cfg.Gcd) : cfg.Gcd;
        var def = Data.Job(jobName);
        // Countdown presses and gauge from the level-100 opener (Monk's meditation, Samurai's Meikyo Shisui), where bound.
        var top = def.Openers.FirstOrDefault(o => o.MinLevel >= 100);
        def.Openers = new() { new CombatPilot.Jobs.OpenerDef { Name = "derive", MinLevel = 1, Prepull = prepullAt, Steps = new() { new() { prepull } } } };
        var j2 = Data.Bind(def, level, out _);
        if (top != null)
        {
            def.Openers[0].PrepullPresses = top.PrepullPresses.Where(p => j2.ByName.ContainsKey(p.Action)).ToList();
            def.Openers[0].StartGauge = top.StartGauge;
        }
        // The pre-pull action goes out from range (Tomahawk, Unmend, Holy Spirit): the weaves right after it
        // can't be melee ones while you close in ([Estimate] 1.6 s).
        var tl = new FightTimeline { Duration = 120, StandardPartyBuffsFrom = 7 };
        tl.OutOfMelee.Add(new[] { 0, 1.6 });
        var r = new FightSim(j2, tl, gcd).Run();
        var steps = new List<List<string>>();
        foreach (var u in r.Log)
        {
            if (u.Gcd) { if (steps.Count >= gcds + 1) break; steps.Add(new() { u.Name }); }
            else if (steps.Count > 0) steps[^1].Add(u.Name);
        }
        while (steps.Count > gcds + 1) steps.RemoveAt(steps.Count - 1);
        // FROM_TOP=1: the level-100 opener's own order instead, with what this level doesn't have left out
        // (an upgraded name becomes the older action that's bound: Elixir Burst -> Elixir Field).
        var fromTop = Environment.GetEnvironmentVariable("FROM_TOP") == "1" && top != null;
        if (fromTop)
        {
            steps = new();
            foreach (var st in top!.Steps)
            {
                var names = st.Select(n => n == "Potion" ? null : j2.ByName.TryGetValue(n, out var b) ? b.Name : null).ToList();
                if (names[0] == null) { if (steps.Count > 0) steps[^1].AddRange(names.Skip(1).Where(x => x != null)!); continue; }
                steps.Add(names.Where(x => x != null).ToList()!);
            }
            // At most two weaves after a GCD.
            foreach (var st in steps) while (st.Count > 3) st.RemoveAt(st.Count - 1);
        }
        // Right after the ranged pull only buffs and ranged oGCDs (no Salted Earth at your feet 20 y away).
        if (steps.Count > 0)
            steps[0] = steps[0].Take(1).Concat(steps[0].Skip(1).Where(n => j2.ByName.TryGetValue(n, out var w) &&
                (w.Def.Ranged || w.Def.RangedOk || (w.Potency <= 0 && w.Def.Dot == null)))).ToList();
        // Leaving out a weave can make a later step impossible (Salt and Darkness without Salted Earth):
        // drop what doesn't play, and cut the opener at a GCD that doesn't.
        for (var guard = 0; guard < 20; guard++)
        {
            def.Openers[0].Steps = steps;
            var probs = new FightSim(Data.Bind(def, level, out _), new FightTimeline { Duration = 60 }, gcd).CheckOpener(level);
            var m = probs.Select(p => System.Text.RegularExpressions.Regex.Match(p, @"^step (\d+): (.+?) (isn't|still|not|is )")).FirstOrDefault(x => x.Success);
            if (m == null) break;
            var si = int.Parse(m.Groups[1].Value) - 1;
            var name = m.Groups[2].Value;
            if (steps[si].Count > 0 && steps[si][0] == name) steps = steps.Take(si).ToList();
            else steps[si].Remove(name);
        }
        var pre = def.Openers[0].PrepullPresses.Select(p => new { action = p.Action, at = p.At }).ToList();
        var op = new { name = $"Level {level}", prepull = prepullAt, minLevel = level, startGauge = def.Openers[0].StartGauge, prepullPresses = pre,
            source = fromTop
                ? $"The level-100 opener ({top!.Source.Split(". ")[0].TrimEnd('.')}) with what level {level} doesn't have left out; checked step by step in the simulator for every level of the band. After step {steps.Count} the planner takes over."
                : $"Derived with the simulator (7.55 data, {gcd:0.00} GCD, party buffs every 2 min from 7 s): {prepull} on the pull, then the planner's own sequence. After step {steps.Count} the planner takes over.",
            steps };
        Console.WriteLine(JsonConvert.SerializeObject(op, Formatting.Indented));
        return 0;
    }

    private static FightTimeline Fight(string? path, double seconds = 300) =>
        path == null ? new FightTimeline { Duration = seconds } : FightTimeline.Load(path);

    private static int Run(string jobName, string? fightPath)
    {
        var def = Data.Job(jobName);
        var level = int.TryParse(Environment.GetEnvironmentVariable("SIM_LEVEL"), out var lv) ? lv : 100;
        var job = Data.Bind(def, level, out var problems);
        // SIM_GCD=2.34: your GCD (EchoSim comparisons use the same gear).
        var sim = new FightSim(job, Fight(fightPath), double.TryParse(Environment.GetEnvironmentVariable("SIM_GCD"), out var gl) ? gl : 2.5);
        var r = sim.Run();
        r.BindProblems = problems;
        r.OpenerProblems = sim.CheckOpener(level);
        Print(r);
        return 0;
    }

    private static void Print(SimResult r, TextWriter? w = null)
    {
        var o = w ?? Console.Out;
        o.WriteLine($"{r.Job} on {r.Fight}: {r.Seconds:0}s, {r.PotencyPerSecond:0.0} potency/s ({r.PotencyPerSecondWithLeft:0.0} with what's left), lost GCD time {r.LostGcdSeconds:0.0}s (clipping {r.ClipSeconds:0.0}s)");
        foreach (var p in r.BindProblems) o.WriteLine("  data: " + p);
        foreach (var p in r.OpenerProblems) o.WriteLine("  opener: " + p);
        foreach (var e in r.Errors.Take(5)) o.WriteLine("  planner: " + e);
        o.WriteLine("  per minute: " + string.Join(", ", r.PerMinute().OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value:0.00}")));
        if (Environment.GetEnvironmentVariable("SIM_LOG") == "1") o.WriteLine("  left at the end: " + r.EndState);
        // SIM_LOG=1: every press (time, action, the enemy a DoT went on).
        if (Environment.GetEnvironmentVariable("SIM_LOG") == "1")
            foreach (var u in r.Log)
                o.WriteLine($"    {u.At,6:0.0} {(u.Gcd ? "GCD " : "oGCD")} {u.Name}{(u.Enemy >= 0 ? $" -> mob {u.Enemy + 1}{(u.Spread ? " (spread)" : "")} ({u.EnemyLeft:0}s left)" : "")}  {u.Damage:0}");
    }

    /// <summary>
    /// Every CombatPilot.Sim/expect/*.json, plus (SIM_LEVELS=1, or "check-levels") the level sweep: run,
    /// compare, report. Non-zero exit on any failure. The work is split over worker processes (one per
    /// core; the planner keeps some settings in statics, so threads would share them).
    /// </summary>
    private static int CheckAll(bool levelsOnly = false)
    {
        var units = new List<string>();
        if (!levelsOnly)
        {
            units.Add("jobfiles");
            units.Add("healcases");
            units.Add("partnercases");
            units.Add("integration-healing");
            units.Add("dispatch-integration");
            units.Add("paired-candidate");
            foreach (var file in Directory.GetFiles(ExpectDir(), "*.json").OrderBy(f => f))
            {
                if (Environment.GetEnvironmentVariable("SIM_ONLY") is { } only && !Path.GetFileName(file).StartsWith(only)) continue;
                units.Add("expect:" + Path.GetFileName(file));
            }
        }
        if (levelsOnly || Environment.GetEnvironmentVariable("SIM_LEVELS") == "1")
            foreach (var (job, cfg) in LevelSweep.Load().Jobs.OrderBy(x => x.Key))
            {
                if (Environment.GetEnvironmentVariable("SIM_ONLY") is { } only && !job.StartsWith(only)) continue;
                foreach (var lv in LevelSweep.LevelsFor(job, cfg)) units.Add($"level:{job}:{lv}");
            }
        var results = RunUnits(units);
        var failures = results.Count(x => x.Failed);
        foreach (var u in results) Console.Write(u.Text);
        var sweep = results.Where(x => x.Unit.StartsWith("level:")).ToList();
        if (sweep.Count > 0) failures += LevelSweep.CrossChecks(sweep.SelectMany(x => x.Metrics).ToList(), Console.Out);
        Console.WriteLine(failures == 0 ? $"All {units.Count} checks passed." : $"{failures} check(s) failed.");
        return failures == 0 ? 0 : 1;
    }

    private static string ExpectDir() => Path.Combine(Data.Root(), "CombatPilot.Sim", "expect");

    /// <summary>One unit's outcome: its report, whether it failed, and the numbers cross-checks use.</summary>
    public sealed record UnitResult(string Unit, bool Failed, string Text, List<string> Metrics);

    /// <summary>Runs the units over worker processes (SIM_WORKERS, default one per core) and returns them in order.</summary>
    internal static List<UnitResult> RunUnits(List<string> units)
    {
        var workers = int.TryParse(Environment.GetEnvironmentVariable("SIM_WORKERS"), out var w) ? w : Environment.ProcessorCount;
        workers = Math.Clamp(workers, 1, Math.Max(1, units.Count));
        if (workers == 1) return units.Select(RunUnit).ToList();
        var list = Path.GetTempFileName();
        File.WriteAllLines(list, units);
        var host = Environment.ProcessPath ?? "dotnet";
        var self = typeof(Program).Assembly.Location;
        var procs = Enumerable.Range(0, workers).Select(k =>
        {
            var psi = new System.Diagnostics.ProcessStartInfo(host) { RedirectStandardOutput = true, UseShellExecute = false };
            if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) psi.ArgumentList.Add(self);
            foreach (var a in new[] { "worker", list, k.ToString(), workers.ToString() }) psi.ArgumentList.Add(a);
            var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            return (p, output);
        }).ToList();
        var byUnit = new Dictionary<string, UnitResult>();
        foreach (var (p, output) in procs)
        {
            p.WaitForExit();
            foreach (var r in ParseWorker(output.Result)) byUnit[r.Unit] = r;
        }
        File.Delete(list);
        return units.Select(u => byUnit.TryGetValue(u, out var r) ? r
            : new UnitResult(u, true, $"  FAIL {u}: worker gave no result (crashed?)\n", new())).ToList();
    }

    /// <summary>Worker: every Nth unit of the list, each framed so the parent can put them back in order.</summary>
    private static int Worker(string list, int k, int n)
    {
        var units = File.ReadAllLines(list);
        for (var i = k; i < units.Length; i += n)
        {
            var r = RunUnit(units[i]);
            Console.WriteLine($"@@UNIT {r.Unit} {(r.Failed ? 1 : 0)}");
            foreach (var m in r.Metrics) Console.WriteLine("@@METRIC " + m);
            Console.Write(r.Text);
            Console.WriteLine("@@END");
        }
        return 0;
    }

    private static IEnumerable<UnitResult> ParseWorker(string text)
    {
        string? unit = null; var failed = false; var sb = new StringWriter(); var metrics = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var l = line.TrimEnd('\r');
            if (l.StartsWith("@@UNIT ")) { var p = l.Split(' '); unit = p[1]; failed = p[2] == "1"; sb = new StringWriter(); metrics = new(); }
            else if (l.StartsWith("@@METRIC ")) metrics.Add(l[9..]);
            else if (l == "@@END" && unit != null) { yield return new UnitResult(unit, failed, sb.ToString(), metrics); unit = null; }
            else if (unit != null) sb.WriteLine(l);
        }
    }

    private static UnitResult RunUnit(string unit)
    {
        var o = new StringWriter();
        var metrics = new List<string>();
        bool failed;
        try
        {
            if (unit == "jobfiles") failed = CheckJobFiles(o);
            else if (unit == "healcases") failed = HealCases.Run(o);
            else if (unit == "integration-healing") failed=HealingIntegrationCases.Run(o);
            else if (unit == "dispatch-integration") failed=DispatchIntegrationCases.Run(o);
            else if (unit == "paired-candidate") failed=PairedCandidateCases.Run(Array.Empty<string>(),o)!=0;
            else if (unit == "partnercases") failed = PartnerCases.Run(o) | ReturnCases.Run(o) | TurnCases.Run(o) | SprintCases.Run(o) | DowntimeCases.Run(o) | BurstHoldCases.Run(o) | StandCases.Run(o);
            else if (unit.StartsWith("expect:")) failed = CheckExpectation(Path.Combine(ExpectDir(), unit[7..]), o);
            else { var p = unit.Split(':'); failed = LevelSweep.RunUnit(p[1], int.Parse(p[2]), o, metrics); }
        }
        catch (Exception ex) { o.WriteLine($"  FAIL {unit}: {ex}"); failed = true; }
        return new UnitResult(unit, failed, o.ToString(), metrics);
    }

    /// <summary>Checks on the job files themselves: role actions, positionals and potencies against the game's tooltips.</summary>
    private static bool CheckJobFiles(TextWriter o)
    {
        var failures = 0;
        // Every job file lists all of its role's actions (Monk, Reaper and Viper shipped without True North).
        foreach (var jf in Directory.GetFiles(Path.Combine(Data.Root(), "CombatPilot", "Jobs"), "*.json").OrderBy(f => f))
        {
            var jd = JsonConvert.DeserializeObject<CombatPilot.Jobs.JobDef>(File.ReadAllText(jf))!;
            var have = jd.Actions.Select(a => a.Name).ToHashSet();
            var missing = CombatPilot.Jobs.RoleActions.For(jd.Job).Where(n => !have.Contains(n)).ToList();
            // Positionals as the game's own descriptions give them (the owner: those are the authority).
            var data = Data.Actions(jd.Job);
            foreach (var a in jd.Actions)
            {
                if (!data.TryGetValue(a.Name, out var row) || (row.Positional == null && a.Positional == null)) continue;
                if (row.Positional == a.Positional && Math.Abs(row.PositionalBonus - a.PositionalBonus) < 0.01) continue;
                failures++;
                o.WriteLine($"  FAIL {Path.GetFileName(jf)}: {a.Name} positional {a.Positional ?? "none"} +{a.PositionalBonus}, tooltip {row.Positional ?? "none"} +{row.PositionalBonus}");
                o.WriteLine($"::error title=Positional {jd.Job}::{a.Name}: job file {a.Positional ?? "none"} +{a.PositionalBonus}, tooltip {row.Positional ?? "none"} +{row.PositionalBonus}");
            }
            // Potencies against the level-100 tooltip, and the trait table's last entry against the potency
            // (0.37.0: a failure; Blazing Shot had 260 against a tooltip and trait table of 240). A job file that
            // means a different number on purpose (Black Mage's Astral Fire III potencies, Reaper's full-party
            // Plentiful Harvest) sets keepPotency and says why next to it.
            foreach (var a in jd.Actions)
            {
                if (a.KeepPotency || a.Potency <= 0) continue;
                if (data.TryGetValue(a.Name, out var trow) && trow.TooltipPotency > 0 && Math.Abs(a.Potency - trow.TooltipPotency) > 0.5)
                {
                    failures++;
                    o.WriteLine($"  FAIL {Path.GetFileName(jf)}: {a.Name} potency {a.Potency:0}, tooltip {trow.TooltipPotency:0} (set keepPotency with a reason if meant)");
                    o.WriteLine($"::error title=Potency {jd.Job}::{a.Name}: job file {a.Potency:0}, tooltip {trow.TooltipPotency:0}");
                }
                if (a.PotencyAt.Count > 0 && Math.Abs(a.PotencyAt[a.PotencyAt.Keys.Max()] - a.Potency) > 0.5)
                {
                    failures++;
                    o.WriteLine($"  FAIL {Path.GetFileName(jf)}: {a.Name} potency {a.Potency:0}, but its trait table ends at {a.PotencyAt[a.PotencyAt.Keys.Max()]:0}");
                    o.WriteLine($"::error title=Potency {jd.Job}::{a.Name}: job file {a.Potency:0}, trait table {a.PotencyAt[a.PotencyAt.Keys.Max()]:0}");
                }
            }
            // Every level's potencies against the tooltips at that level (level_potencies.json), as the binding sees them.
            foreach (var p in LevelPotencyProblems(jd))
            {
                failures++;
                o.WriteLine($"  FAIL {Path.GetFileName(jf)}: {p}");
                o.WriteLine($"::error title=Potency {jd.Job}::{p}");
            }
            if (missing.Count == 0) continue;
            failures++;
            o.WriteLine($"  FAIL {Path.GetFileName(jf)}: role actions missing: {string.Join(", ", missing)}");
            o.WriteLine($"::error title=Role actions {jd.Job}::missing {string.Join(", ", missing)}");
        }
        return failures > 0;
    }

    /// <summary>
    /// The job bound at each level where a tooltip's number changes: potency, combo potency and damage over
    /// time must be the tooltip's at that level. (Until 0.44 the numbers below 100 came from trait texts,
    /// which only name the changes: about 300 of them were too high at the lower end.)
    /// </summary>
    private static List<string> LevelPotencyProblems(CombatPilot.Jobs.JobDef jd)
    {
        var problems = new List<string>();
        var all = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(Data.Root(), "CombatPilot.Sim", "level_potencies.json")));
        if (all[jd.Job]?.ToObject<Dictionary<string, Dictionary<string, Dictionary<int, double>>>>() is not { } tips) return problems;
        foreach (var level in tips.Values.SelectMany(a => a.Values).SelectMany(t => t.Keys).Distinct().OrderBy(l => l))
        {
            var job = Data.Bind(jd, level, out _);
            foreach (var b in job.Actions)
            {
                if (!tips.TryGetValue(b.Name, out var tip)) continue;
                void Compare(string what, double have)
                {
                    if (!tip.TryGetValue(what, out var at) || !at.Keys.Any(k => k <= level)) return;
                    var want = at[at.Keys.Where(k => k <= level).Max()];
                    if (Math.Abs(have - want) > 0.5) problems.Add($"{b.Name} {what} at {level}: {have:0}, tooltip {want:0}");
                }
                Compare("potency", b.Potency / (Math.Max(1, b.Def.Hits) * b.Def.PetMult));
                Compare("combo", b.ComboPotency);
                if (b.Def.Dot != null) Compare("dot", b.DotPotencyOf(b.Def.Dot));
            }
        }
        return problems;
    }

    /// <summary>One expectations file: run, compare, report. True when it failed.</summary>
    private static bool CheckExpectation(string file, TextWriter o)
    {
        var dir = ExpectDir();
        var failed = false;
        var e = JsonConvert.DeserializeObject<Expectations>(File.ReadAllText(file))!;
        var def = Data.Job(e.Job);
        var job = Data.Bind(def, e.Level, out var problems);
        var fight = e.Fight.Length > 0 ? FightTimeline.Load(Path.Combine(dir, "..", "fights", e.Fight)) : Fight(null, e.Seconds);
        // Raid-style party buffs every 2 minutes (+15% for 20 s, from 7 s), as The Balance assumes.
        if (Environment.GetEnvironmentVariable("SIM_RAIDBUFFS") == "1") fight.StandardPartyBuffsFrom = 7;
        var sim = new FightSim(job, fight, e.GcdLength);
        if (Environment.GetEnvironmentVariable("SIM_POLICY") == "1") sim.Policy = Policies.For(e.Job, job);
        // SIM_TRACE=1: every decision with what was weighed (this fight, not the dummy).
        if (Environment.GetEnvironmentVariable("SIM_TRACE") == "1") sim.Trace = true;
        var r = sim.Run();
        r.BindProblems = problems;
        r.OpenerProblems = sim.CheckOpener(e.Level);
        Print(r, o);
        foreach (var line in sim.TraceLines) o.WriteLine("    " + line);

        var fails = new List<string>();
        fails.AddRange(problems.Select(p => "data: " + p));
        if (e.OpenerValid) fails.AddRange(r.OpenerProblems.Select(p => "opener: " + p));
        fails.AddRange(r.Errors.Take(3).Select(p => "planner: " + p));
        var pm = r.PerMinute();
        foreach (var (name, range) in e.PerMinute)
        {
            var v = pm.GetValueOrDefault(name);
            if (v < range[0] - 1e-9 || v > range[1] + 1e-9)
                fails.Add($"{name}: {v:0.00}/min, expected {range[0]:0.##}-{range[1]:0.##} (at {string.Join(", ", r.Log.Where(u => u.Name == name).Select(u => u.At.ToString("0")))} s)");
        }
        if (r.LostGcdSeconds > e.MaxLostGcdSeconds) fails.Add($"lost GCD time {r.LostGcdSeconds:0.0}s, expected at most {e.MaxLostGcdSeconds:0.0}s");
        var gcds = r.Log.Where(u => u.Gcd).ToList();
        foreach (var name in e.NeverTwiceInARow)
            for (var i = 1; i < gcds.Count; i++)
                if (gcds[i].Name == name && gcds[i - 1].Name == name) { fails.Add($"{name} twice in a row at {gcds[i].At:0.0}s (combo broken)"); break; }

        // Burst windows: what went out within N s of each use.
        foreach (var wr in e.Windows)
        {
            var starts = r.Log.Where(u => u.Name == wr.After).Select(u => u.At).ToList();
            var shortWins = new List<string>();
            foreach (var t0 in starts)
            {
                if (t0 + wr.Seconds > r.Seconds) continue; // cut off by the fight's end
                var inside = r.Log.Where(u => u.At >= t0 - 0.01 && u.At < t0 + wr.Seconds).GroupBy(u => u.Name).ToDictionary(x => x.Key, x => x.Count());
                var missing = wr.Contains.Where(c => inside.GetValueOrDefault(c.Key) < c.Value).Select(c => $"{c.Key} {inside.GetValueOrDefault(c.Key)}/{c.Value}").ToList();
                if (missing.Count > 0) shortWins.Add($"{t0:0}s ({string.Join(", ", missing)})");
            }
            if (shortWins.Count > wr.Allowed && wr.ReportOnly) o.WriteLine($"  note: {wr.After} windows short {shortWins.Count}/{starts.Count}: {string.Join("; ", shortWins.Take(6))}");
            else if (shortWins.Count > wr.Allowed) fails.Add($"{wr.After} windows short {shortWins.Count}/{starts.Count}: {string.Join("; ", shortWins.Take(6))}");
        }
        foreach (var nw in e.NeverWhen)
        {
            var bad = r.Log.Where(u => u.Name == nw.Action && u.StacksBefore.GetValueOrDefault(nw.Status) >= nw.AtLeast).Select(u => u.At.ToString("0")).ToList();
            if (bad.Count > nw.Allowed) fails.Add($"{nw.Action} with {nw.Status} >= {nw.AtLeast}: {bad.Count}x (at {string.Join(", ", bad.Take(8))} s)");
            else if (bad.Count > 0) o.WriteLine($"  note: {nw.Action} with {nw.Status} >= {nw.AtLeast}: {bad.Count}x (allowed {nw.Allowed})");
        }
        var rows = Data.Actions(e.Job);
        foreach (var (name, maxHeld) in e.MaxHeldSeconds)
        {
            if (!rows.TryGetValue(name, out var row) || row.RecastFor(e.Level) <= 0) continue;
            var uses = r.Log.Where(u => u.Name == name).Select(u => u.At).ToList();
            var held = 0.0;
            for (var i = 1; i < uses.Count; i++) held += Math.Max(0, uses[i] - uses[i - 1] - row.Recast);
            if (uses.Count > 0) held += Math.Max(0, r.Seconds - uses[^1] - row.Recast);
            if (held > maxHeld) fails.Add($"{name} held {held:0.0}s in total (recast {row.Recast:0}s), expected at most {maxHeld:0}s (at {string.Join(", ", uses.Select(x => x.ToString("0")))} s)");
        }

        // Damage over time on packs: spread to the other enemies, and never on one about to die.
        var dotPresses = r.Log.Where(u => u.Enemy >= 0 && job.ByName.TryGetValue(u.Name, out var da) && SimState.Spreadable(da, job)).ToList();
        if (e.MinDotEnemies > 0)
        {
            var got = dotPresses.Select(u => u.Enemy).Distinct().Count();
            if (got < e.MinDotEnemies)
                fails.Add($"DoTs on {got} enemies, expected at least {e.MinDotEnemies} ({string.Join(", ", dotPresses.Select(u => $"{u.Name} on mob {u.Enemy + 1} at {u.At:0}s"))})");
        }
        if (dotPresses.Count(u => u.Spread) < e.MinSpreads)
            fails.Add($"DoT spread {dotPresses.Count(u => u.Spread)}x onto other enemies, expected at least {e.MinSpreads}");
        if (e.MaxSpreads >= 0 && dotPresses.Count(u => u.Spread) > e.MaxSpreads)
            fails.Add($"DoT spread {dotPresses.Count(u => u.Spread)}x onto other enemies, expected at most {e.MaxSpreads}");
        if (e.NoDotUnder > 0)
        {
            var late = dotPresses.Where(u => u.EnemyLeft < e.NoDotUnder).ToList();
            if (late.Count > 0)
                fails.Add($"DoT on an enemy with under {e.NoDotUnder:0}s to live: {string.Join(", ", late.Select(u => $"{u.Name} on mob {u.Enemy + 1} at {u.At:0}s ({u.EnemyLeft:0.0}s left)"))}");
        }
        if (dotPresses.Count > 0)
            o.WriteLine($"  DoTs: {string.Join(", ", dotPresses.GroupBy(u => u.Enemy).OrderBy(x => x.Key).Select(x => $"mob {x.Key + 1} x{x.Count()}"))}; spread presses {dotPresses.Count(u => u.Spread)}");

        // Standing in melee the whole fight: a ranged filler GCD is never right.
        if (fight.OutOfMelee.Count == 0)
        {
            var fillers = r.Log.Where(u => u.At > 0.5 && job.ByName.TryGetValue(u.Name, out var ba) && Planner.IsRangedFiller(ba) && !ba.Def.RangedOk).ToList(); // the pull itself may be ranged
            if (fillers.Count > 0) fails.Add($"ranged filler in melee range: {string.Join(", ", fillers.Select(u => $"{u.Name} at {u.At:0}s"))}");
        }

        // A faster GCD means more damage (striking dummy): checked at a second GCD for every job.
        if (e.Fight.Length == 0)
        {
            var g2 = e.GcdLength2 > 0 ? e.GcdLength2 : Math.Round(e.GcdLength - 0.10, 2);
            var r2 = new FightSim(job, Fight(null, e.Seconds), g2).Run();
            o.WriteLine($"  second GCD {g2:0.00}: {r2.PotencyPerSecond:0.0} potency/s (at {e.GcdLength:0.00}: {r.PotencyPerSecond:0.0})");
            if (r2.PotencyPerSecond <= r.PotencyPerSecond)
                fails.Add($"faster GCD {g2:0.00} does less damage: {r2.PotencyPerSecond:0.0} potency/s vs {r.PotencyPerSecond:0.0} at {e.GcdLength:0.00}");
            fails.AddRange(r2.Errors.Take(3).Select(p => $"planner at {g2:0.00}: " + p));
            if (r.AoeOnOne.Count > 0) fails.Add("AoE on one target while its single-target version was ready: " + string.Join(", ", r.AoeOnOne.Take(5)));
        }
        if (fails.Count == 0) o.WriteLine($"  PASS {Path.GetFileName(file)}");
        else
        {
            // What the planner did and weighed, first 60 s: the failure explains itself.
            var tr = new FightSim(job, Fight(null, 60), e.GcdLength) { Trace = true };
            tr.Run();
            foreach (var line in tr.TraceLines) o.WriteLine("    " + line);
            failed = true;
            foreach (var f in fails) o.WriteLine($"  FAIL {Path.GetFileName(file)}: {f}");
            // GitHub shows these as annotations on the pull request.
            o.WriteLine($"::error title=Rotation check {e.Job}::{string.Join("; ", fails)}");
        }
        return failed;
    }
}
