using System;
using System.Collections.Generic;
using System.Linq;
using CombatPilot.Jobs;

namespace CombatPilot.Engine;

/// <summary>
/// One possible future: time, resources, statuses and cooldowns after a sequence of actions.
/// Times are seconds from "now". Cheap to copy; the planner clones it for every branch.
/// </summary>
public sealed class Sim
{
    public const double OgcdLock = 0.65;   // [Estimate] animation lock + latency of an oGCD
    public const double GcdLock = 0.65;    // after a weaponskill, before the first weave
    public const double TimePreference = 0.003;

    public double T;
    public double GcdReadyAt;
    public double LockUntil;
    public int Gauge;
    public double Mp;
    public int MaxMp = 10000;
    /// <summary>MP that spending may not go below (raise reserve).</summary>
    public int MpFloor;
    public int MpRegenPerTick = 200;
    public string? Combo;
    public double ComboUntil;
    public Dictionary<string, (double Until, int Stacks)> Statuses = new();
    public List<(double Mult, double From, double Until)> PartyBuffs = new();
    public Dictionary<int, CdState> Cd = new();
    /// <summary>Positionals (null: none to worry about).</summary>
    public PositionInfo? Pos;
    /// <summary>Boss downtime (no damage lands): from, until.</summary>
    public List<(double From, double Until)> Downtime = new();

    /// <summary>Seconds between two times with the boss there to be hit.</summary>
    public double Uptime(double from, double to)
    {
        var up = to - from;
        foreach (var (f, u) in Downtime) up -= Math.Max(0, Math.Min(to, u) - Math.Max(from, f));
        return Math.Max(0, up);
    }

    /// <summary>How many of the next `seconds` the boss is there for.</summary>
    public double Present(double seconds) => Downtime.Count == 0 ? seconds : Uptime(T, T + seconds);
    /// <summary>Per recast group: time spent sitting at full charges (wasted cooldown).</summary>
    public Dictionary<int, double> Idle = new();
    public double Damage;
    public List<string> Path = new();
    /// <summary>The first move goes on this enemy instead of your target (a DoT spread); 0 = your target.</summary>
    public ulong FirstOnto;
    /// <summary>When the last GCD went out (a long-lock oGCD may only be the first weave after it).</summary>
    public double LastGcdAt = -10;
    /// <summary>Cast time of the last action applied (0 = instant).</summary>
    public double LastCast;
    /// <summary>The last action's <see cref="RecastMult"/>, judged before it used anything up.</summary>
    public double LastRecastMult = 1;
    /// <summary>Your GCD / 2.5: cast times shrink with spell speed like the GCD (Ruin III 1.5 -> 1.40 at 2.34).</summary>
    public double SpeedScale = 1;
    /// <summary>Rolls chance grants (the simulator's world). Null in the look-ahead: expected values instead.</summary>
    public Random? Rng;

    /// <summary>The job's status table (for MP-over-time); set once by the planner.</summary>
    public Dictionary<string, StatusDef>? statusDefs;

    /// <summary>MP this action costs if pressed now.</summary>
    public int MpCostOf(BoundAction a)
    {
        if (a.MpCost <= 0) return 0;
        var cost = (double)a.MpCost;
        foreach (var m in a.Def.MpCostWith) if (Has(m.Status)) cost *= m.Mult;
        return (int)cost;
    }

    public Sim Clone() => new()
    {
        statusDefs = statusDefs,
        SpeedScale = SpeedScale, T = T, GcdReadyAt = GcdReadyAt, LastGcdAt = LastGcdAt, LockUntil = LockUntil, Gauge = Gauge, Mp = Mp, MaxMp = MaxMp, MpFloor = MpFloor, MpRegenPerTick = MpRegenPerTick, Combo = Combo, ComboUntil = ComboUntil,
        Statuses = new(Statuses), PartyBuffs = PartyBuffs, Downtime = Downtime, Pos = Pos, Cd = new(Cd), Idle = new(Idle), Damage = Damage, Path = new(Path), FirstOnto = FirstOnto,
    };

    public static Sim From(GameState g)
    {
        var s = new Sim
        {
            GcdReadyAt = g.GcdRemaining,
            // When the last GCD went out, from the game's GCD timer. Without it every real weave looked
            // "too long after the GCD" and Stardiver was never allowed (seen live: once in 12 minutes).
            LastGcdAt = g.GcdRemaining > 0.01 ? g.GcdRemaining - g.GcdLength : -10,
            LockUntil = g.AnimationLock,
            SpeedScale = g.GcdLength / 2.5,
            Gauge = g.Gauge,
            Mp = g.Mp,
            MaxMp = g.MaxMp,
            Combo = g.Combo,
            ComboUntil = g.ComboRemaining,
            PartyBuffs = g.PartyBuffs.ToList(),
            Downtime = g.Downtime,
            Pos = g.Position,
            Cd = new(g.Cooldowns),
        };
        foreach (var (k, v) in g.Statuses) s.Statuses[k] = (v.Left, v.Stacks);
        // Your DoTs on the other enemies (spreading): "Dia@<id>".
        foreach (var e in g.Enemies)
            if (!e.IsTarget)
                foreach (var (name, left) in e.Dots) s.Statuses[DotKey(name, e.Id)] = (left, 1);
        return s;
    }

    /// <summary>The gauge's cap now (raised while its MaxWith status is up).</summary>
    public int GaugeMax(JobBinding job)
    {
        var g = job.Def.Gauge;
        if (g == null) return 100;
        return g.MaxWith is { } w && Has(w.Status) ? Math.Max(g.Max, w.Max) : g.Max;
    }

    public bool Has(string status) => Statuses.TryGetValue(status, out var v) && v.Until > T && v.Stacks > 0;
    public int StacksOf(string status) => Has(status) ? Statuses[status].Stacks : 0;

    /// <summary>Move the clock forward: statuses run out, cooldowns come back, idle time is counted.</summary>
    public void AdvanceTo(double t)
    {
        if (t <= T) return;
        var dt = t - T;
        // MP: natural regen plus MP-over-time buffs ([Estimate] smoothed; the game ticks every 3 s).
        if (Mp < MaxMp)
        {
            var perTick = (double)MpRegenPerTick;
            if (statusDefs != null)
                foreach (var (name, v) in Statuses)
                    if (v.Until > T && statusDefs.TryGetValue(name, out var sd) && sd.MpPerTick > 0)
                        perTick += sd.MpPerTick * Math.Min(dt, v.Until - T) / dt;
            Mp = Math.Min(MaxMp, Mp + perTick / 3 * dt);
        }
        foreach (var key in Cd.Keys.ToList())
        {
            var c = Cd[key];
            var left = dt;
            while (left > 0)
            {
                if (c.Charges >= c.MaxCharges)
                {
                    Idle[key] = Idle.GetValueOrDefault(key) + left;
                    c.NextChargeIn = 0;
                    break;
                }
                if (c.NextChargeIn > left) { c.NextChargeIn -= left; break; }
                left -= c.NextChargeIn;
                c.Charges++;
                c.NextChargeIn = c.Charges < c.MaxCharges ? c.RecastPerCharge : 0;
            }
            Cd[key] = c;
        }
        // Gauge timers: Polyglot, lilies, Addersgall.
        if (statusDefs != null)
            foreach (var (name, sd) in statusDefs)
            {
                if (sd.Every <= 0 || sd.EveryStatus == null || !Statuses.TryGetValue(name, out var tv) || tv.Until <= T) continue;
                var until = tv.Until;
                while (until <= t)
                {
                    statusDefs.TryGetValue(sd.EveryStatus, out var gd);
                    Statuses.TryGetValue(sd.EveryStatus, out var cur);
                    var have = cur.Until > until ? cur.Stacks : 0;
                    var max = gd?.MaxStacks > 0 ? gd.MaxStacks : 99;
                    Statuses[sd.EveryStatus] = (999999, Math.Min(max, have + sd.EveryStacks));
                    until += sd.Every;
                }
                Statuses[name] = (until, 1);
            }
        T = t;
        if (Combo != null && ComboUntil <= T) Combo = null;
    }

    public bool Ready(BoundAction a) =>
        a.CooldownGroup < 0 || !Cd.TryGetValue(a.CooldownGroup, out var c) || c.Charges > 0;

    public bool Meets(Condition c, JobBinding job)
    {
        if (c.MinLevel > job.Level || (c.MaxLevel > 0 && job.Level > c.MaxLevel)) return true;
        var ok = true;
        if (c.Status != null && c.StacksVs != null) ok &= StacksOf(c.Status) - StacksOf(c.StacksVs) <= c.MaxLead;
        else if (c.Status != null && c.MaxLeft is { } ml) ok &= !Has(c.Status) || Statuses[c.Status].Until - T <= ml;
        else if (c.Status != null) ok &= c.MinStacks is { } n ? StacksOf(c.Status) >= n : Has(c.Status);
        if (c.Gauge is { } g) ok &= Gauge >= g;
        if (c.Not != null) ok &= !Meets(c.Not, job);
        if (c.Any is { Count: > 0 } any) ok &= any.Any(x => Meets(x, job));
        if (c.All is { Count: > 0 } all) ok &= all.All(x => Meets(x, job));
        return ok;
    }

    /// <summary>Requirements other than range and cooldown.</summary>
    public bool Allowed(BoundAction a, JobBinding job)
    {
        var d = a.Def;
        if (d.Requires.Any(c => !Meets(c, job))) return false;
        if (d.RequiresCombo && !(d.Follows(Combo) && ComboUntil > T) && !(d.ComboWith != null && Has(d.ComboWith))) return false;
        var mp = MpCostOf(a);
        if (!TankResourceReserve.CanSpend(Mp, mp, MpFloor)) return false;
        if (d.UsesCharge is { } u && !u.FreeWith.Any(Has) && job.ByName.TryGetValue(u.Action, out var src) &&
            Cd.TryGetValue(src.CooldownGroup, out var sc) && sc.Charges <= 0) return false;
        if (d.GaugeCost > 0 && Gauge < d.GaugeCost && !(d.FreeWith != null && Has(d.FreeWith))) return false;
        // FreeWith also waives stack costs (Red Mage's Magicked Swordplay: the enchanted combo costs no mana).
        if (!(d.FreeWith != null && d.GaugeCost == 0 && Has(d.FreeWith)))
            foreach (var cost in d.StackCost) if (StacksOf(cost.Status) < cost.Stacks) return false;
        return true;
    }

    /// <summary>The boost this action would get now, if any (first listed status that's up).</summary>
    public Boost? BoostFor(BoundAction a, bool combo = false) =>
        a.Def.Boosts.FirstOrDefault(b => Has(b.Status) && (!b.ComboOnly || combo));

    /// <summary>What a status up right now does to this action's GCD length (1: nothing).</summary>
    public double RecastMult(BoundAction a)
    {
        foreach (var c in a.Def.RecastWith)
            if (StacksOf(c.Status) >= c.MinStacks) return c.Mult;
        return 1;
    }

    /// <summary>Cast time if pressed now (0 = instant).</summary>
    public double CastFor(BoundAction a)
    {
        if (a.Def.CastTime <= 0 || BoostFor(a) is { Instant: true }) return 0;
        var t = a.Def.CastTime * SpeedScale;
        foreach (var c in a.Def.CastTimeWith)
            if (StacksOf(c.Status) >= c.MinStacks) { t *= c.Mult; break; }
        return t;
    }

    public double DamageMult(JobBinding job)
    {
        var m = 1.0;
        foreach (var (name, v) in Statuses)
            if (v.Until > T && job.Def.Statuses.TryGetValue(name, out var sd)) m *= sd.DamageMult;
        foreach (var (mult, from, until) in PartyBuffs)
            if (from <= T && until > T) m *= mult;
        return m;
    }

    /// <summary>A time to live at or past this means "not dying" (a dummy, no estimate yet).</summary>
    public const double NoDeath = 999;

    /// <summary>The DoT statuses an action puts on its target, at this level.</summary>
    public static IEnumerable<DotDef> DotsOf(BoundAction a, JobBinding job) =>
        (a.Def.Dot != null ? a.Def.Dots.Prepend(a.Def.Dot) : a.Def.Dots)
        .Where(d => d.MinLevel <= job.Level && (d.MaxLevel == 0 || job.Level <= d.MaxLevel));

    /// <summary>
    /// Single-target damage over time can go on an enemy other than your target (Dia, Biolysis, the
    /// Bard bites, High Thunder): a GCD, not an area action, not tied to a combo step or a positional.
    /// </summary>
    public static bool Spreadable(BoundAction a, JobBinding job) =>
        a.IsGcd && !a.IsAoe && a.Def.Sequence == null && a.Def.Positional == null && !a.Def.AllyTarget &&
        DotsOf(a, job).Any() && DotsOf(a, job).All(d => !d.ComboOnly);

    /// <summary>Spreadable and not switched off by the job file (spreadUpTo 1: never, one enemy is just your target).</summary>
    public static bool CanSpread(BoundAction a, JobBinding job) => Spreadable(a, job) && a.Def.SpreadUpTo != 1;

    /// <summary>Key of your DoT on another enemy ("Dia@1234"); the plain name is the one on your target.</summary>
    public static string DotKey(string status, ulong enemy) => $"{status}@{enemy}";

    /// <summary>
    /// Swap the action's DoTs on your target with the ones on another enemy (call again to swap back).
    /// In between, Allowed/Apply see that enemy's DoTs as "the target's": the refresh rules (Dia only in
    /// its last seconds, Iron Jaws only with both bites up) then apply to that enemy.
    /// </summary>
    public void SwapDots(BoundAction a, JobBinding job, ulong enemy)
    {
        foreach (var name in DotsOf(a, job).Select(d => d.Status).Distinct())
        {
            var key = DotKey(name, enemy);
            var hadPlain = Statuses.TryGetValue(name, out var plain);
            var hadOther = Statuses.TryGetValue(key, out var other);
            Statuses.Remove(name);
            Statuses.Remove(key);
            if (hadOther) Statuses[name] = other;
            if (hadPlain) Statuses[key] = plain;
        }
    }

    /// <summary>
    /// Potency the action's DoTs would add on an enemy that dies at `dies` (same clock as T), from its
    /// current DoT state (plain keys): only the ticks that land before it dies, less what a refresh overwrites.
    /// </summary>
    public double DotGain(BoundAction a, JobBinding job, double dies)
    {
        var v = 0.0;
        foreach (var dot in DotsOf(a, job))
        {
            var had = Statuses.TryGetValue(dot.Status, out var old) && old.Until > T ? old.Until - T : 0;
            v += a.DotPotencyOf(dot) * Ticking(T, dot.Duration, had, dies) / 3;
        }
        return v;
    }

    /// <summary>Seconds of new ticking a DoT of `duration` adds at time t over one with `had` left, on an enemy dying at `dies`.</summary>
    private double Ticking(double t, double duration, double had, double dies)
    {
        // Ticks don't land while the boss is away.
        var lasts = dies >= NoDeath || double.IsInfinity(dies);
        if (Downtime.Count > 0)
            return lasts ? Uptime(t + had, t + duration) : Uptime(Math.Min(t + had, dies), Math.Min(t + duration, dies));
        if (lasts) return Math.Max(0, duration - had);
        return Math.Max(0, Math.Min(t + duration, dies) - Math.Min(t + had, dies));
    }

    /// <summary>
    /// Use an action at the current time. Returns the damage it adds. Hits: how many enemies it
    /// reaches. critDhFactor: [Estimate] guaranteed crit+DH vs an average hit. Lives: when each enemy
    /// it hits is expected to die (same clock as T; null or 999+: never), so damage over time only
    /// counts the ticks that land (a 30 s Dia on a mob with 5 s left is worth its hit and 1 tick).
    /// </summary>
    public double Apply(BoundAction a, JobBinding job, int hits, double critDhFactor, double critFactor = 1.35, IReadOnlyList<double>? lives = null)
    {
        var d = a.Def;
        var realCombo = d.Follows(Combo) && ComboUntil > T;
        // Meikyo Shisui-style: counts as the combo step without one (uses a stack below).
        var comboByStatus = !realCombo && d.ComboWith != null && Has(d.ComboWith);
        var combo = realCombo || comboByStatus;
        // "Only while X is up" is judged as the action starts, before it uses anything up (the
        // third Fell Cleave in Inner Release spends the last stack and still grants Burgeoning Fury;
        // found by the simulator: Primal Wrath never came up).
        var upAtStart = d.Grants.Where(gr => gr.IfStatus != null).Select(gr => gr.IfStatus!)
            .Concat(d.Grants.SelectMany(gr => gr.UnlessStatus)).Where(Has).ToHashSet();
        var stacksAtStart = d.Grants.Where(gr => gr.IfStatus != null).Select(gr => gr.IfStatus!).Distinct().ToDictionary(n => n, StacksOf);
        var potency = combo && a.ComboPotency > 0 ? a.ComboPotency : a.Potency;
        // Gauge-scaled (Beastmaster's TP spenders): from the gauge before it's spent.
        if (d.PotencyByGauge is { } pg && pg.To > pg.From)
            potency = pg.Min + (pg.Max - pg.Min) * Math.Clamp((Gauge - pg.From) / (double)(pg.To - pg.From), 0, 1);
        Mp -= MpCostOf(a);
        // Walking could do this job (True North while auto-move can reach the rear or flank).
        if (d.CostIfCanMove > 0 && Pos != null && !Pos.Omni && (Pos.RearEta < 999 || Pos.FlankEta < 999)) Damage -= d.CostIfCanMove;
        // Decided before anything is used up (Kassatsu both boosts and frees the ninjutsu).
        var freeCharge = d.UsesCharge != null && d.UsesCharge.FreeWith.Any(Has);
        var boost = BoostFor(a, combo);
        LastCast = CastFor(a);
        LastRecastMult = RecastMult(a);
        // A boost at the action's own level-100 potency only changes the cast (Swiftcast, Firestarter):
        // below 100 it keeps the potency at your level.
        if (boost is { Bonus: > 0 }) potency += boost.Bonus;
        else if (boost != null && !(a.LevelScaled && Math.Abs(boost.Potency - d.Potency) < 0.01)) potency = boost.Potency;
        // Positional: lands under True North, on a target without positionals, if you're already on
        // that side, or if auto-move can get you there before this GCD.
        if (d.Positional != null && d.PositionalBonus > 0 && potency > 0 &&
            (Has(job.Def.TrueNorthStatus) || (Pos != null && Pos.Satisfied(d.Positional, T))))
            potency += d.PositionalBonus;

        // Guaranteed crit+DH: the action's own, or a stack of a status that grants it to this action.
        if (comboByStatus) UseStack(d.ComboWith!);
        var critDh = d.CritDh;
        string? stackUsed = null;
        foreach (var (name, sd) in job.Def.Statuses)
            if (sd.CritDhFor.Contains(d.Name) && Has(name)) { critDh = true; stackUsed = name; break; }
        // Guaranteed crit only (Life Surge: "*" = the next weaponskill that deals damage).
        var crit = d.Crit && !critDh;
        if (!critDh && !crit && potency > 0)
            foreach (var (name, sd) in job.Def.Statuses)
                if (sd.CritFor.Count > 0 && Has(name) && (sd.CritFor.Contains(d.Name) || (a.IsGcd && sd.CritFor.Contains("*"))))
                { crit = true; stackUsed = name; break; }

        var dmg = 0.0;
        var down = Downtime.Any(w => w.From <= T && w.Until > T);
        if (potency > 0 && !down && hits > 0)
        {
            var h = hits;
            var total = potency * (!a.IsAoe ? 1 : 1 + (h - 1) * (1 - a.Falloff));
            dmg = total * DamageMult(job) * (critDh ? critDhFactor : crit ? critFactor : 1);
        }
        // Damage over time: the ticks it adds (a refresh loses the ticks the old one had left), and only
        // those that land before each enemy it hit dies.
        foreach (var dot in DotsOf(a, job))
        {
            if ((dot.ComboOnly && !combo) || down || hits <= 0 || hits < d.MinHits) continue;
            var had = Statuses.TryGetValue(dot.Status, out var old) && old.Until > T ? old.Until - T : 0;
            // An AoE's damage over time ticks on everything it hit (Doton, Bow Shock, Bioblaster).
            var n = a.IsAoe ? Math.Max(1, hits) : 1;
            var seconds = 0.0;
            for (var i = 0; i < n; i++)
                seconds += Ticking(T, dot.Duration, had, lives != null && i < lives.Count ? lives[i] : NoDeath);
            dmg += a.DotPotencyOf(dot) * seconds / 3 * DamageMult(job);
            Statuses[dot.Status] = (T + dot.Duration, 1);
        }
        // Potency per stack used up (Automaton Queen: Battery).
        if (d.PotencyPerStack is { } pps && StacksOf(pps.Status) > 0)
        {
            if (!down && hits > 0) dmg += pps.Potency * StacksOf(pps.Status) * a.Def.PetMult * DamageMult(job);
            Statuses.Remove(pps.Status);
        }
        // Earlier damage is worth slightly more: without this, sequences that do the same things in a
        // different order tie, and procs drift to the end of their window (seen in testing: Primal
        // Ruination held to the last 0.1 s of its 20 s). [Estimate] 0.3% per second.
        Damage += dmg * Math.Max(0.5, 1 - TimePreference * T);

        // Costs: a free-with stack, else gauge.
        if (d.GaugeAll) Gauge = 0;
        else if (d.GaugeCost > 0)
        {
            if (d.FreeWith != null && Has(d.FreeWith)) UseStack(d.FreeWith);
            else Gauge -= d.GaugeCost;
        }
        // Every stack of a status into gauge / other stacks (Rally: 70 TP per Mastered Instinct).
        if (d.PerStack is { } ps && StacksOf(ps.Status) is var used and > 0)
        {
            Gauge = Math.Min(GaugeMax(job), Gauge + ps.Gauge * used);
            if (ps.Grant != null && ps.GrantStacks > 0)
            {
                job.Def.Statuses.TryGetValue(ps.Grant, out var gsd);
                var have = StacksOf(ps.Grant);
                var max = gsd?.MaxStacks > 0 ? gsd.MaxStacks : 999;
                Statuses[ps.Grant] = (999999, Math.Min(max, have + ps.GrantStacks * used));
            }
            Statuses.Remove(ps.Status);
        }
        if (stackUsed != null && stackUsed != d.FreeWith) UseStack(stackUsed);
        if (boost is { Consume: true }) UseStack(boost.Status);
        foreach (var c in d.ConsumesStack)
        {
            var had = Has(c);
            UseStack(c);
            if (had && !Has(c) && job.Def.Statuses.TryGetValue(c, out var spent) && spent.WhenUsedUp is { Status: not null } w &&
                w.MinLevel <= job.Level) Grant(w, job);
        }
        if (d.StackCost.Count > 0 && d.GaugeCost == 0 && d.FreeWith != null && Has(d.FreeWith)) UseStack(d.FreeWith);
        else foreach (var cost in d.StackCost) for (var i = 0; i < cost.Stacks; i++) UseStack(cost.Status);
        // Shadows (Bunshin): an extra hit on each damaging weaponskill (not ninjutsu). Blood Weapon:
        // gauge and MP on each one.
        if (a.IsGcd && d.Sequence == null && potency > 0 && hits > 0)
            foreach (var (name, sd) in job.Def.Statuses)
            {
                if ((sd.ExtraPerWeaponskill <= 0 && sd.ExtraGauge <= 0 && sd.ExtraMp <= 0) || !Has(name)) continue;
                if (!down && sd.ExtraPerWeaponskill > 0)
                {
                    var extra = sd.ExtraPerWeaponskill * DamageMult(job);
                    dmg += extra;
                    Damage += extra * Math.Max(0.5, 1 - TimePreference * T);
                }
                Gauge = Math.Min(GaugeMax(job), Gauge + sd.ExtraGauge);
                if (sd.ExtraMp > 0) Mp = Math.Min(MaxMp, Mp + sd.ExtraMp);
                if (sd.ExtraUsesStack) UseStack(name);
            }
        // A charge of another action (a mudra), unless something makes it free (Kassatsu).
        if (d.UsesCharge is { } use && !freeCharge && job.ByName.TryGetValue(use.Action, out var chargeOf) &&
            Cd.TryGetValue(chargeOf.CooldownGroup, out var mc))
        {
            if (mc.Charges >= mc.MaxCharges) mc.NextChargeIn = mc.RecastPerCharge;
            mc.Charges = Math.Max(0, mc.Charges - 1);
            Cd[chargeOf.CooldownGroup] = mc;
        }
        foreach (var c in d.Consumes) Statuses.Remove(c);
        // A weaponskill or spell ends the Continuation-style procs (before this one grants its own).
        if (a.IsGcd)
            foreach (var (name, sd) in job.Def.Statuses)
                // ...except a status this GCD is using (Executioner's Gibbet spends one of two Executioner stacks).
                if (sd.EndsOnGcd && !d.KeepsReady.Contains(name) && !d.ConsumesStack.Contains(name) && !d.Consumes.Contains(name)) Statuses.Remove(name);

        foreach (var g in d.Grants)
        {
            if (g.ComboOnly && !combo) continue;
            if (g.UnlessStatus.Count > 0 && g.UnlessStatus.Any(upAtStart.Contains)) continue;
            if (g.Chance > 0 && g.Chance < 1 && (g.IfStatus == null || upAtStart.Contains(g.IfStatus)) && g.MinLevel <= job.Level && (g.MaxLevel == 0 || job.Level <= g.MaxLevel))
            {
                if (Rng != null) { if (Rng.NextDouble() >= g.Chance) continue; }
                else
                {
                    // Look-ahead: the proc's expected worth, not the proc.
                    var worth = g.Gauge * (job.Def.Gauge?.ValuePerUnit ?? 0);
                    if (g.Status != null && job.Def.Statuses.TryGetValue(g.Status, out var csd)) worth += csd.TerminalValueFor(job.Level) * Math.Max(1, g.Stacks);
                    Damage += g.Chance * worth;
                    continue;
                }
            }
            if (g.IfStatus != null && !upAtStart.Contains(g.IfStatus)) continue;
            if (g.IfStatus != null && g.IfStacks > 1 && stacksAtStart.GetValueOrDefault(g.IfStatus) < g.IfStacks) continue;
            if (g.MinLevel > job.Level || (g.MaxLevel > 0 && job.Level > g.MaxLevel)) continue;
            if (g.Gauge != 0) Gauge = Math.Min(Math.Max(GaugeMax(job), Gauge), Gauge + g.Gauge);
            if (g.Mp != 0) Mp = Math.Clamp(Mp + g.Mp, 0, MaxMp);
            if (g.Status != null) Grant(g, job);
        }
        if (d.Extends is { } e && Has(e.Status))
        {
            var cur = Statuses[e.Status];
            Statuses[e.Status] = (Math.Min(T + e.Max, cur.Until + e.Seconds), cur.Stacks);
        }
        foreach (var r in d.ReducesRecast != null ? d.ReducesRecastMore.Prepend(d.ReducesRecast) : d.ReducesRecastMore)
        {
            if (r.MinLevel > job.Level || !job.ByName.TryGetValue(r.Action, out var other) || !Cd.TryGetValue(other.CooldownGroup, out var oc)) continue;
            var left = r.Seconds;
            while (left > 0 && oc.Charges < oc.MaxCharges)
            {
                if (oc.NextChargeIn > left) { oc.NextChargeIn -= left; break; }
                left -= oc.NextChargeIn;
                oc.Charges++;
                oc.NextChargeIn = oc.Charges < oc.MaxCharges ? oc.RecastPerCharge : 0;
            }
            Cd[other.CooldownGroup] = oc;
        }

        foreach (var (name, sd) in job.Def.Statuses)
            if (sd.EndsWithout != null && Has(name) && !Has(sd.EndsWithout)) Statuses.Remove(name);

        // Cooldown.
        if (a.CooldownGroup >= 0 && Cd.TryGetValue(a.CooldownGroup, out var cd))
        {
            if (cd.Charges >= cd.MaxCharges) cd.NextChargeIn = cd.RecastPerCharge;
            cd.Charges = Math.Max(0, cd.Charges - 1);
            Cd[a.CooldownGroup] = cd;
        }

        // Combo: a combo step continues it, other GCDs break it unless they keep it.
        if (a.IsGcd)
        {
            var continues = job.Actions.Any(x => x.Def.Follows(d.Name));
            if (continues && (d.ComboFrom == null || combo)) { Combo = d.Name; ComboUntil = T + 30; }
            else if (!d.KeepsCombo) Combo = null;
        }

        // A press with nothing to gain shouldn't tie with not pressing (found by the simulator: True
        // North used every time it was ready, for nothing). A token cost breaks the tie.
        if (!a.IsGcd) Damage -= 0.1;
        Path.Add(d.Name);
        return dmg;
    }

    private void UseStack(string status)
    {
        if (!Statuses.TryGetValue(status, out var v)) return;
        if (v.Stacks <= 1) Statuses.Remove(status);
        else Statuses[status] = (v.Until, v.Stacks - 1);
    }

    private void Grant(Grant g, JobBinding job)
    {
        var name = g.Status!;
        job.Def.Statuses.TryGetValue(name, out var sd);
        Statuses.TryGetValue(name, out var cur);
        var active = cur.Until > T;
        double until;
        if (g.Extend && active) until = Math.Min(T + (g.Max > 0 ? g.Max : g.Duration), cur.Until + g.Duration);
        else until = T + g.Duration;
        int stacks;
        if (g.Stacks > 0 && sd?.MaxStacks > 0) stacks = Math.Min(sd.MaxStacks, (active ? cur.Stacks : 0) + g.Stacks);
        else stacks = Math.Max(1, g.Stacks);
        Statuses[name] = (until, stacks);

        if (sd?.AtMax is { } next && sd.MaxStacks > 0 && stacks >= sd.MaxStacks)
        {
            Statuses.Remove(name);
            Statuses[next] = (T + sd.AtMaxDuration, 1);
        }
    }
}
