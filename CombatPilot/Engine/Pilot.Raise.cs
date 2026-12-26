using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace CombatPilot.Engine;

/// <summary>Red Mage raising: <see cref="RdmRaise"/> with the game behind it.</summary>
public sealed unsafe partial class Pilot
{
    /// <summary>A member stays dead this long (s) first, so a healer's raise can land (as the healers' own rule does).</summary>
    private const double RaiseDelay = 3;
    private const float RaiseRange = 30;
    private const int NpcPartyMember = 9; // BattleNpcSubKind.NpcPartyMember (Trust / Duty Support)

    private readonly Dictionary<ulong, DateTime> diedAt = new(), raiseRefused = new();
    private DateTime lastCastSeen = DateTime.MinValue, swiftForRaise = DateTime.MinValue, raisePressed = DateTime.MinValue,
        nextRaiseBetween = DateTime.MinValue;

    /// <summary>Out of combat in a duty: whoever died in the fight still gets up.</summary>
    private bool RaiseBetweenPulls(IPlayerCharacter me)
    {
        if (Job?.RaiseName != "Verraise" || me.IsCasting || DateTime.UtcNow < nextRaiseBetween) return false;
        nextRaiseBetween = DateTime.UtcNow.AddMilliseconds(100);
        if (!Plugin.Condition[ConditionFlag.BoundByDuty] && !Plugin.Condition[ConditionFlag.BoundByDuty56]) return false;
        foreach (var f in new[] { ConditionFlag.Mounted, ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.OccupiedInCutSceneEvent,
                     ConditionFlag.WatchingCutscene, ConditionFlag.Occupied, ConditionFlag.OccupiedInEvent, ConditionFlag.Jumping })
            if (Plugin.Condition[f]) return false;
        var g = GameState.Read(Job);
        if (g.AnimationLock > 0.05) return false;
        var forGcd = g.GcdRemaining <= config.QueueWindow;
        return (forGcd || g.GcdRemaining >= Sim.OgcdLock + 0.05) && RaiseSlot(g, me, forGcd);
    }

    /// <summary>Someone to raise and this slot can do something about it: true when the slot is taken.</summary>
    private bool RaiseSlot(GameState g, IPlayerCharacter me, bool forGcd)
    {
        if (Job?.RaiseName != "Verraise" || Mode != PilotMode.Live || Paused || me.IsDead) return false;
        var now = DateTime.UtcNow;
        var dead = Dead(me);
        var am = ActionManager.Instance();
        if (dead == null || am == null || g.Mp < Job.RaiseMpCost) return false;
        // Just sent: the game hasn't started the cast yet.
        if ((now - raisePressed).TotalSeconds < 0.6) return forGcd;

        var swift = Job.ByName.TryGetValue("Swiftcast", out var sc) ? sc : null;
        var swiftReady = swift != null && (now - swiftForRaise).TotalSeconds > 1 &&
                         am->GetActionStatus(ActionType.Action, swift.Id, me.GameObjectId) == 0 &&
                         // Walking off with the body near the edge of reach: Swiftcast would run out first.
                         !(g.PlayerMoving && Away(me, dead) > RaiseRange - 7);
        var since = (now - (lastCastSeen > swiftForRaise ? lastCastSeen : swiftForRaise)).TotalSeconds;
        switch (RdmRaise.Next(g.Statuses.ContainsKey("Dualcast"), g.Statuses.ContainsKey("Swiftcast"), forGcd, g.GcdRemaining,
                    swiftReady, g.PlayerMoving, g.HasTarget, since))
        {
            case RaiseStep.Raise:
                if (am->UseAction(ActionType.Action, Job.RaiseId, dead.GameObjectId))
                {
                    raisePressed = now;
                    Log.Note($"Verraise on {dead.ClassJob.ValueNullable?.Abbreviation.ExtractText()}");
                    break;
                }
                // Pressed at the edge of the game's queue: again in a moment, and damage doesn't get the slot.
                var code = am->GetActionStatus(ActionType.Action, Job.RaiseId, dead.GameObjectId);
                if (code == 582 && g.GcdRemaining > 0.05) return true;
                // Out of sight or the like: leave that one a moment, so another body or damage gets the slot.
                raiseRefused[dead.GameObjectId] = now.AddSeconds(1);
                Log.Note($"Verraise refused (code {code})");
                return false;
            case RaiseStep.Swiftcast:
                if (!am->UseAction(ActionType.Action, swift!.Id, me.GameObjectId)) return false;
                swiftForRaise = now;
                Log.Note("Swiftcast for Verraise");
                break;
            case RaiseStep.Cure:
                if (Job.VercureId == 0 || !am->UseAction(ActionType.Action, Job.VercureId, me.GameObjectId)) return false;
                Log.Note("Vercure for Dualcast, to Verraise");
                break;
            case RaiseStep.Wait:
                return true;
            default:
                return false;
        }
        planning = null;
        stallSince = null;
        Status = "LIVE - raising";
        return true;
    }

    private static double Away(IPlayerCharacter me, IBattleChara c) =>
        System.Numerics.Vector3.Distance(c.Position, me.Position) - c.HitboxRadius;

    /// <summary>Who to raise: a healer, then a tank, then another raiser, then anyone; nearest first.</summary>
    private IBattleChara? Dead(IPlayerCharacter me)
    {
        var chars = Plugin.PartyList.Select(p => p.GameObject).OfType<IBattleChara>().ToList();
        // Trust and Duty Support: the NPCs aren't in the party list.
        if (chars.Count == 0)
            chars = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => (int)n.BattleNpcKind == NpcPartyMember).ToList<IBattleChara>();
        var now = DateTime.UtcNow;
        IBattleChara? best = null;
        var bestRank = (4, double.MaxValue);
        foreach (var c in chars)
        {
            if (c.GameObjectId == me.GameObjectId) continue;
            if (!c.IsDead && c.CurrentHp > 0) { diedAt.Remove(c.GameObjectId); continue; }
            diedAt.TryAdd(c.GameObjectId, now);
            if ((now - diedAt[c.GameObjectId]).TotalSeconds < RaiseDelay || Away(me, c) > RaiseRange) continue;
            if (raiseRefused.TryGetValue(c.GameObjectId, out var until) && now < until) continue;
            // A raise is already on its way.
            if (c.StatusList.Any(s => s.StatusId != 0 && s.GameData.ValueNullable?.Name.ExtractText() is "Raise" or "Resurrection" or "Revive")) continue;
            var job = c.ClassJob.ValueNullable;
            var rank = (job?.Role == 4 ? 0 : job?.Role == 1 ? 1 : job?.Abbreviation.ExtractText() is "RDM" or "SMN" ? 2 : 3, Away(me, c));
            if (rank.CompareTo(bestRank) < 0) (best, bestRank) = (c, rank);
        }
        return best;
    }
}
