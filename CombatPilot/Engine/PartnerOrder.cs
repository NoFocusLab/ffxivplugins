using System;
using System.Collections.Generic;
using System.Linq;

namespace CombatPilot.Engine;

/// <summary>A party member an ally-targeted action could go on. No game access, so the simulator's check tests it too.</summary>
/// <param name="Weak">Weakness or Brink of Death: they deal less for now.</param>
/// <param name="HasIt">Already has this action's buff (another Astrologian's card): a second one adds nothing.</param>
public sealed record PartnerCandidate(string Job, bool Weak = false, bool HasIt = false);

public static class PartnerOrder
{
    /// <summary>
    /// [Estimate] A general "who benefits most" order (high personal damage and burst-aligned jobs first), for
    /// actions whose job file gives no "allyOrder" of its own.
    /// </summary>
    public static readonly string[] Default =
        { "SAM", "PCT", "VPR", "MNK", "NIN", "DRG", "RPR", "BLM", "RDM", "SMN", "MCH", "BRD", "DNC" };

    private static readonly HashSet<string> Tanks = new() { "PLD", "WAR", "DRK", "GNB", "GLA", "MRD" };
    private static readonly HashSet<string> Healers = new() { "WHM", "SCH", "AST", "SGE", "CNJ" };

    /// <summary>Your own order if you set one, else the action's (job file), else the general one.</summary>
    public static IReadOnlyList<string> For(IReadOnlyList<string> yours, IReadOnlyList<string> action) =>
        yours.Count > 0 ? yours : action.Count > 0 ? action : Default;

    /// <summary>
    /// Index of the best candidate, or -1 without any. Someone who already has the buff comes last, a weakened
    /// member after everyone at full strength; then the job order. Jobs not listed come after it, then tanks, then healers.
    /// </summary>
    public static int Best(IReadOnlyList<PartnerCandidate> who, IReadOnlyList<string> order)
    {
        if (who.Count == 0) return -1;
        return Enumerable.Range(0, who.Count)
            .OrderBy(i => who[i].HasIt).ThenBy(i => who[i].Weak).ThenBy(i => Rank(who[i].Job, order)).First();
    }

    private static int Rank(string job, IReadOnlyList<string> order)
    {
        for (var i = 0; i < order.Count; i++)
            if (string.Equals(order[i], job, StringComparison.OrdinalIgnoreCase)) return i;
        return Healers.Contains(job) ? 2000 : Tanks.Contains(job) ? 1000 : 500;
    }
}
