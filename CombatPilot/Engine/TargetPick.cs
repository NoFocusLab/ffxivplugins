using System;
using System.Collections.Generic;
using System.Linq;

namespace CombatPilot.Engine;

/// <summary>An AoE aimed at a candidate: potency, falloff for everyone after the first, and how long each enemy it hits lives.</summary>
public sealed record TargetAoe(double Potency, double Falloff, double[] Ttks);

/// <summary>An enemy already fighting that could be the target. No game access, so the simulator's check tests the choice too.</summary>
/// <param name="Ring">Your ring to its ring (y).</param>
/// <param name="OnTank">Your party's tank is targeting it (tiebreak).</param>
/// <param name="Hidden">No line of sight as you stand.</param>
public sealed record TargetCandidate(ulong Id, double Ring, double Ttk, bool OnTank, bool Hidden, IReadOnlyList<TargetAoe> Aoes);

/// <summary>
/// Which enemy to target (the owner, Dec 24: once a pull has started keep picking enemies in combat, "target should always be
/// most dps first"): the one your next few GCDs do the most total damage from. The tank's target breaks a tie, then the
/// nearest. A switch away from a living target needs <see cref="Better"/>.
/// </summary>
public static class TargetPick
{
    /// <summary>Another enemy has to be worth this much more before a living target is left.</summary>
    public const double Better = 1.15;
    /// <summary>GCDs looked at.</summary>
    public const int Gcds = 4;
    /// <summary>Values this close are a tie.</summary>
    private const double Tie = 0.97;
    /// <summary>Running speed (y/s).</summary>
    private const double Speed = 6;

    /// <summary>Potency the next GCDs do with this one targeted: single target or the best AoE around it, walk included.</summary>
    /// <param name="current">Your target now: one about to die is finished rather than left (only its last GCD's worth is lost).</param>
    public static double Value(TargetCandidate c, double single, double range, double gcd, bool current = false)
    {
        var time = Math.Max(gcd / 2, Gcds * gcd - Math.Max(0, c.Ring - range) / Speed);
        double Presses(double ttk) => Math.Min(time, ttk) / gcd;
        var own = current && c.Ttk > gcd ? time : c.Ttk;
        var best = single * Presses(own);
        foreach (var a in c.Aoes)
        {
            var hits = a.Ttks.OrderByDescending(t => t).ToList();
            if (hits.Count < 2) continue;
            best = Math.Max(best, a.Potency * hits.Select((t, i) => Presses(t) * (i == 0 ? 1 : 1 - a.Falloff)).Sum());
        }
        return c.Hidden ? best / 2 : best;
    }

    /// <summary>The enemy to target now, or null to leave the target as it is.</summary>
    /// <param name="current">Your living, damageable target; 0: none.</param>
    /// <param name="yours">You picked it yourself: it stays until it's gone.</param>
    public static TargetCandidate? Choose(IReadOnlyList<TargetCandidate> all, ulong current, bool yours, double single, double range, double gcd)
    {
        if (all.Count == 0 || (current != 0 && yours)) return null;
        var values = all.Select(c => (C: c, V: Value(c, single, range, gcd, c.Id == current))).ToList();
        var top = values.Max(v => v.V);
        var pick = values.Where(v => v.V >= top * Tie).OrderByDescending(v => v.C.OnTank).ThenBy(v => v.C.Ring).First();
        if (current == 0) return pick.C;
        var now = values.FirstOrDefault(v => v.C.Id == current);
        return now.C == null || pick.C.Id == current || pick.V < now.V * Better ? null : pick.C;
    }
}
