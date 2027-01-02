using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.SubKinds;

namespace MitPlanner;

public static class Placement
{
    public static readonly string[] GroundNames = { "On the tank", "On me", "On the boss", "Arena center" };
    public static readonly EntryPlacement[] GroundValues = { EntryPlacement.OnTank, EntryPlacement.OnSelf, EntryPlacement.OnBoss, EntryPlacement.ArenaCenter };
    public static readonly string[] AllyNames = { "Game default", "On the tank", "On me" };
    public static readonly EntryPlacement[] AllyValues = { EntryPlacement.Default, EntryPlacement.OnTank, EntryPlacement.OnSelf };

    public static bool IsTank(ulong objectId) =>
        objectId != 0 && Plugin.ObjectTable.SearchById(objectId) is IPlayerCharacter pc && TankKits.For(pc.ClassJob.RowId) != null;

    /// <summary>
    /// The tank a mechanic is about: whoever it targets if that's a tank, else the tank the boss is
    /// attacking, else any tank in the party (not you, if you're one and another exists).
    /// </summary>
    public static IPlayerCharacter? Tank(TargetCheck? check, TimelineRunner runner)
    {
        if (check is { TargetObjectId: not 0 } c && IsTank(c.TargetObjectId))
            return Plugin.ObjectTable.SearchById(c.TargetObjectId) as IPlayerCharacter;
        if (runner.BossEntityId != 0 && Plugin.ObjectTable.SearchByEntityId(runner.BossEntityId) is { } boss && IsTank(boss.TargetObjectId))
            return Plugin.ObjectTable.SearchById(boss.TargetObjectId) as IPlayerCharacter;
        var me = Plugin.ObjectTable.LocalPlayer;
        var tanks = Plugin.PartyList
            .Where(m => TankKits.For(m.ClassJob.RowId) != null)
            .Select(m => Plugin.ObjectTable.SearchByEntityId(m.EntityId) as IPlayerCharacter)
            .Where(p => p != null)
            .ToList();
        return tanks.FirstOrDefault(p => p!.EntityId != me?.EntityId) ?? tanks.FirstOrDefault();
    }

    /// <summary>Resolve an entry's placement right now. Unresolved = it needs a spot nobody knows.</summary>
    public static PressTarget Resolve(PlanEntry entry, CatalogEntry? ability, TargetCheck? check, TimelineRunner runner, ArenaCenter arena)
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        return PlacementProjection.Resolve(entry, ability, me == null ? null : PlanTracker.NativeActor(me),
            () => Tank(check,runner) is { } t ? PlanTracker.NativeActor(t) : null,
            () => runner.BossEntityId != 0 && Plugin.ObjectTable.SearchByEntityId(runner.BossEntityId) is { } b
                ? new ProjectionActor(b.GameObjectId, b.EntityId, 0, 1, false, b.Position) : null,
            arena.Get, () => arena.Source.ToString());
    }
}
