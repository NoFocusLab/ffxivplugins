using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace MitPlanner;

/// <summary>Live game values for the planning core (charges with your traits, cast times with your speed).</summary>
public sealed unsafe class GameEnv : IPlanEnv
{
    public static readonly GameEnv Instance = new();

    public int MaxCharges(uint actionId)
    {
        var am = ActionManager.Instance();
        var live = am != null ? am->GetAdjustedActionId(actionId) : actionId;
        return Math.Max(1, (int)ActionManager.GetMaxCharges(live, 0));
    }

    public float PressBefore(PlanEntry entry) => Timing.PressBefore(entry);
}

public static partial class PlanCheck
{
    /// <summary>The cooldown check with live game values (Plan tab, timeline window, generator in game).</summary>
    public static Dictionary<Guid, PlanConflict> Run(Timeline timeline, IEnumerable<PlanEntry> plan, IReadOnlyList<CatalogEntry> catalog) =>
        Run(timeline, plan, catalog, GameEnv.Instance);
}
