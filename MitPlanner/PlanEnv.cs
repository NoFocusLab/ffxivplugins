namespace MitPlanner;

/// <summary>
/// What the plan generator and the cooldown check need from the game, so the same code runs in the
/// plugin (live values, <c>GameEnv</c> in PlanCheck.Game.cs) and offline in MitPlanner.Check (game data
/// from a file). Nothing else in the planning core touches the game.
/// </summary>
public interface IPlanEnv
{
    /// <summary>Charges the action has at the level being planned (1 for ordinary cooldowns).</summary>
    int MaxCharges(uint actionId);

    /// <summary>Seconds before the hit to start pressing the entry (lead + cast time + GCDs first).</summary>
    float PressBefore(PlanEntry entry);
}
