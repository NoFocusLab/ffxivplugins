using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CombatPilot.Engine;
using Newtonsoft.Json;
using SimState = CombatPilot.Engine.Sim;

namespace CombatPilot.Sim;

/// <summary>
/// dotnet run --project CombatPilot.Sim -- check                 every expectations file (CI)
/// dotnet run --project CombatPilot.Sim -- run DRG [fight.json]  one job on a fight (default: 5-min dummy), report to stdout
/// dotnet run --project CombatPilot.Sim -- heal-replay SGE log.jsonl.gz [p2]  heal planner vs the real healer in a Combat Recorder log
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
        var sim = new FightSim(job, Fight(null, Math.Max(to + 1, 60)), double.TryParse(Environment.GetEnvironmentVariable("SIM_GCD"), out var tg) ? tg : e.GcdLength) { Trace = true };
        var r = sim.Run();
        foreach (var u in r.Log.Where(u => u.At >= from && u.At <= to)) Console.WriteLine($"{u.At,7:0.00} {(u.Gcd ? "GCD " : "oGCD")} {u.Name}");
        Console.WriteLine("---- decisions");
        foreach (var l in sim.TraceLines) if (double.TryParse(l.Trim().Split(' ')[0], out var t) && t >= from && t <= to) Console.WriteLine(l);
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

    private static void Print(SimResult r)
    {
        Console.WriteLine($"{r.Job} on {r.Fight}: {r.Seconds:0}s, {r.PotencyPerSecond:0.0} potency/s ({r.PotencyPerSecondWithLeft:0.0} with what's left), lost GCD time {r.LostGcdSeconds:0.0}s (clipping {r.ClipSeconds:0.0}s)");
        foreach (var p in r.BindProblems) Console.WriteLine("  data: " + p);
        foreach (var p in r.OpenerProblems) Console.WriteLine("  opener: " + p);
        foreach (var e in r.Errors.Take(5)) Console.WriteLine("  planner: " + e);
        Console.WriteLine("  per minute: " + string.Join(", ", r.PerMinute().OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value:0.00}")));
        if (Environment.GetEnvironmentVariable("SIM_LOG") == "1") Console.WriteLine("  left at the end: " + r.EndState);
        // SIM_LOG=1: every press (time, action, the enemy a DoT went on).
        if (Environment.GetEnvironmentVariable("SIM_LOG") == "1")
            foreach (var u in r.Log)
                Console.WriteLine($"    {u.At,6:0.0} {(u.Gcd ? "GCD " : "oGCD")} {u.Name}{(u.Enemy >= 0 ? $" -> mob {u.Enemy + 1}{(u.Spread ? " (spread)" : "")} ({u.EnemyLeft:0}s left)" : "")}  {u.Damage:0}");
    }

    /// <summary>Every CombatPilot.Sim/expect/*.json: run, compare, report. Non-zero exit on any failure.</summary>
    private static int CheckAll()
    {
        var dir = Path.Combine(Data.Root(), "CombatPilot.Sim", "expect");
        var failures = 0;
        // Every job file lists all of its role's actions (Monk, Reaper and Viper shipped without True North).
        foreach (var jf in Directory.GetFiles(Path.Combine(Data.Root(), "CombatPilot", "Jobs"), "*.json").OrderBy(f => f))
        {
            var jd = JsonConvert.DeserializeObject<CombatPilot.Jobs.JobDef>(File.ReadAllText(jf))!;
            var have = jd.Actions.Select(a => a.Name).ToHashSet();
            var missing = CombatPilot.Jobs.RoleActions.For(jd.Job).Where(n => !have.Contains(n)).ToList();
            // Positionals as the game's own descriptions give them (Jay: those are the authority).
            var data = Data.Actions(jd.Job);
            foreach (var a in jd.Actions)
            {
                if (!data.TryGetValue(a.Name, out var row) || (row.Positional == null && a.Positional == null)) continue;
                if (row.Positional == a.Positional && Math.Abs(row.PositionalBonus - a.PositionalBonus) < 0.01) continue;
                failures++;
                Console.WriteLine($"  FAIL {Path.GetFileName(jf)}: {a.Name} positional {a.Positional ?? "none"} +{a.PositionalBonus}, tooltip {row.Positional ?? "none"} +{row.PositionalBonus}");
                Console.WriteLine($"::error title=Positional {jd.Job}::{a.Name}: job file {a.Positional ?? "none"} +{a.PositionalBonus}, tooltip {row.Positional ?? "none"} +{row.PositionalBonus}");
            }
            if (missing.Count == 0) continue;
            failures++;
            Console.WriteLine($"  FAIL {Path.GetFileName(jf)}: role actions missing: {string.Join(", ", missing)}");
            Console.WriteLine($"::error title=Role actions {jd.Job}::missing {string.Join(", ", missing)}");
        }
        foreach (var file in Directory.GetFiles(dir, "*.json").OrderBy(f => f))
        {
            if (Environment.GetEnvironmentVariable("SIM_ONLY") is { } only && !Path.GetFileName(file).StartsWith(only)) continue;
            var e = JsonConvert.DeserializeObject<Expectations>(File.ReadAllText(file))!;
            var def = Data.Job(e.Job);
            var job = Data.Bind(def, 100, out var problems);
            var fight = e.Fight.Length > 0 ? FightTimeline.Load(Path.Combine(dir, "..", "fights", e.Fight)) : Fight(null, e.Seconds);
            // Raid-style party buffs every 2 minutes (+15% for 20 s, from 7 s), as The Balance assumes.
            if (Environment.GetEnvironmentVariable("SIM_RAIDBUFFS") == "1") fight.StandardPartyBuffsFrom = 7;
            var sim = new FightSim(job, fight, e.GcdLength);
            if (Environment.GetEnvironmentVariable("SIM_POLICY") == "1") sim.Policy = Policies.For(e.Job, job);
            // SIM_TRACE=1: every decision with what was weighed (this fight, not the dummy).
            if (Environment.GetEnvironmentVariable("SIM_TRACE") == "1") sim.Trace = true;
            var r = sim.Run();
            r.BindProblems = problems;
            r.OpenerProblems = sim.CheckOpener(100);
            Print(r);
            foreach (var line in sim.TraceLines) Console.WriteLine("    " + line);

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
                if (shortWins.Count > wr.Allowed && wr.ReportOnly) Console.WriteLine($"  note: {wr.After} windows short {shortWins.Count}/{starts.Count}: {string.Join("; ", shortWins.Take(6))}");
                else if (shortWins.Count > wr.Allowed) fails.Add($"{wr.After} windows short {shortWins.Count}/{starts.Count}: {string.Join("; ", shortWins.Take(6))}");
            }
            foreach (var nw in e.NeverWhen)
            {
                var bad = r.Log.Where(u => u.Name == nw.Action && u.StacksBefore.GetValueOrDefault(nw.Status) >= nw.AtLeast).Select(u => u.At.ToString("0")).ToList();
                if (bad.Count > nw.Allowed) fails.Add($"{nw.Action} with {nw.Status} >= {nw.AtLeast}: {bad.Count}x (at {string.Join(", ", bad.Take(8))} s)");
                else if (bad.Count > 0) Console.WriteLine($"  note: {nw.Action} with {nw.Status} >= {nw.AtLeast}: {bad.Count}x (allowed {nw.Allowed})");
            }
            var rows = Data.Actions(e.Job);
            foreach (var (name, maxHeld) in e.MaxHeldSeconds)
            {
                if (!rows.TryGetValue(name, out var row) || row.Recast <= 0) continue;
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
                Console.WriteLine($"  DoTs: {string.Join(", ", dotPresses.GroupBy(u => u.Enemy).OrderBy(x => x.Key).Select(x => $"mob {x.Key + 1} x{x.Count()}"))}; spread presses {dotPresses.Count(u => u.Spread)}");

            // Standing in melee the whole fight: a ranged filler GCD is never right.
            if (fight.OutOfMelee.Count == 0)
            {
                var fillers = r.Log.Where(u => u.At > 0.5 && job.ByName.TryGetValue(u.Name, out var ba) && Planner.IsRangedFiller(ba) && !ba.Def.RangedOk).ToList(); // the pull itself may be ranged
                if (fillers.Count > 0) fails.Add($"ranged filler in melee range: {string.Join(", ", fillers.Select(u => $"{u.Name} at {u.At:0}s"))}");
            }

            if (fails.Count == 0) Console.WriteLine($"  PASS {Path.GetFileName(file)}");
            else
            {
                // What the planner did and weighed, first 60 s: the failure explains itself.
                var tr = new FightSim(job, Fight(null, 60), e.GcdLength) { Trace = true };
                tr.Run();
                foreach (var line in tr.TraceLines) Console.WriteLine("    " + line);
                failures++;
                foreach (var f in fails) Console.WriteLine($"  FAIL {Path.GetFileName(file)}: {f}");
                // GitHub shows these as annotations on the pull request.
                Console.WriteLine($"::error title=Rotation check {e.Job}::{string.Join("; ", fails)}");
            }
        }
        return failures == 0 ? 0 : 1;
    }
}
