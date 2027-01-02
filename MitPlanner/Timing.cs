using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using Action = Lumina.Excel.Sheets.Action;

namespace MitPlanner;

/// <summary>
/// When to start pressing a plan entry. An entry's LeadSeconds is when it should be DONE, before
/// the hit. On top of that:
///   + its cast time (live, with your spell speed),
///   + one GCD for each button that has to go first (Sage: Eukrasia before Eukrasian Diagnosis),
///   + for a GCD spell, one more GCD of room, since the GCD may still be rolling when its time
///     comes (the press is queued; it then lands somewhere in that window, so "at least N s
///     before" rather than exactly). A heal for after the hit (a negative lead) gets no such room,
///   + Earthly Star: 10 s to mature before it's detonated at the lead time.
/// Tank mits are instant off-GCDs, so for them this is just LeadSeconds, as before.
/// </summary>
public static unsafe class Timing
{
    /// <summary>Seconds before the hit to start pressing (negative: after it).</summary>
    public static float PressBefore(PlanEntry entry)
    {
        var prereq = HealerKits.Prereq(entry.ActionId);
        return HealerKits.PressBefore(entry.ActionId, entry.LeadSeconds, CastSeconds(entry.ActionId),
            prereq != 0 ? RecastSeconds(prereq) : 0, CostsGcd(entry.ActionId), GcdSeconds(entry.ActionId));
    }

    /// <summary>What decides when a press is too late: its GCD room, its cast and the GCD that goes first.</summary>
    public static PressTiming Deadline(PlanEntry entry)
    {
        var prereq = HealerKits.Prereq(entry.ActionId);
        return new(HealerKits.GcdRoom(entry.LeadSeconds, CostsGcd(entry.ActionId), GcdSeconds(entry.ActionId)),
            CastSeconds(entry.ActionId), prereq != 0 ? RecastSeconds(prereq) : 0);
    }

    /// <summary>What <see cref="PressBefore"/> adds to the lead: cast time, GCDs that go first, GCD room, maturing time.</summary>
    public static float Extra(PlanEntry entry) => PressBefore(entry) - entry.LeadSeconds;

    /// <summary>A GCD, or an ability with its own cooldown that rolls the GCD too (Macrocosmos).</summary>
    public static bool CostsGcd(uint actionId) => HealerKits.AlsoRollsGcd(actionId) || IsGcd(actionId);

    private static float GcdSeconds(uint actionId) => HealerKits.AlsoRollsGcd(actionId) ? 2.5f : RecastSeconds(actionId);

    public static bool IsGcd(uint actionId) =>
        Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(actionId) is { } r && r.CooldownGroup == 58;

    /// <summary>Live cast time (spell speed, swiftcast-style procs ignored), else the sheet's.</summary>
    public static float CastSeconds(uint actionId)
    {
        try
        {
            var ms = ActionManager.GetAdjustedCastTime(ActionType.Action, actionId, false);
            if (ms > 0) return ms / 1000f;
            if (ms == 0) return 0f;
        }
        catch { /* not in game yet */ }
        return Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(actionId) is { } r ? r.Cast100ms / 10f : 0f;
    }

    /// <summary>Live recast (GCD length with your spell speed), else the sheet's.</summary>
    public static float RecastSeconds(uint actionId)
    {
        try
        {
            var ms = ActionManager.GetAdjustedRecastTime(ActionType.Action, actionId);
            if (ms > 0) return ms / 1000f;
        }
        catch { /* not in game yet */ }
        return Plugin.DataManager.GetExcelSheet<Action>().GetRowOrDefault(actionId) is { } r ? r.Recast100ms / 10f : 2.5f;
    }
}
