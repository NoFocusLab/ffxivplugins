using System;
using System.Numerics;

namespace MitPlanner;

public static class PlacementProjection
{
    public static PressTarget Resolve(PlanEntry entry, CatalogEntry? ability, ProjectionActor? me, Func<ProjectionActor?> tank,
        Func<ProjectionActor?> boss, Func<Vector3?> arena, Func<string> arenaSource)
    {
        var placement = entry.Placement;
        if (ability == null || placement == EntryPlacement.Default && !ability.IsGround || me is not { } self) return PressTarget.Default;
        if (ability.IsGround)
        {
            return placement switch
            {
                EntryPlacement.OnTank => tank() is { } t ? new(0, t.Position, $"on {t.Name}") : new(0, null, "on the tank (none found)", true),
                EntryPlacement.OnBoss => boss() is { } b ? new(0, b.Position, "on the boss") : new(0, null, "on the boss (not seen yet)", true),
                EntryPlacement.ArenaCenter => arena() is { } c ? new(0, c, $"at arena center ({arenaSource()})") : new(0, null, "at arena center (unknown: save one)", true),
                _ => new(0, self.Position, "on you"),
            };
        }
        if (!ability.CanTargetAlly) return PressTarget.Default;
        return placement switch
        {
            EntryPlacement.OnTank => tank() is { } t ? new(t.Id, null, $"on {t.Name}") : new(0, null, "on the tank (none found)", true),
            EntryPlacement.OnSelf => new(self.Id, null, "on you"),
            _ => PressTarget.Default,
        };
    }
}
