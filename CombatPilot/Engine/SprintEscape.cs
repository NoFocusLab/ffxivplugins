using System;
using System.Globalization;

namespace CombatPilot.Engine;

// Sprint to get out of an AoE. Pure code, no game access: the simulator's check runs the same rules.

/// <summary>
/// Sprint when walking won't get you out in time and Sprint would (the owner, Dec 26). Never when even Sprint is too
/// late, nor when Mit Planner's plan has Sprint coming before it would be back.
/// </summary>
public static class SprintEscape
{
    /// <summary>Sprint in the Action sheet, as Mit Planner's plans name it.</summary>
    public const uint ActionId = 3;
    /// <summary>Its recast (s): a planned one sooner than this would find it still cooling down.</summary>
    public const double Recast = 60;
    /// <summary>Move speed with Sprint, against without.</summary>
    public const double Faster = 1.3;
    /// <summary>[Estimate] Seconds to start walking from a standstill, and for a pressed Sprint to take hold.</summary>
    public const double Start = 0.3, TakesHold = 0.3;
    /// <summary>[Estimate] Walking has to arrive this long (s) before the hit to count: the distance is a straight line.</summary>
    public const double Margin = 0.5;

    public enum Verdict { Walk, Unknown, TooLate, Held, NotReady, Sprint }

    /// <param name="distance">Yalms to the nearest safe spot.</param>
    /// <param name="speed">Your move speed (y/s).</param>
    /// <param name="left">Seconds until the AoE goes off (null: BossMod doesn't say).</param>
    /// <param name="moving">Already on the way.</param>
    /// <param name="plannedIn">Seconds until Mit Planner's plan next presses Sprint (null: not in the plan).</param>
    public static (Verdict Verdict, string Why) Decide(double distance, double speed, double? left, bool moving, bool ready, double? plannedIn)
    {
        if (left is not { } t || t <= Start || speed <= 0 || distance <= 0) return (Verdict.Unknown, "");
        var start = moving ? 0 : Start;
        var walk = start + distance / speed;
        var boosted = speed * TakesHold;
        var sprint = start + (distance <= boosted ? distance / speed : TakesHold + (distance - boosted) / (speed * Faster));
        var math = string.Create(CultureInfo.InvariantCulture,
            $"{distance:0.0} y out, {t:0.0} s left: walk {walk:0.0} s, sprint {sprint:0.0} s");
        if (walk + Margin <= t) return (Verdict.Walk, math);
        if (sprint > t) return (Verdict.TooLate, math);
        if (plannedIn is { } p && p < Recast)
            return (Verdict.Held, math + string.Create(CultureInfo.InvariantCulture, $"; Mit Planner wants Sprint in {p:0} s"));
        return ready ? (Verdict.Sprint, math) : (Verdict.NotReady, math);
    }
}
