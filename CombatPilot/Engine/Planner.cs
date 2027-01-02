using System;
using System.Collections.Generic;
using System.Linq;
using CombatPilot.Jobs;

namespace CombatPilot.Engine;

/// <summary>What the planner wants to do now, and how every other first move compares.</summary>
public sealed class Decision
{
    /// <summary>The action to press now; null = nothing (skip the weave, or hold the GCD).</summary>
    public BoundAction? Action;
    /// <summary>Press it on this enemy instead of your target (a DoT spread); 0 = your target.</summary>
    public ulong Onto;
    public string Label = "(nothing)";
    public bool ForGcd;
    public double Score;
    /// <summary>Best score reachable after each possible first move (label -> score).</summary>
    public Dictionary<string, double> RootScores = new();
    /// <summary>The best sequence found after each first move (simulator traces, debugging).</summary>
    public Dictionary<string, List<string>> RootPaths = new();
    public Dictionary<string, double> RootDamage = new();
    public List<string> Path = new();
    public string? Error;
    /// <summary>Something the planner refused at the root and why (logged as a note).</summary>
    public string? Guard;
    /// <summary>GCDs ruled out for the first move, with the reason (test logging).</summary>
    public List<string> Excluded = new();
    /// <summary>What the planner saw (combo, tracked buffs and timers, gauge, MP), for the log.</summary>
    public string State = "";
    public DateTime MadeAt = DateTime.UtcNow;
}

/// <summary>DRK holds MP only near a pending planned TBN. Re-evaluated each live decision; no reserve
/// out of sync, without a plan, or after the mitigation is pressed. A free Dark Arts spend costs no MP.</summary>
public static class TankResourceReserve
{
    public const uint Tbn = 7393;
    public const int TbnMp = 3000;
    public const double Window = 15;
    public static int MpFloor(string job, int level, double? due) => job == "DRK" && level >= 70 && due is >= 0 and <= Window ? TbnMp : 0;
    public static bool CanSpend(double mp, int cost, int floor) => cost <= 0 || mp - cost >= floor;
}

public sealed class PlannerSettings
{
    public int HorizonGcds = 6;
    public int BeamWidth = 48;
    /// <summary>[Estimate] a guaranteed critical direct hit vs an average hit (crit ~25%/+60%, DH ~20%/+25%).</summary>
    public double CritDhFactor = 1.65;
    /// <summary>[Estimate] a guaranteed critical hit (no direct hit) vs an average hit.</summary>
    public double CritFactor = 1.35;
    /// <summary>Weave slots to leave free in the current window (Mit Planner has a press due).</summary>
    public int ReservedWeaves;
    /// <summary>Burst actions held by the bar's toggle.</summary>
    public HashSet<string> Held = new();
    /// <summary>Your raid buffs (their press) and when they wait for the party's burst, seconds from now (see BurstHolds).</summary>
    public HashSet<string> RaidBuffs = new();
    public (double From, double Until)? PartyHold;
    /// <summary>What each second your raid buff sits ready costs the party, in your potency (RaidBuffs.LateCosts; empty: alone).</summary>
    public Dictionary<string, double> LateCosts = new();
    public AoeMode Aoe = AoeMode.Auto;
    /// <summary>
    /// Positional finisher already chosen (and walked for) when the combo step before it went out:
    /// the next GCD may not switch to a finisher for the other side.
    /// </summary>
    public string? CommittedFinisher;
    /// <summary>Hard rotation rules (no combo breaks, overcaps, dropped procs, held burst setup, ranged filler in melee). Off until they test clean at the live horizon.</summary>
    public bool StaticRules;
    /// <summary>Travel action whose charges above Keep are all the planner may spend.</summary>
    public string? ReserveAction;
    public int ReserveKeep;
    /// <summary>Don't use an AoE that would hit an enemy that isn't fighting yet.</summary>
    public bool NoPull = true;
    /// <summary>Ally-targeted actions with no one in reach to go on now.</summary>
    public HashSet<string> NoPartner = new();
    /// <summary>Seconds of walking that make True North unnecessary (about one GCD).</summary>
    public double WalkWithin = 2.5;
    /// <summary>MP kept back (raise toggle or imminent planned defensive use).</summary>
    public int MpFloor;
    /// <summary>Single-target DoTs may also go on other enemies fighting you (your target stays as it is).</summary>
    public bool SpreadDots = true;
}

/// <summary>
/// Looks ahead a few GCDs (with the weaves between them) and picks the first move of the best
/// sequence. Re-run every decision, so a missed GCD, a missed positional or walking out for a
/// mechanic just becomes the new starting point. Beam search: at each step only the best
/// BeamWidth sequences are kept (plus the best one for every possible first move, so every first
/// move gets a score for the report).
/// </summary>
public static class Planner
{
    private sealed class Node
    {
        public required Sim Sim;
        public bool NextIsGcd;
        public int WeavesLeft;
        public int Gcds;
        public string Root = "";
        public double Score;
    }

    /// <summary>[Estimate] seconds a proc needs left to count as usable later (2 GCDs).</summary>
    private const double ExpirySafety = 5.0;
    /// <summary>KeepForRange stacks go out in melee range too once the target has this long left (seconds).</summary>
    private const double KeepForRangeUntil = 15;

    [ThreadStatic] private static string? guardNote;
    [ThreadStatic] private static List<string>? excluded;

    private const string Skip = "(skip)";
    private const string Hold = "(hold)";

    public static Decision Decide(GameState g, JobBinding job, PlannerSettings set, bool forGcd)
    {
        var decision = new Decision { ForGcd = forGcd };
        // A live unavailable target is not a rotation failure. Dedicated downtime upkeep, healing,
        // raises and explicit queues run outside the damage planner; don't expend damage buffs here.
        if (!g.HasTarget) { decision.Label = forGcd ? Hold : Skip; decision.Guard = "no damageable target"; return decision; }
        guardNote = null;
        excluded = new List<string>();
        try
        {
            var start = Sim.From(g);
            start.statusDefs = job.Def.Statuses;
            start.MpRegenPerTick = job.Def.MpRegenPerTick;
            start.MpFloor = set.MpFloor;
            var root = new Node { Sim = start, NextIsGcd = forGcd };
            // When every enemy is expected to be dead (all with a time to live): MP left after that does
            // no damage (and refills between pulls), so it isn't worth anything at the plan's end.
            allDeadAt = g.Enemies.Count > 0 && g.Enemies.All(e => e.Ttk < Sim.NoDeath) && g.TargetTtk < Sim.NoDeath
                ? Math.Max(g.TargetTtk, g.Enemies.Max(e => e.Ttk)) : double.PositiveInfinity;
            // Said first, so the log's "out:" list shows it.
            foreach (var a in job.Actions)
                if (start.Ready(a) && HeldForReturn(start, a, job, allDeadAt)) excluded.Add($"{a.Name} (held for the boss to come back)");
                else if (start.Ready(a) && HeldForParty(start, a, set)) excluded.Add($"{a.Name} (held {set.PartyHold!.Value.Until - start.T:0} s for the party's burst)");
            if (!forGcd) root.WeavesLeft = Math.Max(0, WeavesBetween(Math.Max(0, start.LockUntil), start.GcdReadyAt) - set.ReservedWeaves);
            if (!forGcd && root.WeavesLeft == 0) { decision.Label = Skip; return decision; }
            // A proc that the next weaponskill throws away (Gunbreaker's Continuations) is free damage
            // in this weave window: take it. The look-ahead sometimes "skipped" it because its other
            // branches happened to explore better follow-ups (found by the simulator: Hypervelocity
            // lost after half the Burst Strikes).
            if (!forGcd)
                foreach (var a in job.Actions)
                {
                    if (a.IsGcd || a.Potency <= 0 || !Usable(start, a, job, set)) continue;
                    if (!a.Def.Requires.Any(r => r.Status != null && r.Not == null && job.Def.Statuses.TryGetValue(r.Status, out var rs) && rs.EndsOnGcd)) continue;
                    decision.Label = a.Name;
                    decision.Action = a;
                    decision.Path = new() { a.Name };
                    decision.Guard = "proc lost on the next GCD";
                    return decision;
                }

            horizonSec = HorizonSeconds > 0 ? HorizonSeconds : job.Def.HorizonFor(job.Level);
            fillRate = FillRate > 0 ? FillRate : job.Def.PotencyPerSecondFor(job.Level);
            horizonEnd = start.T + horizonSec;
            idleFree = null;
            lateCosts = null;
            // Everything dead before the buff has done much: keep it for the next pack.
            if (set.LateCosts.Count > 0 && allDeadAt > start.T + LateMinLife)
                foreach (var a in job.Actions)
                    if (a.CooldownGroup >= 0 && set.LateCosts.TryGetValue(a.Name, out var late)) (lateCosts ??= new())[a.CooldownGroup] = late;
            effectiveTerminal = EffectiveTerminalValues(start, g, job, set);
            var frontier = new List<Node> { root };
            var done = new List<Node>();
            var guard = 0;
            while (frontier.Count > 0 && guard++ < 2000)
            {
                var next = new List<Node>();
                foreach (var n in frontier)
                {
                    var children = Expand(n, g, job, set);
                    foreach (var c in children)
                    {
                        if (c.Root.Length == 0) c.Root = c.Sim.Path.Count > 0 ? c.Sim.Path[0] : (n.NextIsGcd ? Hold : Skip);
                        var finished = horizonSec > 0 ? c.NextIsGcd && c.Sim.GcdReadyAt >= horizonEnd : c.Gcds >= set.HorizonGcds && c.NextIsGcd;
                        if (finished) { c.Score = Score(c.Sim, job); done.Add(c); }
                        else { c.Score = Score(c.Sim, job); next.Add(c); }
                    }
                }
                frontier = Prune(next, set.BeamWidth);
            }

            if (done.Count == 0) { decision.Error = "no sequence found"; return decision; }
            foreach (var grp in done.GroupBy(d => d.Root))
            {
                var top = grp.OrderByDescending(d => d.Score).First();
                decision.RootScores[grp.Key] = top.Score;
                decision.RootPaths[grp.Key] = top.Sim.Path;
                decision.RootDamage[grp.Key] = top.Sim.Damage;
            }
            var best = done.OrderByDescending(d => d.Score).First();
            // A tie between two positional finishers (Reaper: Executioner's Gibbet and Gallows with no
            // Enhanced buff up) goes to the one for where you already stand. Seen live: Gibbet (flank)
            // picked from the rear, twice in one dungeon, on a +0 tie.
            if (forGcd && g.Position is { } pos && job.ByName.GetValueOrDefault(best.Root) is { Def.Positional: { } bp } &&
                pos.SafeSide != bp && !pos.Omni)
            {
                var here = done.Where(d => d.Root != best.Root && best.Score - d.Score <= 1.0 &&
                                           job.ByName.GetValueOrDefault(d.Root)?.Def.Positional == pos.SafeSide)
                               .OrderByDescending(d => d.Score).FirstOrDefault();
                if (here != null) best = here;
            }
            decision.Score = best.Score;
            decision.Path = best.Sim.Path;
            decision.Label = best.Root;
            // A DoT spread's label is "Dia → Goblin"; the action is the part before the arrow.
            decision.Action = job.ByName.GetValueOrDefault(best.Root) ?? job.ByName.GetValueOrDefault(best.Root.Split(SpreadArrow)[0]);
            decision.Onto = best.Sim.FirstOnto;
            decision.Guard = guardNote;
            decision.Excluded = excluded ?? new();
        }
        catch (Exception ex)
        {
            decision.Error = ex.Message;
            EngineLog.Warning(ex, "Combat Pilot planner failed");
        }
        return decision;
    }

    /// <summary>oGCDs that fit between two times without delaying the GCD.</summary>
    public static int WeavesBetween(double from, double gcdReadyAt) =>
        Math.Clamp((int)Math.Floor((gcdReadyAt - from + 0.05) / Sim.OgcdLock), 0, 2);

    private static List<Node> Prune(List<Node> nodes, int width)
    {
        if (nodes.Count <= width) return nodes;
        var sorted = nodes.OrderByDescending(n => n.Score).ToList();
        var keep = sorted.Take(width).ToList();
        // Keep every first move alive so it gets a score (RootKeep of its best follow-ups; tried 2-8 in
        // the simulator: no consistent gain across jobs, Ninja got worse, so 1 stays the default).
        var perRoot = Math.Max(1, RootKeep);
        foreach (var grp in sorted.GroupBy(n => n.Root))
        {
            var have = keep.Count(k => k.Root == grp.Key);
            foreach (var n in grp)
            {
                if (have >= perRoot) break;
                if (keep.Contains(n)) continue;
                keep.Add(n);
                have++;
            }
        }
        return keep;
    }

    /// <summary>
    /// The window opens later, but before this would be lost: it's worth more there, and nothing is lost by waiting. (In
    /// the owner's Dec 24 run 4 of 13 cards met a Divination.) Not when the fight ends first.
    /// </summary>
    private static bool KeptForWindow(Sim c, WindowHold w, JobBinding job, PlannerSettings set)
    {
        if (c.Has(w.Action) || !job.ByName.TryGetValue(w.Action, out var opens) || !job.ByName.TryGetValue(w.LostWith, out var loses)) return false;
        if (!c.Cd.TryGetValue(opens.CooldownGroup, out var o) || !c.Cd.TryGetValue(loses.CooldownGroup, out var l)) return false;
        var opensIn = o.Charges > 0 ? 0 : o.NextChargeIn;
        if (set.RaidBuffs.Contains(w.Action) && set.PartyHold is { } h && c.T + opensIn >= h.From && c.T + opensIn < h.Until) opensIn = h.Until - c.T;
        return opensIn + w.Room <= (l.Charges > 0 ? 0 : l.NextChargeIn) && c.T + opensIn + w.Room < allDeadAt;
    }

    /// <summary>[Estimate] seconds the enemies must live after two cooldowns go out together for the wait to pay (half the buff).</summary>
    private const double WithMinLife = 10;
    /// <summary>This goes out together with another cooldown that's nearly back (Radiant Finale with Battle Voice), in a party, unless everything dies first.</summary>
    public static bool WaitsFor(Sim c, PressWith w, JobBinding job, PlannerSettings set)
    {
        // Alone, your own damage decides. Held on the bar: it isn't coming, so don't wait for it.
        if (set.LateCosts.Count == 0 || set.Held.Contains(w.Action) || !job.ByName.TryGetValue(w.Action, out var other) || !c.Cd.TryGetValue(other.CooldownGroup, out var cd)) return false;
        var back = cd.Charges > 0 ? 0 : cd.NextChargeIn;
        return back <= w.Within && c.T + back + WithMinLife < allDeadAt;
    }

    /// <summary>Cooldowns at least this long (seconds) are worth holding for the boss to come back.</summary>
    private const double LongRecast = 45;
    /// <summary>[Estimate] a burst that gets this much of its window on the boss goes out now.</summary>
    private const double EnoughUptime = 0.75;

    /// <summary>
    /// What a press hands out that takes time to collect: damage buffs, and stacks (one GCD each). Lasts: how long
    /// you have. Full: seconds of boss needed to get all of it. Enough: the share of Full that's fine to press for.
    /// Empty: it all lands on the press, or the job file doesn't say.
    /// </summary>
    public static IEnumerable<(double Lasts, double Full, double Enough, bool Stacks)> BurstNeeds(BoundAction a, JobBinding job)
    {
        foreach (var gr in a.Def.Grants)
        {
            if (gr.Status == null || gr.MinLevel > job.Level || (gr.MaxLevel > 0 && job.Level > gr.MaxLevel) ||
                !job.Def.Statuses.TryGetValue(gr.Status, out var sd)) continue;
            // A buff that's spent a GCD at a time (Manafication) isn't all lost with the seconds, and what comes with it
            // (stacks, procs) waits out the downtime: half of it landing is enough to press.
            if (sd.DamageMult > 1 && !sd.Maintained && gr.Stacks > 1) yield return (gr.Duration, Math.Min(gr.Stacks * 2.5, gr.Duration), 0.5, false);
            else if (sd.DamageMult > 1 && !sd.Maintained) yield return (Math.Min(gr.Duration, 30), Math.Min(gr.Duration, 30), EnoughUptime, false);
            else if (gr.Stacks > 1) yield return (gr.Duration, Math.Min(gr.Stacks * 2.5, gr.Duration), 1, true);
        }
    }

    /// <summary>
    /// A cooldown whose payoff the boss would miss (leaving, or gone) waits for it to come back: stacks that would
    /// run out unused, or a long cooldown's damage buff. With one charge it waits only when the wait costs less than
    /// what pressing now would throw away: (wait / recast) of a use against the share the boss would miss.
    /// Never when everything is expected dead (deadAt) before the boss would leave: there's no coming back to wait for.
    /// </summary>
    public static bool HeldForReturn(Sim c, BoundAction a, JobBinding job, double deadAt = double.PositiveInfinity)
    {
        if (c.Downtime.Count == 0 || a.CooldownGroup < 0 || !c.Cd.TryGetValue(a.CooldownGroup, out var cd)) return false;
        if (deadAt <= c.Downtime.Where(d => d.Until > c.T).Select(d => d.From).DefaultIfEmpty(0).Min()) return false;
        var share = 1.0;
        var short_ = false;
        foreach (var (lasts, full, enough, stacks) in BurstNeeds(a, job))
        {
            if (!stacks && (cd.MaxCharges > 1 || cd.RecastPerCharge < LongRecast)) continue;
            var has = c.Uptime(c.T, c.T + lasts) / full;
            if (has >= enough - 0.001) continue;
            short_ = true;
            share = Math.Min(share, has);
        }
        if (!short_) return false;
        if (cd.MaxCharges > 1) return true; // charges bank: waiting loses nothing
        var back = c.Downtime.Where(d => d.Until > c.T).Select(d => d.Until - c.T).DefaultIfEmpty(0).Min();
        return back < (1 - share) * cd.RecastPerCharge;
    }

    /// <summary>
    /// Your raid buff waits for the party's burst (BurstHolds). A dance is started early, so that its finish, which is what
    /// buffs the party, lands on time. Enemies about to
    /// die don't end the wait: most holds are add phases, and the boss comes back after them.
    /// </summary>
    public static bool HeldForParty(Sim c, BoundAction a, PlannerSettings set)
    {
        if (set.PartyHold is not { } h || !set.RaidBuffs.Contains(a.Name)) return false;
        var lands = c.T + (a.Def.Sequence != null ? a.Def.WeaveFrom : 0);
        return lands >= h.From && lands < h.Until;
    }

    private static bool Usable(Sim c, BoundAction a, JobBinding job, PlannerSettings set)
    {
        if (set.Held.Contains(a.Name) || !c.Ready(a) || !c.Allowed(a, job)) return false;
        if (a.Def.AllyTarget && set.NoPartner.Contains(a.Name)) return false;
        if (a.Def.PlanNever || (a.Def.PlanUntil > 0 && job.Level > a.Def.PlanUntil)) return false;
        if (a.Def.With is { } with && WaitsFor(c, with, job, set)) return false;
        if (a.Def.HoldFor is { } w && KeptForWindow(c, w, job, set)) return false;
        if (HeldForReturn(c, a, job, allDeadAt) || HeldForParty(c, a, set)) return false;
        // True North against a target with no positionals does nothing (found by the simulator).
        if (a.Def.CostIfCanMove > 0 && c.Pos is { Omni: true }) return false;
        // True North: not while auto-move can reach both the rear and the flank safely within a GCD
        // (walking covers every positional; seen live: 17 uses in 8 min with auto-move on).
        if (a.Def.CostIfCanMove > 0 && c.Pos is { Omni: false } p && p.RearEta <= set.WalkWithin && p.FlankEta <= set.WalkWithin)
            return false;
        // Pure movement (Elusive Jump, Winged Glide) is never planned: only the bar's queue presses it.
        if (a.Def.Moves != null || (a.Def.MovesToTarget && a.Def.Potency <= 0 && a.Def.Grants.Count == 0)) return false;
        if (set.ReserveAction == a.Name && a.CooldownGroup >= 0 && c.Cd.TryGetValue(a.CooldownGroup, out var cd) && cd.Charges <= set.ReserveKeep)
            return false;
        return true;
    }

    private static IEnumerable<Node> Expand(Node n, GameState g, JobBinding job, PlannerSettings set)
    {
        var s = n.Sim;
        var nearNow = s.Path.Count == 0;


        if (n.NextIsGcd)
        {
            var t = Math.Max(s.GcdReadyAt, s.LockUntil);
            var any = false;
            var recovered = false;
            List<BoundAction>? relaxed = null;
            var at0 = s.Clone();
            at0.AdvanceTo(t);
            foreach (var a in job.Actions)
            {
                if (!a.IsGcd) continue;
                // The same DoT on another enemy fighting you (your target is left alone). Only in the first
                // GCDs of the plan: deeper in the look-ahead the planner counted on spreads it would never
                // make, and that skewed what it did now.
                if (set.SpreadDots && n.Gcds <= SpreadDepth && Spread(s, at0, a, g, job, set, nearNow, t) is { } spread)
                {
                    any = true;
                    yield return After(n, spread, gcd: true);
                }
                if (!Usable(at0, a, job, set)) continue;
                // Optimization rules may conflict after downtime/expired steps. Collect a fallback
                // only after every hard range, cast, safety and action requirement below has passed.
                var optimization = TooFew(a, g, set, at0.T) ? "too few targets" : RuledOut(s, at0, a, g, job, set, nearNow);
                if (!nearNow && optimization != null) continue;
                if (nearNow && (!g.HasTarget || !Reaches(a, g, set))) { excluded?.Add($"{a.Name}: {(g.HasTarget ? "can't reach" : "no target")}"); continue; }
                // A hard cast can't start while you're moving.
                if (nearNow && g.PlayerMoving && at0.CastFor(a) > 0) { excluded?.Add($"{a.Name}: moving"); continue; }
                // A hard-cast ranged filler (Reaper's Harpe without Enhanced Harpe) is for a target you can't
                // reach, not one a few steps away: walking in is as quick as the cast and the cast would
                // stop you (seen live: Harpe at 6.8 y, the Pilot stopping its own walk-in to cast it).
                if (nearNow && a.Def.Ranged && a.Def.LastResort && at0.CastFor(a) > 0 && g.TargetRing < 8)
                { excluded?.Add($"{a.Name}: {g.TargetRing:0.0} y out, closing in instead"); continue; }
                // A melee job a few steps outside melee range gets walked in (auto-move, or BossMod's AI under
                // AutoDuty), and the walk breaks a cast. Seen live: Communio started at 5 y twice and broken
                // both times by the AI closing to melee. Inside melee range, or clearly ranged (8 y+), it's fine.
                if (nearNow && at0.CastFor(a) > 0 && g.TargetRing is > 3.5 and < 8 && job.Def.CastsWhileMoving &&
                    job.Actions.Any(x => x.IsGcd && !x.Def.Ranged && !x.Def.RangedOk && x.Potency > 0 && x.Def.CastTime <= 0))
                { excluded?.Add($"{a.Name}: {g.TargetRing:0.0} y out, would be walked in mid-cast"); continue; }
                // A cast that can't finish before you have to move (BossMod: its leeway if it has one,
                // else the next AoE when where you stand will be hit, less the run to safety; 0.5 s slide-cast).
                if (nearNow && at0.CastFor(a) is > 0 and var cast && CastRoom(g) is { } room && cast - 0.5 > room)
                { excluded?.Add($"{a.Name}: can't finish before moving ({room:0.0}s)"); continue; }
                // A weaker area GCD that hits only your target while a stronger single-target GCD reaches
                // it is never right (seen live: Death Blossom 10x in 5 min on one dummy, chosen by the
                // Pilot itself). Only plain fillers: procs and buffed area hits (Primal Rend, Confiteor) stay; the simulator caught both.
                if (nearNow && a.IsAoe && a.Def.Requires.Count == 0 && a.Def.Boosts.Count == 0 && Hits(a, g, set, at0.T) <= 1 &&
                    job.Actions.Any(x => x.IsGcd && !x.IsAoe && x.Def.Potency > a.Def.Potency && x.Def.Sequence == null &&
                                         Usable(at0, x, job, set) && Reaches(x, g, set)))
                {
                    optimization ??= "1-target filler";
                    guardNote = $"held {a.Name}: hits 1 (target ttk {(g.TargetTtk >= 999 ? "none" : g.TargetTtk.ToString("0.0"))}s)";
                }
                if (nearNow && a.Def.AoeOf != null && Hits(a, g, set, at0.T) <= 1 &&
                    a.Def.AoeOf.Split('|').Any(n => job.ByName.TryGetValue(n, out var x) && x != a && Usable(at0, x, job, set) && Reaches(x, g, set)))
                {
                    optimization ??= $"1 target ({a.Def.AoeOf} instead)";
                }
                if (a.Def.CastOnlyAtRange && at0.CastFor(a) > 0 &&
                    (!nearNow || job.Actions.Any(x => x.IsGcd && !x.Def.Ranged && !x.Def.RangedOk && Reaches(x, g, set)))) continue;
                if (optimization != null)
                {
                    if (nearNow)
                    {
                        excluded?.Add($"{a.Name}: {optimization}");
                        if (a.Potency > 0 && g.HasTarget) (relaxed ??= new()).Add(a);
                    }
                    continue;
                }
                var c = at0.Clone();
                c.Apply(a, job, Hits(a, g, set, c.T), set.CritDhFactor, set.CritFactor, Lives(a, g, c.T));
                c.GcdReadyAt = t + a.GcdTimeAt(g.GcdLength) * c.LastRecastMult;
                c.LastGcdAt = t;
                // Casting: no weaving until the cast (plus slide-cast margin) is done. Sequences
                // (mudras): not until the last button.
                c.LockUntil = t + Math.Max(Math.Max(Sim.GcdLock, a.Def.WeaveFrom), c.LastCast > 0 ? c.LastCast + 0.1 : 0);
                any = true;
                yield return After(n, c, gcd: true);
            }
            // If mutually conflicting optimization filters rejected every otherwise legal root damage GCD,
            // give the beam those legal moves, not an infinite hold. Usable, Reaches (NoPull, danger),
            // movement/cast room, resource and game action requirements were never relaxed.
            if (!any && nearNow && g.HasTarget && relaxed is { Count: > 0 })
            {
                recovered = true;
                guardNote = "rotation recovery: only optimization rules relaxed";
                foreach (var a in relaxed)
                {
                    var c = at0.Clone();
                    c.Apply(a, job, Hits(a, g, set, c.T), set.CritDhFactor, set.CritFactor, Lives(a, g, c.T));
                    c.GcdReadyAt = t + a.GcdTimeAt(g.GcdLength) * c.LastRecastMult;
                    c.LastGcdAt = t;
                    c.LockUntil = t + Math.Max(Math.Max(Sim.GcdLock, a.Def.WeaveFrom), c.LastCast > 0 ? c.LastCast + 0.1 : 0);
                    yield return After(n, c, gcd: true);
                }
            }
            // Holding the GCD: only worth considering when nothing reaches the target right now.
            if (!recovered && (!any || (nearNow && !job.Actions.Any(a => a.IsGcd && Reaches(a, g, set) && !a.Def.Ranged && !a.Def.RangedOk))))
            {
                var c = s.Clone();
                c.AdvanceTo(t + g.GcdLength);
                c.GcdReadyAt = c.T;
                c.Path.Add(Hold);
                yield return new Node { Sim = c, NextIsGcd = true, Gcds = n.Gcds + 1, Root = n.Root };
            }
            yield break;
        }

        // Weave slot: skip, or one oGCD that fits before the GCD comes back.
        var skip = s.Clone();
        yield return new Node { Sim = skip, NextIsGcd = true, Gcds = n.Gcds, Root = n.Root.Length > 0 ? n.Root : Skip };
        if (n.WeavesLeft <= 0) yield break;
        var at = Math.Max(s.LockUntil, s.T);
        if (at + Sim.OgcdLock > s.GcdReadyAt + 0.05) yield break;
        var w0 = s.Clone();
        w0.AdvanceTo(at);
        foreach (var a in job.Actions)
        {
            if (a.IsGcd) continue;
            var lockFor = a.Def.AnimationLock > 0 ? a.Def.AnimationLock : Sim.OgcdLock;
            // A long animation (Stardiver) only as the first weave after a GCD, never after another
            // oGCD (seen live: Geirskogul + Stardiver pushed the next GCD back ~0.8 s, 11 times in 9 min).
            if (a.Def.AnimationLock > Sim.OgcdLock && at > w0.LastGcdAt + Sim.GcdLock + 0.45) continue;
            if (!Usable(w0, a, job, set) || TooFew(a, g, set, w0.T)) continue;
            // An ability with a cast (Beastmaster's Battlehorns: 1 s) can't start while you're moving.
            if (nearNow && g.PlayerMoving && a.Def.CastTime > 0) continue;
            if (a.Def.Potency > 0 && nearNow && (!g.HasTarget || !Reaches(a, g, set))) continue;
            if (a.Def.Potency > 0 && !g.HasTarget) continue;
            var c = w0.Clone();
            c.Apply(a, job, Hits(a, g, set, c.T), set.CritDhFactor, set.CritFactor, Lives(a, g, c.T));
            c.LockUntil = at + lockFor;
            // Clipping: a long lock past the GCD delays the GCD.
            if (c.LockUntil > c.GcdReadyAt)
            {
                // The horizon counts GCDs, so a late GCD would look free: charge the lost time.
                c.Damage -= 2 * (c.LockUntil - c.GcdReadyAt) * job.Def.PotencyPerSecond; // x2: a late GCD drifts everything after it
                c.GcdReadyAt = c.LockUntil;
            }
            var left = lockFor > Sim.OgcdLock ? 0 : n.WeavesLeft - 1;
            yield return new Node { Sim = c, NextIsGcd = left <= 0, WeavesLeft = left, Gcds = n.Gcds, Root = n.Root };
        }
    }

    /// <summary>
    /// An area action the job file wants on a pack only (MinHits), with fewer enemies in it. Found by the
    /// simulator: Hissatsu: Kyuten and Tenka Goken on one target, picked on a near-tie in the look-ahead.
    /// </summary>
    private static bool TooFew(BoundAction a, GameState g, PlannerSettings set, double t) =>
        a.Def.MinHits > 1 && Hits(a, g, set, t) < a.Def.MinHits;

    /// <summary>
    /// Rotation rules a GCD must pass wherever it goes (your target, or another enemy for a DoT spread):
    /// combos, overcaps, ranged fillers, last-resort fillers, procs, burst setup, a committed finisher and
    /// the job's AoE breakpoint. Null: allowed; else why not.
    /// </summary>
    private static string? RuledOut(Sim s, Sim at0, BoundAction a, GameState g, JobBinding job, PlannerSettings set, bool nearNow)
    {
        // Never break a running combo while a next step is available (xivanalysis counts it as a
        // misuse; EchoSim never does it). Seen: Gust Slash twice in a row, picked only because the
        // shifted plan pulled Kunai's Bane into the look-ahead.
        if (job.Def.StrictCombos && BreaksCombo(at0, a, job, set, g, nearNow)) return "would break the combo";
        // Never overcap a stack (Armor Crush at 4+ Kazematoi) when the other step of the combo is there.
        if (set.StaticRules && Overcaps(at0, a, job, set)) return "would overcap";
        // A ranged filler GCD (Shield Lob, Throwing Dagger, Piercing Talon, Tomahawk) is only for when
        // nothing in melee can reach. Never a choice the score gets to weigh: seen live, 21 Shield Lobs
        // in melee range, picked only because a 12-GCD look-ahead found stalling "paid" later.
        if (IsRangedFiller(a) && job.Actions.Any(x => x.IsGcd && !x.Def.Ranged && !x.IsAoe && x.Potency > 0 &&
                Usable(at0, x, job, set) && (!nearNow || Reaches(x, g, set))))
            return "ranged filler in melee range";
        // The last stacks of a GCD that also reaches from range are for when you're pushed out: seen live
        // (Viper, San d'Oria), both coils spent in melee range seconds before a mechanic, then five
        // Writhing Snaps in a row. At the end of a fight, or on a pack, they all go out.
        if (a.Def.KeepForRange > 0 && g.TargetTtk > KeepForRangeUntil && Hits(a, g, set, at0.T) <= 1 && a.Def.StackCost.Any(c => at0.StacksOf(c.Status) <= a.Def.KeepForRange) &&
            job.Actions.Any(x => x.IsGcd && !x.Def.Ranged && !x.Def.RangedOk && x.Potency > 0 && Usable(at0, x, job, set) && Reaches(x, g, set)))
            return "kept for out of range";
        // Never throw away a proc (Raiju Ready dropped by a melee GCD) while what uses it is there.
        if (a.Def.LastResort && job.Actions.Any(x => x != a && x.IsGcd && !x.Def.PlanNever && !x.Def.LastResort && x.Def.Sequence == null &&
                Usable(at0, x, job, set) && (!nearNow || Reaches(x, g, set)) && !(nearNow && g.PlayerMoving && at0.CastFor(x) > 0)))
            return "filler while another GCD is up";
        if ((set.StaticRules || job.Def.KeepProcs) && WastesProc(at0, a, job, set)) return "would drop a proc";
        // A burst cooldown coming up that needs a setup buff (Kunai's Bane needs Suiton's Shadow
        // Walker): set it up now rather than one more GCD later, every GCD (held 5-14 s otherwise).
        if (set.StaticRules && DelaysSetup(at0, a, job, set, g)) return "burst setup first";
        // Until the committed finisher is placed, the whole plan keeps to it (auto-move walks by the
        // plan: committing only the first move let it walk to the other side, 8 Armor Crush misses).
        if (set.CommittedFinisher is { } cf && a.Def.Positional != null && a.Name != cf &&
            !s.Path.Any(p => job.ByName.TryGetValue(p, out var x) && x.Def.Positional != null) &&
            job.ByName.TryGetValue(cf, out var cfa) && Usable(at0, cfa, job, set))
            return $"committed to {cf}";
        // At the job's AoE breakpoint the area version goes out (Reaper at 3+: Grim Reaping, Guillotine,
        // Soul Scythe, Whorl of Death). Seen live: Void/Cross Reaping into 5-6 enemies because the
        // look-ahead valued keeping the Enhanced Reaping chain going over the extra hits. Spreading a DoT
        // follows it too (Higanbana onto a 5th mob while Tenka Goken is the play).
        if (nearNow && !a.IsAoe && job.Actions.FirstOrDefault(x => x.IsAoe && x.Def.PreferAt > 0 && x.Def.AoeOf != null &&
                x.Def.AoeOf.Split('|').Contains(a.Name) && Hits(x, g, set, at0.T) >= x.Def.PreferAt &&
                Usable(at0, x, job, set) && Reaches(x, g, set)) is { } wide)
            return $"{wide.Name} hits {Hits(wide, g, set, at0.T)}";
        return null;
    }

    /// <summary>Separates the action from the enemy in a DoT spread's label ("Dia → Goblin").</summary>
    public const string SpreadArrow = " → ";

    /// <summary>
    /// A single-target DoT on another enemy that's fighting you, reachable now: the one it would add
    /// the most to (ticks that land before it dies, less what a refresh overwrites). The job file's
    /// refresh rules are judged on that enemy's DoTs. Null: none worth it.
    /// </summary>
    private static Sim? Spread(Sim s, Sim at0, BoundAction a, GameState g, JobBinding job, PlannerSettings set, bool nearNow, double t)
    {
        if (g.Enemies.Count < 2 || !Sim.CanSpread(a, job)) return null;
        if (a.Def.SpreadUpTo > 0 && g.Enemies.Count > a.Def.SpreadUpTo) return null;
        // The AoE breakpoint holds at every depth for a spread (it's a root-only rule for your target).
        if (RuledOut(s, at0, a, g, job, set, nearNow: true) != null) return null;
        // Only where it adds more than the same press on your target would (Sonic Break: the same 15 s
        // either way, so it stays on your target).
        var onTarget = g.HasTarget && Usable(at0, a, job, set) && (!nearNow || Reaches(a, g, set)) ? at0.DotGain(a, job, g.TargetTtk) : 0;
        if (nearNow && g.PlayerMoving && at0.CastFor(a) > 0) return null;
        if (nearNow && at0.CastFor(a) is > 0 and var cast && CastRoom(g) is { } room && cast - 0.5 > room) return null;
        EnemyInfo? best = null;
        var bestGain = 0.0;
        foreach (var e in g.Enemies)
        {
            if (e.IsTarget || !e.OnUs || !e.DotReach.Contains(a.Id) || e.Ttk <= at0.T + 0.5) continue;
            at0.SwapDots(a, job, e.Id);
            var gain = Usable(at0, a, job, set) ? at0.DotGain(a, job, e.Ttk) : 0;
            at0.SwapDots(a, job, e.Id);
            if (gain > bestGain + 1e-6) { best = e; bestGain = gain; }
        }
        if (best == null || bestGain <= onTarget + 1e-6) return null;
        var c = at0.Clone();
        var first = c.Path.Count == 0;
        c.SwapDots(a, job, best.Id);
        c.Apply(a, job, 1, set.CritDhFactor, set.CritFactor, new[] { best.Ttk });
        c.SwapDots(a, job, best.Id);
        c.Path[^1] = a.Name + SpreadArrow + best.Name;
        if (first) c.FirstOnto = best.Id;
        c.GcdReadyAt = t + a.GcdTimeAt(g.GcdLength) * c.LastRecastMult;
        c.LastGcdAt = t;
        c.LockUntil = t + Math.Max(Math.Max(Sim.GcdLock, a.Def.WeaveFrom), c.LastCast > 0 ? c.LastCast + 0.1 : 0);
        return c;
    }

    /// <summary>When each enemy the action hits is expected to die (seconds from now), for its damage over time.</summary>
    private static double[] Lives(BoundAction a, GameState g, double t) =>
        !a.IsAoe ? new[] { g.TargetTtk }
        : g.HitTtks.TryGetValue(a.Id, out var h) ? h.Where(x => x > t).ToArray() : Array.Empty<double>();

    private static Node After(Node parent, Sim c, bool gcd) => new()
    {
        Sim = c,
        NextIsGcd = false,
        WeavesLeft = WeavesBetween(c.LockUntil, c.GcdReadyAt),
        Gcds = parent.Gcds + (gcd ? 1 : 0),
        Root = parent.Root,
    };

    /// <summary>
    /// Can it hit something right now. Single-target: the game's range/line-of-sight check on your
    /// target. AoE: something that counts is inside its area, it doesn't pull a new enemy (setting),
    /// and with AoE off it hits nothing but your target.
    /// </summary>
    public static bool Reaches(BoundAction a, GameState g, PlannerSettings? set = null)
    {
        if (g.UnsafeDash.Contains(a.Id)) return false; // would land in a known danger zone
        if (!a.IsAoe) return g.InRange.Contains(a.Id);
        if (set != null && set.NoPull && g.WouldPull.Contains(a.Id)) return false;
        if (set?.Aoe == AoeMode.SingleTarget && g.HitsOthers.Contains(a.Id)) return false;
        if (a.Shape is Shape.CircleTarget or Shape.Cone or Shape.Line && !g.InRange.Contains(a.Id)) return false;
        return g.HitTtks.TryGetValue(a.Id, out var h) && h.Length > 0;
    }

    /// <summary>
    /// How many enemies an action hits at time t (seconds from now): the ones inside its area that
    /// are expected to still be alive then. AoE force: at least 3.
    /// </summary>
    private static int Hits(BoundAction a, GameState g, PlannerSettings set, double t)
    {
        // What goes out now always lands on a live target: a time-to-kill estimate of ~0 (seen on a
        // striking dummy) must not make every single-target GCD worthless (Throwing Dagger instead).
        if (!a.IsAoe) return t < 0.5 || g.TargetTtk > t || g.TargetTtk >= 999 ? 1 : 0;
        var n = g.HitTtks.TryGetValue(a.Id, out var h) ? h.Count(x => x > t) : 0;
        return set.Aoe == AoeMode.Force ? Math.Max(3, n) : n;
    }

    /// <summary>Damage so far plus what's left in hand, minus cooldown time wasted.</summary>
    /// <summary>A ranged GCD with nothing behind it: no requirement, no buff, no stacks, not a ninjutsu.</summary>
    public static bool IsRangedFiller(BoundAction a) =>
        a.IsGcd && a.Def.Ranged && !a.IsAoe && a.Def.Requires.Count == 0 && a.Def.Boosts.Count == 0 &&
        a.Def.Sequence == null && a.Def.CastTime <= 0 && !a.Def.Grants.Any(gr => gr.Status != null);

    private static bool BreaksCombo(Sim s, BoundAction a, JobBinding job, PlannerSettings set, GameState g, bool nearNow)
    {
        // Only a step the planner could really press counts as "available" (else: nothing left, GCD held).
        bool Pressable(BoundAction x) => x.IsGcd && !x.Def.PlanNever && Usable(s, x, job, set) && (!nearNow || (g.HasTarget && Reaches(x, g, set))) &&
                                         (!x.IsAoe || Hits(x, g, set, s.T) > 1); // an area step on one target isn't a real option
        // A combo step pressed outside its combo ("uncomboed" in xivanalysis) while a combo can be
        // started instead (seen: Royal Authority twice in a row on a near-tie).
        if (a.Def.ComboFrom != null && !a.Def.KeepsCombo && !(s.Combo != null && s.ComboUntil > s.T && a.Def.Follows(s.Combo)) &&
            job.Actions.Any(x => x.Def.ComboFrom == null && !x.IsAoe == !a.IsAoe &&
                                 job.Actions.Any(y => y.Def.Follows(x.Name)) && Pressable(x)))
            return true;
        if (s.Combo == null || s.ComboUntil <= s.T) return false;
        if (a.Def.KeepsCombo || a.Def.Sequence != null || a.Def.Follows(s.Combo)) return false;
        return job.Actions.Any(x => x.Def.Follows(s.Combo) && Pressable(x));
    }

    private static bool DelaysSetup(Sim s, BoundAction a, JobBinding job, PlannerSettings set, GameState g)
    {
        foreach (var burstName in job.Def.Burst)
        {
            if (!job.ByName.TryGetValue(burstName, out var b) || b.IsGcd || set.Held.Contains(burstName) || HeldForParty(s, b, set)) continue;
            if (!s.Cd.TryGetValue(b.CooldownGroup, out var cd) || (cd.Charges == 0 && cd.NextChargeIn > g.GcdLength + 0.5)) continue;
            foreach (var need in b.Def.Requires)
            {
                if (need.Status == null || s.Statuses.TryGetValue(need.Status, out var st) && st.Until > s.T) continue;
                if (a.Def.Grants.Any(gr => gr.Status == need.Status)) return false;
                if (job.Actions.Any(x => x.IsGcd && x.Def.Grants.Any(gr => gr.Status == need.Status) && Usable(s, x, job, set))) return true;
            }
        }
        return false;
    }

    /// <summary>Seconds of casting that fit before a mechanic makes you move (null: no limit known).</summary>
    public static double? CastRoom(GameState g)
    {
        if (g.CastLeeway is { } l) return l;
        if (g.SafeHere == false && g.DangerIn is { } d) return Math.Max(0, d - g.RunFor);
        return null;
    }

    private static bool WastesProc(Sim s, BoundAction a, JobBinding job, PlannerSettings set)
    {
        foreach (var lost in a.Def.Consumes)
        {
            if (!s.Statuses.TryGetValue(lost, out var st) || st.Until <= s.T || st.Stacks <= 0) continue;
            if (a.Def.Requires.Any(r => r.Status == lost)) continue; // it's this action's own proc
            if (job.Actions.Any(x => x != a && x.IsGcd && x.Def.Requires.Any(r => r.Status == lost) && Usable(s, x, job, set))) return true;
        }
        return false;
    }

    private static bool Overcaps(Sim s, BoundAction a, JobBinding job, PlannerSettings set)
    {
        if (s.Combo == null || s.ComboUntil <= s.T || !a.Def.Follows(s.Combo)) return false;
        var over = a.Def.Grants.Any(gr => gr.Status != null && gr.Stacks > 0 &&
            job.Def.Statuses.TryGetValue(gr.Status, out var sd) && sd.MaxStacks > 0 &&
            s.Statuses.TryGetValue(gr.Status, out var have) && have.Until > s.T && have.Stacks + gr.Stacks > sd.MaxStacks);
        return over && job.Actions.Any(x => x != a && x.IsGcd && x.Def.Follows(s.Combo) && Usable(s, x, job, set));
    }

    /// <summary>Experiment (simulator: SIM_MPEND=1): value MP in hand even after every enemy is expected dead for every job (the pre-0.32.1 scoring).</summary>
    public static bool KeepMpValue;

    /// <summary>DoT spreads are considered for the first move and this many GCDs after it. Simulator knob: SIM_SPREADDEPTH.</summary>
    public static int SpreadDepth = 1;

    /// <summary>Follow-ups kept per first move when the beam is pruned (see Prune). Simulator knob: SIM_ROOTKEEP.</summary>
    public static int RootKeep = 1;

    /// <summary>Experiment switch (simulator only): score plans on damage dealt and nothing else.</summary>
    public static bool PureDamage;
    /// <summary>Experiment: look ahead this many seconds (not GCDs), comparing plans over the same time.</summary>
    public static double HorizonSeconds;
    /// <summary>Experiment: potency per second credited for time a plan hasn't reached yet (equalises plans).</summary>
    public static double FillRate;
    [ThreadStatic] private static double horizonEnd, horizonSec, fillRate, allDeadAt;
    [ThreadStatic] private static Dictionary<string, double>? effectiveTerminal;
    /// <summary>Recasts that may sit ready on this pack at no cost: every action on them is a GCD that an area filler beats.</summary>
    [ThreadStatic] private static HashSet<int>? idleFree;
    /// <summary>Your raid buffs' cooldown groups and what a second of each sitting ready costs the party.</summary>
    [ThreadStatic] private static Dictionary<int, double>? lateCosts;
    /// <summary>[Estimate] seconds the enemies must have left for a late raid buff to count.</summary>
    private const double LateMinLife = 20;

    /// <summary>
    /// A proc or stack is only worth something at the plan's end if the GCDs that use it beat what you'd
    /// press instead. On a pack, an AoE combo can outdo every one of them (Paladin at 70: Goring Blade
    /// Ready and Requiescat only feed single-target GCDs, and Prominence on 6 enemies beats both); still
    /// counting them made the planner hold Fight or Flight and Requiescat (and the oGCDs behind them) for
    /// 105 s of a 120 s pack, so the grants would sit "in hand" when its look-ahead ended. Those statuses
    /// count 0 here. With one enemy nothing changes (the job files' values are tuned on single target);
    /// statuses an oGCD uses keep their value (it costs no GCD), and so do those a no-damage GCD uses.
    /// </summary>
    private static Dictionary<string, double>? EffectiveTerminalValues(Sim start, GameState g, JobBinding job, PlannerSettings set)
    {
        double Value(BoundAction a, double potency)
        {
            var n = Hits(a, g, set, 0);
            if (n <= 0) return 0;
            return potency * (n == 1 ? 1 : 1 + (n - 1) * (1 - a.Falloff));
        }
        // The best GCD you could press without any status (combo finishers at their combo potency).
        var alt = 0.0;
        var altHits = 0;
        foreach (var a in job.Actions)
        {
            // Fillers only: no requirement, no cooldown or charges of their own, not a ninjutsu-style sequence.
            if (!a.IsGcd || a.IsItem || a.Def.Requires.Count > 0 || a.Def.PlanNever || a.CooldownGroup >= 0 ||
                a.Def.UsesCharge != null || a.Def.Sequence != null || a.Def.RequiresCombo || !Reaches(a, g, set)) continue;
            var v = Value(a, Math.Max(a.Potency, a.ComboPotency));
            if (v > alt) { alt = v; altHits = Hits(a, g, set, 0); }
        }
        if (altHits < 2) return null;
        // The same for a GCD with its own recast (Gunbreaker's Gnashing Fang on 5 enemies at 60, where Demon
        // Slaughter does twice as much): leaving it ready costs nothing, so it isn't pressed just to keep it rolling.
        foreach (var grp in job.Actions.Where(a => a.CooldownGroup >= 0).GroupBy(a => a.CooldownGroup))
            if (grp.All(a => a.IsGcd && a.Potency > 0 && a.Def.Grants.All(gr => gr.Gauge <= 0) &&
                             Value(a, Math.Max(a.Potency, a.ComboPotency) + (a.Def.Dot is { } d ? d.Potency * d.Duration / 3 : 0)) < alt))
                (idleFree ??= new()).Add(grp.Key);
        Dictionary<string, double>? res = null;
        foreach (var (name, sd) in job.Def.Statuses)
        {
            if (sd.TerminalValueFor(job.Level) <= 0) continue;
            var users = job.Actions.Where(a =>
                a.Def.Requires.Any(r => r.Status == name) || a.Def.Boosts.Any(b => b.Status == name)).ToList();
            // Kept when an oGCD uses it (costs no GCD) or a user's worth isn't its damage (White Mage's Lily feeds Afflatus Misery).
            if (users.Count == 0 || users.Any(a => !a.IsGcd || a.Potency <= 0)) continue;
            var best = users.Max(a => Value(a, Math.Max(a.Potency, a.Def.Boosts.Where(b => b.Status == name)
                .Select(b => b.Bonus > 0 ? a.Potency + b.Bonus : b.Potency).DefaultIfEmpty(0).Max())));
            // One that hits a single enemy only gains what it does over the area filler it takes the place of (Paladin at 60
            // on 3 enemies: counted in full, Goring Blade Ready kept Fight or Flight waiting for the first 60 s).
            var gain = Math.Max(0, best - alt);
            if (gain > 0 && (users.Any(a => Hits(a, g, set, 0) > 1) || gain >= sd.TerminalValueFor(job.Level))) continue;
            (res ??= new())[name] = gain;
        }
        return res;
    }

    public static double Score(Sim s, JobBinding job)
    {
        var def = job.Def;
        var v = s.Damage;
        // Equal-time plans: time left before the horizon is worth the job's average rate, and a last
        // GCD that runs past it pays for the overrun (so a long cast at the end isn't free).
        if (horizonSec > 0) v += fillRate * (horizonEnd - Math.Max(s.T, s.GcdReadyAt));
        if (PureDamage) return v;
        v += s.Gauge * (def.Gauge?.ValuePerUnit ?? 0);
        // MP in hand, plus what MP-over-time buffs will still restore (only up to the cap).
        // A job whose MP refills between pulls: MP in hand only counts while there's still something to
        // spend it on (found with the DoT-spread packs: Black Mage left Astral Fire with 6,800 MP 22 s
        // before the last enemy died, because the refill scored as much as two Fire IVs). Healers keep
        // valuing it (it carries into the next pull; zeroing it cost Scholar 1-2% in the simulator).
        if (def.MpValue > 0 && (s.T < allDeadAt || !def.MpRefillsBetweenPulls || KeepMpValue))
        {
            var mp = s.Mp;
            foreach (var (name, st) in s.Statuses)
                if (st.Until > s.T && def.Statuses.TryGetValue(name, out var msd) && msd.MpPerTick > 0)
                    mp += msd.MpPerTick / 3.0 * (st.Until - s.T);
            v += Math.Min(mp, s.MaxMp) * def.MpValueFor(job.Level);
        }

        foreach (var (name, st) in s.Statuses)
        {
            var left = st.Until - s.T;
            if (!def.Statuses.TryGetValue(name, out var sd)) continue;
            if (sd.LostPerStack > 0) v -= sd.LostPerStack * st.Stacks;
            if (left <= 0) continue;
            if (sd.DamageMult > 1 && !sd.Maintained) v += (sd.DamageMult - 1) * def.PotencyPerSecond * s.Present(Math.Min(left, 30));
            // A proc or stack only counts as "still in hand" if there's time left to use it: one
            // about to run out is worth nothing (testing: an Inner Release stack ran out unused).
            var tv = effectiveTerminal != null && effectiveTerminal.TryGetValue(name, out var etv) ? etv : sd.TerminalValueFor(job.Level);
            if (tv > 0 && s.Present(left) > ExpirySafety) v += tv * Math.Max(1, st.Stacks);
        }

        // Partway through a combo: the next step's combo bonus is still to come.
        if (s.Combo != null && s.ComboUntil > s.T + 3)
        {
            var bonus = job.Actions.Where(a => a.Def.Follows(s.Combo)).Select(a => a.ComboPotency - a.Potency).DefaultIfEmpty(0).Max();
            v += Math.Max(0, bonus) * 0.8;
        }

        // Cooldowns left sitting at full charges: that time is lost for good.
        foreach (var (group, idle) in s.Idle)
        {
            if (idle <= 0 || idleFree?.Contains(group) == true || !s.Cd.TryGetValue(group, out var cd)) continue;
            // Only real cooldowns: a 1-second recast gated by gauge (Bhavacakra) "sits ready" most of
            // the fight and charged ~400 potency a second (found by the simulator: it made every
            // longer sequence, like Raiton into Fleeting Raiju, look ~1,900 potency worse).
            if (cd.RecastPerCharge < 5) continue;
            var worth = job.Actions.Where(a => a.CooldownGroup == group).Select(a => ActionWorth(a, job)).DefaultIfEmpty(0).Max();
            v -= idle * worth / Math.Max(1, cd.RecastPerCharge);
            if (lateCosts != null && lateCosts.TryGetValue(group, out var late)) v -= idle * late;
        }
        return v;
    }

    private static double ActionWorth(BoundAction a, JobBinding job)
    {
        var w = a.Potency;
        foreach (var gr in a.Def.Grants)
        {
            w += gr.Gauge * (job.Def.Gauge?.ValuePerUnit ?? 0);
            if (gr.Status != null && job.Def.Statuses.TryGetValue(gr.Status, out var sd))
            {
                w += sd.TerminalValueFor(job.Level) * Math.Max(1, gr.Stacks);
                // And what using up all its stacks hands out (Starry Muse's Hyperphantasia: Rainbow Bright).
                // Any level, like the grants above.
                if (sd.WhenUsedUp is { Status: { } up } && job.Def.Statuses.TryGetValue(up, out var usd)) w += usd.TerminalValueFor(job.Level);
                // A damage window it opens is part of what it's worth (Kunai's Bane: +10% for 15 s;
                // without this, a cooldown waiting on a setup looked cheap to leave idle).
                if (sd.DamageMult > 1 && !sd.Maintained) w += (sd.DamageMult - 1) * job.Def.PotencyPerSecond * gr.Duration;
            }
        }
        return w;
    }
}
