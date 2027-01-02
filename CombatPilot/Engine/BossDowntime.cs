using System.Collections.Generic;

namespace CombatPilot.Engine;

/// <summary>Turns BossMod Reborn's "boss leaves in / returns in" times into downtime windows.</summary>
public static class BossDowntime
{
    /// <summary>Actual live damageability wins over a predicted downtime window.</summary>
    public static bool Damageable(bool alive, bool targetable, bool invulnerable) => alive && targetable && !invulnerable;

    /// <summary>Windows further off than this are left to later (seconds).</summary>
    private const double LookAhead = 90;
    /// <summary>[Assumption] length used when the module names no return.</summary>
    private const double UnknownLength = 30;

    /// <summary>[Assumption] a departure this late (seconds) may still come any moment; later than that, it isn't counted on.</summary>
    private const double Overdue = 5;

    /// <summary>
    /// leaves, returns: seconds to the next downtime start and end; huge = none, below 0 = overdue (BossMod keeps
    /// counting while a step runs long). Returns BossMod's windows, or the fallback (Mit Planner's) when it has none
    /// coming. targetHere: you have an enemy you can hurt right now, so "away now" is wrong. Without that check a
    /// module that only marks the return (Valigarmanda's adds) or waits for HP before the boss leaves would zero all
    /// damage and hold every cooldown for as long as the step lasts.
    /// </summary>
    public static List<(double From, double Until)> Pick(double leaves, double returns, List<(double From, double Until)> fallback, bool targetHere)
    {
        var list = new List<(double From, double Until)>();
        // Away now: the next end comes before the next start.
        if (!targetHere && returns > 0 && returns < leaves && returns <= LookAhead) list.Add((0, returns));
        if (leaves <= LookAhead && (leaves >= -Overdue || !targetHere))
        {
            var length = returns > leaves && returns <= LookAhead + UnknownLength * 2 ? returns - leaves : UnknownLength;
            // Overdue: the return slips by as much.
            var from = leaves >= 0 ? leaves : targetHere ? 1 : 0;
            list.Add((from, from + length));
        }
        if (list.Count > 0) return list;
        foreach (var (from, until) in fallback)
        {
            if (from >= 0 || !targetHere) list.Add((from, until));
            else if (from >= -Overdue && until > 1) list.Add((1, until));
        }
        return list;
    }
}
