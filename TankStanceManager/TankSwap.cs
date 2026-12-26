using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace TankStanceManager;

/// <summary>
/// The other tank: taking over when they die, and the two tank swap buttons.
/// In an alliance raid the other tanks aren't in your party, so they are found among the players around
/// you, and count only if they were recently holding your target or a boss.
/// </summary>
public sealed unsafe partial class StanceController
{
    private const uint ProvokeId = 7533;
    private const uint ShirkId = 7537;
    private const float BossHpFactor = 8f;   // [Assumption] same rule as AggroAssist
    private static readonly TimeSpan HeldMemory = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RoleRestoreDelay = TimeSpan.FromSeconds(5);

    private enum Step { StanceOn, StanceOff, Provoke, Shirk }

    private readonly Dictionary<ulong, DateTime> lastHeld = new();
    private readonly Queue<Step> steps = new();
    private DateTime stepDeadline;
    private ulong provokeTarget;
    private ulong shirkTarget;
    private TankRole? roleBeforeSwap;
    private DateTime? outOfCombatSince;

    /// <summary>Stance is being held because the other tank died.</summary>
    public bool TakingOver { get; private set; }

    /// <summary>MT/OT picked by hand: that choice stands.</summary>
    public void SetRole(TankRole role)
    {
        Reset();
        config.Role = role;
        config.Save();
    }

    private void Reset()
    {
        steps.Clear();
        lastHeld.Clear();
        TakingOver = false;
        roleBeforeSwap = null;
        outOfCombatSince = null;
    }

    private static bool IsOtherTank(IPlayerCharacter pc, IPlayerCharacter me) =>
        pc.GameObjectId != me.GameObjectId && Stances.ContainsKey(pc.ClassJob.RowId);

    /// <summary>Visible tanks in your own party.</summary>
    private static List<IPlayerCharacter> PartyTanks(IPlayerCharacter me)
    {
        var tanks = new List<IPlayerCharacter>();
        foreach (var m in Plugin.PartyList)
            if (m.GameObject is IPlayerCharacter pc && IsOtherTank(pc, me)) tanks.Add(pc);
        return tanks;
    }

    private bool HeldRecently(IPlayerCharacter pc) =>
        lastHeld.TryGetValue(pc.GameObjectId, out var at) && DateTime.UtcNow - at <= HeldMemory;

    /// <summary>Note which tanks your target and any bosses are attacking.</summary>
    private void TrackHolders(IPlayerCharacter me)
    {
        var targetId = Plugin.TargetManager.Target?.GameObjectId;
        foreach (var n in Plugin.ObjectTable.OfType<IBattleNpc>())
        {
            if ((n.StatusFlags & StatusFlags.Hostile) == 0 || (n.StatusFlags & StatusFlags.InCombat) == 0) continue;
            if (n.GameObjectId != targetId && n.MaxHp < BossHpFactor * me.MaxHp) continue;
            if (n.TargetObjectId != 0) lastHeld[n.TargetObjectId] = DateTime.UtcNow;
        }
    }

    /// <summary>True while this is in charge of the stance.</summary>
    private bool TakeOver(IPlayerCharacter me, (uint ActionId, uint StatusId, string Name) stance)
    {
        if (!config.TakeOverOnTankDeath) { TakingOver = false; return false; }

        TrackHolders(me);
        var partyTanks = PartyTanks(me);
        var allTanks = InDuty()
            ? Plugin.ObjectTable.OfType<IPlayerCharacter>().Where(p => IsOtherTank(p, me)).ToList()
            : partyTanks;
        var down = partyTanks.Any(p => p.IsDead) || allTanks.Any(p => p.IsDead && HeldRecently(p));

        if (down) TakingOver = true;
        else if (TakingOver)
        {
            // Raised: hand back once a living tank is top of the enmity list again.
            var entries = ReadEnmity();
            if (entries != null && allTanks.Any(p => !p.IsDead && p.EntityId == entries[0].Id)) TakingOver = false;
        }
        if (!TakingOver) return false;

        if (StanceOn == false) TryToggle(stance, wantOn: true, "the other tank is down");
        else StatusText = "Taking over: stance on";
        return true;
    }

    /// <summary>Stance on, then Provoke your target.</summary>
    public void SwapToMe()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null || !Stances.ContainsKey(me.ClassJob.RowId)) { Say("Swap: not on a tank job"); return; }
        if (Plugin.TargetManager.Target is not IBattleNpc boss || (boss.StatusFlags & StatusFlags.Hostile) == 0)
        { Say("Swap to me: target the enemy first"); return; }

        provokeTarget = boss.GameObjectId;
        StartSwap(TankRole.MainTank, Step.StanceOn, Step.Provoke);
    }

    /// <summary>Shirk the other tank, then stance off.</summary>
    public void SwapToThem()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null || !Stances.ContainsKey(me.ClassJob.RowId)) { Say("Swap: not on a tank job"); return; }

        // Your party's tank; in an alliance raid, whoever holds your target, else the closest.
        var tanks = PartyTanks(me);
        if (tanks.Count == 0) tanks = Plugin.ObjectTable.OfType<IPlayerCharacter>().Where(p => IsOtherTank(p, me)).ToList();
        var holder = Plugin.TargetManager.Target?.TargetObjectId ?? 0;
        var them = tanks.Where(p => !p.IsDead)
            .OrderByDescending(p => p.GameObjectId == holder)
            .ThenBy(p => System.Numerics.Vector3.Distance(p.Position, me.Position))
            .FirstOrDefault();
        if (them == null) { Say("Swap to them: no other tank is up"); return; }

        shirkTarget = them.GameObjectId;
        StartSwap(TankRole.OffTank, Step.Shirk, Step.StanceOff);
    }

    private void StartSwap(TankRole role, params Step[] wanted)
    {
        // Remember the role to go back to when the fight ends (only for swaps made in a fight).
        if (Plugin.Condition[ConditionFlag.InCombat]) roleBeforeSwap ??= config.Role;
        else roleBeforeSwap = null;
        config.Role = role;
        config.Save();

        TakingOver = false;
        lastHeld.Clear();
        steps.Clear();
        foreach (var s in wanted) steps.Enqueue(s);
        stepDeadline = DateTime.UtcNow + StepTimeout;
    }

    /// <summary>Press the next part of a swap. True while one is under way.</summary>
    private bool RunSwap(IPlayerCharacter me, (uint ActionId, uint StatusId, string Name) stance)
    {
        if (steps.Count == 0) return false;
        if (me.IsDead) { steps.Clear(); return false; }

        var step = steps.Peek();
        StatusText = "Swapping";
        var done = step switch
        {
            Step.StanceOn => PressStance(stance, wantOn: true),
            Step.StanceOff => PressStance(stance, wantOn: false),
            Step.Provoke => PressOn(ProvokeId, provokeTarget),
            _ => PressOn(ShirkId, shirkTarget),
        };
        if (!done && DateTime.UtcNow < stepDeadline) return true;
        if (!done) Say($"Swap: {(step is Step.StanceOn or Step.StanceOff ? stance.Name : step.ToString())} wasn't usable, skipped");

        steps.Dequeue();
        stepDeadline = DateTime.UtcNow + StepTimeout;
        return true;
    }

    private bool PressStance((uint ActionId, uint StatusId, string Name) stance, bool wantOn)
    {
        if (StanceOn == wantOn) return true;
        // A press that hasn't shown up yet would be undone by a second one.
        if ((DateTime.UtcNow - lastToggle).TotalMilliseconds < 1000) return false;

        var am = ActionManager.Instance();
        if (am == null || am->AnimationLock > 0) return false;
        var actionId = am->GetAdjustedActionId(stance.ActionId);
        if (am->GetActionStatus(ActionType.Action, actionId) != 0 || !am->UseAction(ActionType.Action, actionId)) return false;

        lastToggle = DateTime.UtcNow;
        LastAction = $"{DateTime.Now:HH:mm:ss} {(wantOn ? "ON" : "OFF")} - tank swap";
        Say($"{stance.Name} {(wantOn ? "ON" : "OFF")} (tank swap)");
        return true;
    }

    private bool PressOn(uint actionId, ulong target)
    {
        var am = ActionManager.Instance();
        if (am == null || am->AnimationLock > 0) return false;
        if (am->GetActionStatus(ActionType.Action, actionId, target) != 0) return false; // cooldown, range, line of sight
        if (!am->UseAction(ActionType.Action, actionId, target)) return false;

        Say(actionId == ProvokeId ? "Provoke (tank swap)" : "Shirk (tank swap)");
        return true;
    }

    private void RestoreRoleAfterSwap(IPlayerCharacter me)
    {
        if (roleBeforeSwap is not { } role) return;
        // Being dead drops the combat flag too, so wait until you're up and it stays down.
        if (me.IsDead || Plugin.Condition[ConditionFlag.InCombat]) { outOfCombatSince = null; return; }
        outOfCombatSince ??= DateTime.UtcNow;
        if (DateTime.UtcNow - outOfCombatSince < RoleRestoreDelay) return;

        SetRole(role);
    }

    private void Say(string what)
    {
        if (config.ChatFeedback) Plugin.ChatGui.Print($"[TSM] {what}");
    }
}
