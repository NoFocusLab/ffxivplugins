using System;
using System.Collections.Generic;
using System.Linq;

namespace CombatPilot.Engine.Healing;

// Healing, step 1: a planner that says what it WOULD heal (shadow mode). Pure code, no game access, so the
// plugin (live party) and the simulator (replaying Combat Recorder logs) run the same decisions.
// Defaults are RotationSolverReborn's (claude/combat-pilot-healing-design.md in the project), to be tuned
// against Jay's listen-mode dungeon runs before anything is pressed.

public enum HealRole { Tank, Healer, Dps }

public sealed class HealMember
{
    public string Key = "";          // "me", "p1".. (recorder) or the object id (live)
    public ulong ObjectId;
    public string Job = "";
    public HealRole Role;
    public bool IsMe;
    public double Hp, MaxHp, Shield;
    public bool Dead;
    /// <summary>Distance from the healer (y).</summary>
    public double Distance;
    /// <summary>Statuses on this member: name -> seconds left (0 = permanent).</summary>
    public Dictionary<string, double> Statuses = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Health with shields, as a fraction of max (what RSR compares; capped at 1).</summary>
    public double Frac => MaxHp <= 0 ? 1 : Math.Min(1, (Hp + Shield) / MaxHp);
    public double HpFrac => MaxHp <= 0 ? 1 : Hp / MaxHp;
    public bool Has(string status) => Statuses.ContainsKey(status);
    public override string ToString() => $"{(IsMe ? "you" : Job)} {Frac * 100:0}%";
}

public sealed class HealState
{
    public List<HealMember> Members = new();
    public HealMember? Me => Members.FirstOrDefault(m => m.IsMe);
    public bool InCombat;
    /// <summary>In a duty (dungeon, trial, raid): between-pull upkeep only applies there.</summary>
    public bool InDuty;
    /// <summary>Shortest time-to-kill among the enemies fighting (999: unknown / none).</summary>
    public double MinEnemyTtk = 999;
    /// <summary>Is another healer in the party (GCD heals are then held back, as RSR does).</summary>
    public bool OtherHealer;
    public double Mp = 10000;
    /// <summary>Every enemy in combat is targeting a tank (aggro set). False when unknown (replays).</summary>
    public bool TankHoldsAggro;
    /// <summary>Can this action be used right now on this member (cooldown, gauge, level, range, line of sight)?</summary>
    public Func<string, HealMember?, bool> Ready = (_, _) => true;
    public bool Moving;
}

/// <summary>Global thresholds (fractions of max HP, shields counted). Defaults: RSR's.</summary>
public sealed class HealRules
{
    public double SingleOgcd { get; set; } = 0.70;
    public double SingleGcd { get; set; } = 0.65;
    public double SingleOgcdHot { get; set; } = 0.65;
    public double SingleGcdHot { get; set; } = 0.55;
    public double AoeOgcd { get; set; } = 0.75;
    public double AoeGcd { get; set; } = 0.65;
    public double AoeHot { get; set; } = 0.55;
    /// <summary>AoE only if the party's HP spread (standard deviation) is under this, or 3+ need a heal.</summary>
    public double AoeSpread { get; set; } = 0.25;
    public double TankFirst { get; set; } = 0.45;
    public double HealerFirst { get; set; } = 0.40;
    public double SelfFirst { get; set; } = 0.40;
    /// <summary>No heals when every enemy dies within this many seconds (unless someone is in danger).</summary>
    public double StopWhenTtk { get; set; } = 8;
    /// <summary>"In danger": below this, the stop rules and co-healer holds don't apply.</summary>
    public double Emergency { get; set; } = 0.30;
    /// <summary>GCD heals with another healer in the party (RSR: off for SGE and AST).</summary>
    public bool GcdHealsWithCoHealer { get; set; }
    public double Range { get; set; } = 30;
}

/// <summary>One heal in a job's priority list (job file "heals.entries", in order).</summary>
public sealed class HealEntry
{
    public string Action { get; set; } = "";
    /// <summary>single | aoe | tank (single, tank only).</summary>
    public string Kind { get; set; } = "single";
    public bool Gcd { get; set; }
    /// <summary>Override of the global threshold for this heal.</summary>
    public double? Below { get; set; }
    /// <summary>Threshold when the target is a tank.</summary>
    public double? TankBelow { get; set; }
    /// <summary>AoE: party members within this of you count.</summary>
    public double Radius { get; set; } = 15;
    /// <summary>Pressed first (Sage: Eukrasia before Eukrasian Diagnosis/Prognosis).</summary>
    public string? Via { get; set; }
    /// <summary>Skip a target that already has one of these ("A|B").</summary>
    public string? SkipIfStatus { get; set; }
    /// <summary>A cast that can't go while moving.</summary>
    public bool Cast { get; set; }
    /// <summary>The healing gauge this spends one of (Addersgall, Lily, Aetherflow); the live game checks it
    /// itself, the replay keeps a count (kit "gauges").</summary>
    public string? Gauge { get; set; }
}

/// <summary>A healing resource the replay has to keep count of (the game does it live).</summary>
public sealed class HealGauge
{
    public string Name { get; set; } = "";
    public int Max { get; set; } = 3;
    /// <summary>One comes back every this many seconds.</summary>
    public double Every { get; set; } = 20;
    public int Start { get; set; } = 3;
}

/// <summary>Keep a status on a member of a role (Sage: Kardia on the tank).</summary>
public sealed class HealUpkeep
{
    public string Action { get; set; } = "";
    /// <summary>The status on the member ("Kardion").</summary>
    public string Status { get; set; } = "";
    public string Role { get; set; } = "Tank";
    public string? Via { get; set; }
    /// <summary>A GCD (goes in a GCD slot; Eukrasian Diagnosis) or an oGCD (a weave slot; Kardia).</summary>
    public bool Gcd { get; set; }
    /// <summary>Only out of combat in a duty (between pulls), not mid-fight.</summary>
    public bool BetweenPulls { get; set; }
    /// <summary>
    /// Only mid-pull once the tank holds every enemy (Jay: a HoT on the tank ticking while it gathers puts
    /// enmity on the healer; fine once they're running to the next pack with the mobs on them, never on
    /// the approach to the first one). Never out of combat.
    /// </summary>
    public bool WhenTankHolds { get; set; }
    /// <summary>Only when the member is under this (fraction, shields counted); 0 = always.</summary>
    public double Below { get; set; }
    /// <summary>Only one member can have it (Kardia/Kardion): on anyone of the role counts.</summary>
    public bool OnlyOne { get; set; }
    /// <summary>Re-apply when the status has less than this left (s).</summary>
    public double Refresh { get; set; } = 3;
}

public sealed class HealKitDef
{
    public List<HealEntry> Entries { get; set; } = new();
    public List<HealUpkeep> Upkeep { get; set; } = new();
    /// <summary>HoTs and shields that slide a member's threshold down (RSR: by time left, 15 s = full).</summary>
    public List<string> HotStatuses { get; set; } = new();
    public List<HealGauge> Gauges { get; set; } = new();
    /// <summary>Where the kit came from (notes only).</summary>
    public string? Source { get; set; }
    public HealRules Rules { get; set; } = new();
}

public sealed record HealDecision(string Action, string? Via, HealMember? Target, string Reason, bool Gcd, bool Aoe);

public static class HealPlanner
{
    /// <summary>What to heal in this slot (gcd: a GCD slot is up; else a weave slot), or null.</summary>
    public static HealDecision? Decide(HealState s, HealKitDef kit, bool gcd)
    {
        var r = kit.Rules;
        var me = s.Me;
        var all = s.Members.Where(m => !m.Dead && m.MaxHp > 0 && m.Distance <= r.Range).ToList();
        if (me == null || all.Count == 0) return null;

        // Upkeep first (Kardia on the tank; Sage's tank shield between trash pulls).
        foreach (var u in kit.Upkeep)
        {
            if (u.BetweenPulls && (s.InCombat || !s.InDuty)) continue;
            if (u.WhenTankHolds && (!s.InCombat || !s.TankHoldsAggro)) continue;
            if (!u.BetweenPulls && !s.InCombat && !s.InDuty) continue;
            if (u.Gcd != gcd) continue;
            // One at a time (Kardia): already on someone of that role is done. Seen in replay of an 8-man
            // fight: Kardia flipped between the two tanks every 5 s, each time to the nearer one.
            if (u.OnlyOne && all.Any(m => RoleIs(m, u.Role) && m.Has(u.Status))) continue;
            var who = all.Where(m => RoleIs(m, u.Role)).OrderBy(m => m.Distance).FirstOrDefault();
            if (who == null) continue;
            if (who.Statuses.TryGetValue(u.Status, out var left) && (left <= 0 || left > u.Refresh)) continue;
            if (u.Below > 0 && who.Frac >= u.Below) continue;
            if (!s.Ready(u.Action, who) || (u.Via != null && !s.Ready(u.Via, me))) continue;
            return new HealDecision(u.Action, u.Via, who, $"upkeep: {u.Status} on {who.Job}", gcd, false);
        }
        if (!s.InCombat) return null;

        var lowest = all.Min(m => m.Frac);
        var danger = lowest < r.Emergency;
        // Enemies about to die: let the fight end instead of healing it.
        if (s.MinEnemyTtk < r.StopWhenTtk && !danger) return null;
        // GCD heals with a co-healer only when someone is in danger (RSR default for SGE/AST).
        if (gcd && s.OtherHealer && !r.GcdHealsWithCoHealer && !danger) return null;

        var target = PickTarget(all, r);
        foreach (var e in kit.Entries.Where(e => e.Gcd == gcd))
        {
            if (e.Cast && s.Moving) continue;
            if (e.Kind == "aoe")
            {
                var near = all.Where(m => m.IsMe || m.Distance <= e.Radius).ToList();
                if (near.Count < Math.Min(3, all.Count)) continue;
                // A light party: the 4 lowest stand for it in a full party (RSR).
                var pool = near.Count > 4 ? near.OrderBy(m => m.Frac).Take(4).ToList() : near;
                var avg = pool.Average(m => m.Frac);
                var sd = Math.Sqrt(pool.Average(m => (m.Frac - avg) * (m.Frac - avg)));
                var thr = e.Below ?? (gcd ? r.AoeGcd : r.AoeOgcd);
                if (pool.Count(m => HasHot(m, kit)) * 2 >= pool.Count) thr = Math.Min(thr, r.AoeHot);
                var needing = near.Count(m => m.Frac < Threshold(m, null, gcd, kit));
                // RSR: AoE when the party is evenly hurt, or when 3+ need a heal. A heal with its own line
                // (Holos 50%) keeps it: seen in replay, Holos at 55% average because 3 were low.
                if (e.Below != null ? avg >= thr : !(avg < thr && sd < r.AoeSpread) && needing < 3) continue;
                if (e.SkipIfStatus != null && pool.Count(m => HasAny(m, e.SkipIfStatus)) * 2 >= pool.Count) continue;
                if (!s.Ready(e.Action, me) || (e.Via != null && !s.Ready(e.Via, me))) continue;
                return new HealDecision(e.Action, e.Via, null,
                    $"party {avg * 100:0}% avg (line {thr * 100:0}%), spread {sd * 100:0}%, {needing} under their single-heal line", gcd, true);
            }
            if (target == null) continue;
            if (e.Kind == "tank" && target.Role != HealRole.Tank) continue;
            var t = Threshold(target, e, gcd, kit);
            if (target.Frac >= t) continue;
            if (e.SkipIfStatus != null && HasAny(target, e.SkipIfStatus)) continue;
            if (!s.Ready(e.Action, target) || (e.Via != null && !s.Ready(e.Via, me))) continue;
            return new HealDecision(e.Action, e.Via, target, $"{target} (under {t * 100:0}%)", gcd, false);
        }
        return null;
    }

    /// <summary>Lowest member, with RSR's overrides: tank under 45%, another healer under 40%, you under 40%.</summary>
    public static HealMember? PickTarget(List<HealMember> all, HealRules r)
    {
        var tank = all.Where(m => m.Role == HealRole.Tank && m.Frac < r.TankFirst).OrderBy(m => m.Frac).FirstOrDefault();
        if (tank != null) return tank;
        var healer = all.Where(m => m.Role == HealRole.Healer && !m.IsMe && m.Frac < r.HealerFirst).OrderBy(m => m.Frac).FirstOrDefault();
        if (healer != null) return healer;
        var me = all.FirstOrDefault(m => m.IsMe && m.Frac < r.SelfFirst);
        if (me != null) return me;
        return all.OrderBy(m => m.Frac).FirstOrDefault(m => m.Frac < 1);
    }

    /// <summary>A member's threshold for this heal (or the global one), slid toward the HoT value by time left.</summary>
    public static double Threshold(HealMember m, HealEntry? e, bool gcd, HealKitDef kit)
    {
        var r = kit.Rules;
        var baseT = gcd ? r.SingleGcd : r.SingleOgcd;
        if (e?.Below is { } b) baseT = b;
        if (m.Role == HealRole.Tank && e?.TankBelow is { } tb) baseT = tb;
        var hot = gcd ? r.SingleGcdHot : r.SingleOgcdHot;
        var left = kit.HotStatuses.Select(h => m.Statuses.TryGetValue(h, out var x) ? (x <= 0 ? 15 : x) : 0).DefaultIfEmpty(0).Max();
        if (left <= 0 || hot >= baseT) return baseT;
        return baseT - (baseT - hot) * Math.Min(left, 15) / 15;
    }

    private static bool HasHot(HealMember m, HealKitDef kit) => kit.HotStatuses.Any(m.Has);
    private static bool HasAny(HealMember m, string list) => list.Split('|').Any(m.Has);
    private static bool RoleIs(HealMember m, string role) =>
        role.Equals("Tank", StringComparison.OrdinalIgnoreCase) ? m.Role == HealRole.Tank :
        role.Equals("Healer", StringComparison.OrdinalIgnoreCase) ? m.Role == HealRole.Healer :
        role.Equals("Self", StringComparison.OrdinalIgnoreCase) ? m.IsMe : m.Role == HealRole.Dps;
}
