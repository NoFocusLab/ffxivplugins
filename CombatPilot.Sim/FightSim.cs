using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using CombatPilot.Engine;
using CombatPilot.Jobs;
using SimState = CombatPilot.Engine.Sim;

namespace CombatPilot.Sim;

/// <summary>One action that went out in a simulated fight.</summary>
public sealed record Used(double At, string Name, bool Gcd, double Damage, Dictionary<string, int> StacksBefore)
{
    /// <summary>Single-target DoT actions: which enemy it went on (0-based, -1: none) and its seconds left to live.</summary>
    public int Enemy { get; init; } = -1;
    /// <summary>Pressed on an enemy other than your target.</summary>
    public bool Spread { get; init; }
    public double EnemyLeft { get; init; } = 999;
}

public sealed class SimResult
{
    public string Job = "";
    public string Fight = "";
    public double Seconds;
    public double Potency;
    public double PotencyPerSecond => Seconds > 0 ? Potency / Seconds : 0;
    public List<Used> Log = new();
    /// <summary>Seconds the GCD sat ready with nothing pressed, plus GCDs pushed back by oGCD animations.</summary>
    public double LostGcdSeconds;
    public double ClipSeconds;
    public List<string> OpenerProblems = new();
    public List<string> BindProblems = new();
    public List<string> Errors = new();
    /// <summary>An AoE pressed with one enemy to hit while its single-target version (job file aoeOf) was usable.</summary>
    public List<string> AoeOnOne = new();
    /// <summary>Resources left when the fight ended (gauge, MP, stacks worth something later).</summary>
    public string EndState = "";
    /// <summary>Those resources' worth in potency (gauge and stacks at the job file's end-of-plan values).</summary>
    public double EndValue;
    /// <summary>Potency per second counting what's left at the end (the next pull gets it).</summary>
    public double PotencyPerSecondWithLeft => Seconds > 0 ? (Potency + EndValue) / Seconds : 0;

    public Dictionary<string, double> PerMinute() =>
        Log.GroupBy(u => u.Name).ToDictionary(g => g.Key, g => g.Count() / Seconds * 60);
}

/// <summary>
/// Runs Combat Pilot's planner through a fight. The "world" is the engine's own Sim, advanced by
/// the actions the planner picks; each decision sees the world as a GameState, exactly like in
/// game. Damage is expected damage (crit/direct hit averaged), positionals land (a dummy that never
/// turns; positioning is tested in game), the target is in melee range except in OutOfMelee windows.
/// </summary>
public sealed class FightSim
{
    private readonly JobBinding job;
    private readonly FightTimeline fight;
    private readonly PlannerSettings set;
    private readonly double gcd;
    /// <summary>Every enemy: [from, dies]. Id in the world = index + 1.</summary>
    private readonly List<double[]> enemies;
    private readonly bool dummy;
    /// <summary>The look-ahead live runs with (Configuration.HorizonGcds as set in game: 12).</summary>
    public const int LiveHorizonGcds = 12;

    /// <summary>A fixed reference rotation to run instead of the planner (null: planner). Unusable picks fall back to the planner.</summary>
    public Func<SimState, bool, string?>? Policy;
    /// <summary>Record each decision with the alternatives weighed (failing checks print it).</summary>
    public bool Trace;
    public List<string> TraceLines { get; } = new();

    public FightSim(JobBinding job, FightTimeline fight, double gcdLength = 2.5, PlannerSettings? settings = null)
    {
        this.job = job;
        this.fight = fight;
        gcd = gcdLength;
        enemies = fight.EnemyList();
        // Live, a training dummy never has a time to kill (0.15.3); a real fight ends.
        dummy = fight.Name.Contains("dummy", StringComparison.OrdinalIgnoreCase);
        set = settings ?? new PlannerSettings();
        if (Environment.GetEnvironmentVariable("SIM_BEAM") is { } bw) set.BeamWidth = int.Parse(bw);
        if (Environment.GetEnvironmentVariable("SIM_ROOTKEEP") is { } rk) Planner.RootKeep = int.Parse(rk);
        // Same as live: Combat Pilot plans max(your setting, the job's minimum) GCDs ahead, capped at 12,
        // Your setting is 12 (default 6). The simulator used 6 here, so it never tested what the game ran.
        set.HorizonGcds = Math.Clamp(Math.Max(LiveHorizonGcds, job.Def.MinHorizonGcds), 2, 12);
        // Experiments: SIM_HORIZON=70 looks ~2.5 minutes ahead (offline only; live stays at 12 max).
        if (Environment.GetEnvironmentVariable("SIM_HORIZON") is { } hz) set.HorizonGcds = int.Parse(hz);
        Planner.PureDamage = Environment.GetEnvironmentVariable("SIM_PURE") == "1";
        set.StaticRules = Environment.GetEnvironmentVariable("SIM_RULES") == "1";
        Planner.HorizonSeconds = Environment.GetEnvironmentVariable("SIM_SECONDS") is { } hs ? double.Parse(hs) : 0;
        Planner.FillRate = Environment.GetEnvironmentVariable("SIM_FILL") is { } fr ? double.Parse(fr) : job.Def.PotencyPerSecondFor(job.Level);
        set.NoPull = false;
        // Experiment: SIM_NOSPREAD=1 keeps single-target DoTs on your target only.
        if (Environment.GetEnvironmentVariable("SIM_NOSPREAD") == "1") set.SpreadDots = false;
        if (Environment.GetEnvironmentVariable("SIM_SPREADDEPTH") is { } sd) Planner.SpreadDepth = int.Parse(sd);
        Planner.KeepMpValue = Environment.GetEnvironmentVariable("SIM_MPEND") == "1";
        set.WalkWithin = gcd;
        set.RaidBuffs = job.Actions.Where(a => a.Def.Grants.Any(gr => gr.Status != null && RaidBuffs.ByName.ContainsKey(gr.Status))).Select(a => a.Name).Concat(BurstHolds.Along).ToHashSet();
        // A fight with party buffs has a party: your own raid buff going out late costs it damage. Experiment: SIM_LATE scales it.
        if (fight.PartyBuffs.Count > 0 || fight.StandardPartyBuffsFrom > 0)
            set.LateCosts = RaidBuffs.LateCosts(job, RaidBuffs.FullPartyWithout(job.Def.Job) * (Environment.GetEnvironmentVariable("SIM_LATE") is { } lc ? double.Parse(lc) : 1));
        if (job.Def.Travel is { } tr) { set.ReserveAction = tr.Action; set.ReserveKeep = tr.Keep; }
    }

    private SimState NewWorld()
    {
        var w = new SimState
        {
            Pos = new PositionInfo { Omni = true },
            statusDefs = job.Def.Statuses,
            MpRegenPerTick = job.Def.MpRegenPerTick,
            Mp = 10000,
            SpeedScale = gcd / 2.5,
            // Fixed seed: chance procs (Hawk's Eye, Silken Symmetry) roll the same every run, so checks are repeatable.
            Rng = new Random(Environment.GetEnvironmentVariable("SIM_SEED") is { } seed ? int.Parse(seed) : 7),
        };
        var data = Data.Actions(job.Def.Job);
        foreach (var a in job.Actions)
        {
            if (a.CooldownGroup < 0 || w.Cd.ContainsKey(a.CooldownGroup)) continue;
            var row = data[a.Name];
            // Charges at this level: traits add them (Onslaught 2, 3 from 88). The job file's number is level 100's.
            var max = row.ChargesFor(job.Level) ?? (a.Def.Charges > 0 ? a.Def.Charges : Math.Max(1, row.MaxCharges));
            w.Cd[a.CooldownGroup] = new CdState { MaxCharges = max, Charges = max, RecastPerCharge = Math.Max(0.5, row.RecastFor(job.Level)), NextChargeIn = 0 };
        }
        if (fight.PartyBuffs.Count > 0)
            foreach (var b in fight.PartyBuffs) w.PartyBuffs.Add((b.Mult, b.From, b.Until));
        else if (fight.StandardPartyBuffsFrom > 0)
            for (var t = fight.StandardPartyBuffsFrom; t < fight.Duration; t += 120) w.PartyBuffs.Add((1.15, t, t + 20));
        foreach (var d in fight.Downtime) w.Downtime.Add((d[0], d[1]));
        return w;
    }

    /// <summary>The world as the planner would read it from the game at time T.</summary>
    private GameState Read(SimState w)
    {
        var now = w.T;
        var tid = TargetAt(now);
        var g = new GameState
        {
            GcdRemaining = Math.Max(0, w.GcdReadyAt - now),
            GcdLength = gcd,
            AnimationLock = Math.Max(0, w.LockUntil - now),
            Gauge = w.Gauge,
            Mp = (int)w.Mp,
            MaxMp = w.MaxMp,
            Combo = w.Combo != null && w.ComboUntil > now ? w.Combo : null,
            ComboRemaining = Math.Max(0, w.ComboUntil - now),
            Cooldowns = new Dictionary<int, CdState>(w.Cd),
            HasTarget = !fight.In(fight.Downtime, now) && tid != 0,
            TargetId = tid,
            InCombat = true,
            TargetEngaged = true,
            TargetTtk = tid == 0 ? 999 : Ttk(tid, now),
            Position = new PositionInfo { Omni = true },
            PlayerMoving = fight.In(fight.Moving, now),
        };
        foreach (var (name, v) in w.Statuses)
        {
            if (v.Until <= now || v.Stacks <= 0) continue;
            // Your DoTs are kept per enemy in the world ("Dia@2"): your target's read back as plain "Dia".
            var at = name.LastIndexOf('@');
            if (at < 0) g.Statuses[name] = (v.Until - now, v.Stacks);
            else if (ulong.Parse(name[(at + 1)..]) == tid) g.Statuses[name[..at]] = (v.Until - now, v.Stacks);
        }
        foreach (var (mult, from, until) in w.PartyBuffs)
            if (until > now) g.PartyBuffs.Add((mult, from - now, until - now));
        foreach (var (from, until) in w.Downtime)
            if (until > now) g.Downtime.Add((from - now, until - now));
        var melee = !fight.In(fight.OutOfMelee, now);
        // Everything alive is in range of every AoE, your target first.
        var alive = Alive(now).OrderBy(id => id == tid ? 0 : 1).ToList();
        foreach (var a in job.Actions)
        {
            if (a.IsItem) continue;
            if (melee || a.Def.Ranged || a.Def.RangedOk) g.InRange.Add(a.Id);
            // Out of melee only ranged AoEs land (Circle of Scorn around you hits nothing from 20 y).
            if (a.IsAoe) g.HitTtks[a.Id] = melee || a.Def.Ranged || a.Def.RangedOk ? alive.Select(id => Ttk(id, now)).ToArray() : Array.Empty<double>();
        }
        foreach (var id in alive)
        {
            var dots = new Dictionary<string, double>();
            var suffix = "@" + id;
            foreach (var (name, v) in w.Statuses)
                if (v.Until > now && name.EndsWith(suffix)) dots[name[..^suffix.Length]] = v.Until - now;
            g.Enemies.Add(new EnemyInfo(id, $"Mob {id}", Vector3.Zero, 1, true, id == tid, Ttk(id, now))
            {
                Dots = dots,
                DotReach = job.Actions.Where(a => SimState.Spreadable(a, job) && g.InRange.Contains(a.Id)).Select(a => a.Id).ToHashSet(),
                OnUs = true,
            });
        }
        return g;
    }

    /// <summary>Your target now: the first enemy alive (0: none).</summary>
    private ulong TargetAt(double now)
    {
        for (var i = 0; i < enemies.Count; i++)
            if (enemies[i][0] <= now && now < enemies[i][1]) return (ulong)i + 1;
        return 0;
    }

    private IEnumerable<ulong> Alive(double now) =>
        Enumerable.Range(0, enemies.Count).Where(i => enemies[i][0] <= now && now < enemies[i][1]).Select(i => (ulong)i + 1);

    /// <summary>When an enemy dies, on the world's clock (999+: never, a dummy).</summary>
    private double Dies(ulong id) => dummy ? SimState.NoDeath * 10 : enemies[(int)id - 1][1];

    /// <summary>Seconds it has left to live as the planner sees it (999: dummy).</summary>
    private double Ttk(ulong id, double now) => dummy ? 999 : Math.Max(0.1, enemies[(int)id - 1][1] - now);

    /// <summary>Single-target actions that put a DoT on their target: the world keeps those per enemy.</summary>
    private bool DotsPerEnemy(BoundAction a) => !a.IsAoe && SimState.DotsOf(a, job).Any();

    /// <summary>Requirements, with the target's DoTs as "the target's" (Dia's refresh window, Iron Jaws).</summary>
    private bool AllowedNow(SimState w, BoundAction a)
    {
        var tid = TargetAt(w.T);
        if (!DotsPerEnemy(a) || tid == 0) return w.Allowed(a, job);
        w.SwapDots(a, job, tid);
        var ok = w.Allowed(a, job);
        w.SwapDots(a, job, tid);
        return ok;
    }

    /// <summary>Press an action in the world (the same steps the planner takes in its look-ahead). Onto: another enemy (a DoT spread).</summary>
    private double Press(SimState w, BoundAction a, SimResult r, ulong onto = 0)
    {
        var now = w.T;
        var down = fight.In(fight.Downtime, now);
        var tid = TargetAt(now);
        var alive = Alive(now).OrderBy(id => id == tid ? 0 : 1).ToList();
        var before = w.Statuses.Where(x => x.Value.Until > now && x.Value.Stacks > 0).ToDictionary(x => x.Key, x => x.Value.Stacks);
        var on = onto != 0 ? onto : DotsPerEnemy(a) ? tid : 0;
        // The one-target rule (aoeOf, 0.27.1): never the AoE on a single enemy while its single-target version is ready.
        if (a.Def.AoeOf != null && !down && alive.Count == 1)
            foreach (var n in a.Def.AoeOf.Split('|'))
                if (job.ByName.TryGetValue(n, out var st) && st != a && w.Ready(st) && AllowedNow(w, st))
                { r.AoeOnOne.Add($"{a.Name} at {now:0.0}s ({n} was ready)"); break; }
        double dmg;
        if (on != 0)
        {
            var hits = down || !alive.Contains(on) ? 0 : 1;
            w.SwapDots(a, job, on);
            dmg = w.Apply(a, job, hits, set.CritDhFactor, set.CritFactor, new[] { Dies(on) });
            w.SwapDots(a, job, on);
        }
        else
        {
            var hits = down || tid == 0 ? 0 : a.IsAoe ? alive.Count : 1;
            var lives = a.IsAoe ? alive.Select(Dies).ToArray() : new[] { tid == 0 ? 0 : Dies(tid) };
            dmg = w.Apply(a, job, hits, set.CritDhFactor, set.CritFactor, lives);
        }
        if (a.IsGcd)
        {
            w.GcdReadyAt = now + a.GcdTimeAt(gcd) * w.LastRecastMult;
            w.LastGcdAt = now;
            w.LockUntil = now + Math.Max(Math.Max(SimState.GcdLock, a.Def.WeaveFrom), w.LastCast > 0 ? w.LastCast + 0.1 : 0);
        }
        else
        {
            var lockFor = a.Def.AnimationLock > 0 ? a.Def.AnimationLock : SimState.OgcdLock;
            w.LockUntil = now + lockFor;
            if (w.LockUntil > w.GcdReadyAt)
            {
                r.ClipSeconds += w.LockUntil - w.GcdReadyAt;
                w.GcdReadyAt = w.LockUntil;
            }
        }
        r.Log.Add(new Used(now, a.Name, a.IsGcd, dmg, before)
        {
            Spread = onto != 0,
            Enemy = on != 0 ? (int)on - 1 : -1,
            EnemyLeft = on != 0 ? Ttk(on, now) : 999,
        });
        return dmg;
    }

    /// <summary>The fight with the planner choosing everything (the opener is checked separately).</summary>
    public SimResult Run(bool opener = true)
    {
        var r = new SimResult { Job = job.Def.Job, Fight = fight.Name, Seconds = fight.Duration };
        var w = NewWorld();
        // Like live: the job's opener runs first (button by button), then the planner takes over.
        // Without it the simulator started every fight from the planner's own choices, so cooldowns
        // lined up differently than in game and burst checks passed that failed live.
        // Trash packs (adds from the pull) start without a countdown: no opener, straight to the planner.
        // In combat from the pull: when there's no opener to run (packs, or a level below every opener).
        if (fight.Adds.Count > 0 || !opener || !job.Def.Openers.Any(o => o.MinLevel <= job.Level))
            foreach (var cs in job.Def.CombatStatuses) w.Statuses[cs.Status!] = (w.T + cs.Duration, Math.Max(1, cs.Stacks));
        if (opener && fight.Adds.Count == 0 && job.Def.Openers.FirstOrDefault(o => o.MinLevel <= job.Level) is { } op)
        {
            Prepull(w, op, r);
            foreach (var step in op.Steps)
                for (var k = 0; k < step.Count; k++)
                {
                    if (step[k] == "Potion" || !job.ByName.TryGetValue(step[k], out var a)) continue;
                    var at = a.IsGcd ? Math.Max(w.GcdReadyAt, w.LockUntil) : w.LockUntil;
                    w.AdvanceTo(Math.Max(w.T, at));
                    if (!w.Ready(a) || !AllowedNow(w, a)) continue;
                    r.Potency += Press(w, a, r);
                }
        }
        var guard = 0;
        while (w.T < fight.Duration && guard++ < 20000)
        {
            if (w.LockUntil > w.T + 1e-6) { w.AdvanceTo(w.LockUntil); continue; }
            var forGcd = w.GcdReadyAt <= w.T + 1e-6;
            if (!forGcd && w.T + SimState.OgcdLock > w.GcdReadyAt + 0.05) { w.AdvanceTo(w.GcdReadyAt); continue; }
            var g = Read(w);
            if (Policy != null)
            {
                // A fixed reference rotation in place of the planner.
                var pick = Policy(w, forGcd);
                if (pick != null && job.ByName.TryGetValue(pick, out var pa) && w.Ready(pa) && AllowedNow(w, pa) &&
                    (!forGcd || pa.IsGcd) && (forGcd || !pa.IsGcd))
                { r.Potency += Press(w, pa, r); continue; }
                if (pick != null) r.Errors.Add($"{w.T:0.0}s: policy picked {pick}, not usable");
                if (!forGcd) { w.AdvanceTo(w.GcdReadyAt); continue; }
            }
            set.PartyHold = fight.PartyHolds.Where(h => w.T < h[1] && w.T + 60 >= h[0]).Select(h => ((double, double)?)(Math.Max(0, h[0] - w.T), h[1] - w.T)).FirstOrDefault();
            var d = Planner.Decide(g, job, set, forGcd);
            if (d.Error != null) { r.Errors.Add($"{w.T:0.0}s: {d.Error}"); w.AdvanceTo(w.T + 0.1); continue; }
            if (d.Action == null)
            {
                if (forGcd)
                {
                    // Holding the GCD: lost time unless the target is gone.
                    if (g.HasTarget) r.LostGcdSeconds += 0.1;
                    w.AdvanceTo(w.T + 0.1);
                }
                else
                {
                    if (Trace) TraceLines.Add($"{w.T,6:0.00} oGCD (none)               | " + string.Join(", ", d.RootScores.OrderByDescending(x => x.Value).Take(4).Select(x => $"{x.Key} {x.Value - d.Score:+0;-0}")) + (d.Excluded is { Count: > 0 } ex ? " | excluded: " + string.Join("; ", ex.Take(6)) : "") +
                        string.Concat(d.RootScores.OrderByDescending(x => x.Value).Take(3).Select(x =>
                            $"\n         {x.Key} {x.Value - d.Score:+0;-0} (damage {d.RootDamage.GetValueOrDefault(x.Key):0}, rest {x.Value - d.RootDamage.GetValueOrDefault(x.Key):0}): {string.Join(" > ", d.RootPaths.GetValueOrDefault(x.Key) ?? new())}")));
                    w.AdvanceTo(w.GcdReadyAt);
                }
                continue;
            }
            if (Trace)
                TraceLines.Add($"{w.T,6:0.00} {(forGcd ? "GCD " : "oGCD")} {d.Label,-20} | " +
                    string.Join(", ", d.RootScores.OrderByDescending(x => x.Value).Take(4).Select(x => $"{x.Key} {x.Value - d.Score:+0;-0}")) +
                    $" | mp {w.Mp:0} gauge {w.Gauge}, " + string.Join(" ", w.Statuses.Where(s => s.Value.Until > w.T).Select(s => $"{s.Key}{(s.Value.Stacks > 1 ? "x" + s.Value.Stacks : "")}:{s.Value.Until - w.T:0}")) +
                    " | cd " + string.Join(" ", w.Cd.Where(c => c.Value.Charges < c.Value.MaxCharges).Select(c => $"{c.Key}:{c.Value.Charges}/{c.Value.MaxCharges}@{c.Value.NextChargeIn:0}")) +
                    string.Concat(d.RootScores.OrderByDescending(x => x.Value).Take(3).Select(x =>
                        $"\n         {x.Key} {x.Value - d.Score:+0;-0} (damage {d.RootDamage.GetValueOrDefault(x.Key):0}, rest {x.Value - d.RootDamage.GetValueOrDefault(x.Key):0}): {string.Join(" > ", d.RootPaths.GetValueOrDefault(x.Key) ?? new())}")));
            r.Potency += Press(w, d.Action, r, d.Onto);
        }
        r.LostGcdSeconds += r.ClipSeconds;
        // What's left at the end carries to the next pull in a dungeon: gauge and stacks at the job file's
        // end-of-plan values (the planner's own); MP isn't counted (it refills between pulls).
        r.EndValue = w.Gauge * (job.Def.Gauge?.ValuePerUnit ?? 0) + w.Statuses
            .Where(x => x.Value.Until > w.T && x.Value.Stacks > 0 && !x.Key.Contains('@'))
            .Sum(x => job.Def.Statuses.TryGetValue(x.Key, out var sd) ? sd.TerminalValueFor(job.Level) * Math.Max(1, x.Value.Stacks) : 0);
        r.EndState = $"gauge {w.Gauge}, mp {w.Mp:0}, " + string.Join(" ", w.Statuses.Where(x => x.Value.Until > w.T && x.Value.Stacks > 0 && !x.Key.Contains('@') &&
            job.Def.Statuses.TryGetValue(x.Key, out var sd) && sd.TerminalValueFor(job.Level) > 0).Select(x => $"{x.Key} x{x.Value.Stacks}"));
        return r;
    }

    /// <summary>
    /// Pre-pull presses and the gauge at the pull. They happened before 0, so they don't hold up the
    /// first GCD; their cooldowns start at the pull ([Estimate] a few seconds pessimistic).
    /// </summary>
    private void Prepull(SimState w, OpenerDef op, SimResult r)
    {
        foreach (var cs in job.Def.CombatStatuses) w.Statuses[cs.Status!] = (w.T + cs.Duration, Math.Max(1, cs.Stacks));
        if (op.StartGauge > 0) w.Gauge = op.StartGauge;
        foreach (var p in op.PrepullPresses)
        {
            if (!job.ByName.TryGetValue(p.Action, out var a) || !w.Ready(a) || !AllowedNow(w, a)) continue;
            Press(w, a, r);
        }
        w.GcdReadyAt = 0;
        w.LockUntil = 0;
        w.LastGcdAt = -10;
        if (op.StartGauge > 0) w.Gauge = op.StartGauge;
    }

    /// <summary>
    /// The job file's opener, step by step from the pull: each step must be usable (cooldown,
    /// requirements, combo) when its turn comes. Catches openers that don't fit the job data.
    /// </summary>
    public List<string> CheckOpener(int level)
    {
        var problems = new List<string>();
        var op = job.Def.Openers.FirstOrDefault(o => o.MinLevel <= level);
        if (op == null) return problems;
        var w = NewWorld();
        var r = new SimResult();
        foreach (var p in op.PrepullPresses)
            if (!job.ByName.ContainsKey(p.Action)) problems.Add($"pre-pull: {p.Action} isn't a bound action at level {level}");
        Prepull(w, op, r);
        for (var i = 0; i < op.Steps.Count; i++)
        {
            for (var k = 0; k < op.Steps[i].Count; k++)
            {
                var name = op.Steps[i][k];
                if (name == "Potion") continue;
                if (!job.ByName.TryGetValue(name, out var a)) { problems.Add($"step {i + 1}: {name} isn't a bound action at level {level}"); continue; }
                if (a.IsGcd != (k == 0)) problems.Add($"step {i + 1}: {name} is {(a.IsGcd ? "a GCD" : "an oGCD")} but sits {(k == 0 ? "first" : "as a weave")}");
                var at = a.IsGcd ? Math.Max(w.GcdReadyAt, w.LockUntil) : w.LockUntil;
                w.AdvanceTo(Math.Max(w.T, at));
                if (!w.Ready(a)) problems.Add($"step {i + 1}: {name} still on cooldown");
                else if (!AllowedNow(w, a)) problems.Add($"step {i + 1}: {name} not usable (requirements/combo/gauge)");
                Press(w, a, r);
            }
        }
        return problems;
    }
}
