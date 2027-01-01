using System;
using System.Collections.Generic;
using System.Linq;

namespace CombatPilot.Engine;

/// <summary>
/// A stretch of a fight, on Mit Planner's timeline clock, where parties keep their 2-minute raid buffs although they're
/// ready: a buff that comes up between From and Until is expected at Until.
/// </summary>
public sealed record BurstHold(uint Territory, string Fight, float From, float Until);

/// <summary>
/// Fights whose parties leave the 2-minute rhythm for a reason the boss-downtime rule can't see. Until is the median
/// Divination / Chain Stratagem press of 14-16 top FFLogs kills, moved to the timeline's clock by the enemy hits both
/// share (Dec 31 2026). From is a little before those buffs come off cooldown.
/// Not here: Necron (everyone is alone while the timeline jumps; the boss-downtime rule covers it) and M10 savage's
/// third burst (top groups split between 246 and 267 s). Every other current savage and extreme keeps the rhythm.
/// </summary>
public static class BurstHolds
{
    public static readonly BurstHold[] Table =
    {
        new(1306, "Guardian Arkveld (extreme)", 230, 271.5f),
        new(1323, "Red Hot and Deep Blue (M10 savage)", 350, 392.5f),
        new(1362, "Enuo (extreme)", 200, 497), // the clock jumps from its add phase (300-317, looping) to 486 when the boss returns
        new(1271, "Zelenia (extreme)", 110, 136.5f),
    };

    /// <summary>
    /// Presses that wait along with your raid buff: Devilment also buffs your dance partner, and belongs right after
    /// Technical Finish (in the simulator it went out 9 s before a held dance).
    /// </summary>
    public static readonly HashSet<string> Along = new() { "Devilment" };

    /// <summary>[Estimate] the most a raid buff that's ready waits for the party (s): a slow add phase shouldn't cost a whole use.</summary>
    public const double MaxWait = 45;
    /// <summary>Your party's own times count for a hold when they fall this close around it (s).</summary>
    private const float Early = 10, Late = 25;

    /// <summary>The hold the clock is in, or the next one that starts within <paramref name="ahead"/> seconds.</summary>
    public static BurstHold? At(uint territory, float clock, float ahead = 0) =>
        clock < 0 ? null : Table.FirstOrDefault(h => h.Territory == territory && clock + ahead >= h.From && clock < h.Until);

    /// <summary>A buff ready at this clock time is expected then: the hold's end, or when it's ready.</summary>
    public static float Expected(uint territory, float ready) => At(territory, ready)?.Until ?? ready;

    /// <summary>
    /// How long your raid buff should wait: (from, until) in seconds from now, or null. learned: for each of the party's
    /// other raid buffs, when your own pulls say it goes out after a given clock time (null: not known). started: the
    /// clock time each of them last went out. No other raid buff in the party: nothing to wait for.
    /// </summary>
    public static (double From, double Until)? Wait(uint territory, float clock, IReadOnlyCollection<string> others,
        Func<string, float, float?> learned, IReadOnlyDictionary<string, float> started, double waited = 0)
    {
        if (others.Count == 0 || waited >= MaxWait || At(territory, clock, 60) is not { } h) return null;
        // The party went early: go with it. Half of the buffs, so that one stray press doesn't count as the burst.
        if (others.Count(o => started.TryGetValue(o, out var at) && at >= h.From && at <= clock) * 2 >= others.Count) return null;
        // Your own party's times win over the table's.
        var own = others.Select(o => learned(o, h.From - Early)).Where(t => t <= h.Until + Late).Select(t => t!.Value).OrderBy(t => t).ToList();
        var until = own.Count > 0 ? own[(own.Count - 1) / 2] : h.Until;
        return until <= clock || until <= h.From ? null : (Math.Max(0, h.From - clock), until - clock);
    }
}
