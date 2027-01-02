using System;
using System.Linq;

namespace CombatPilot.Engine;

// Live rotation and opener timing, linked into the simulator for deterministic regression tests.
public static class RotationStallGate
{
    public static bool ShouldFallback(ref DateTime? stallSince, GameState g, bool hasSafeCandidate, bool intentionalHold, DateTime now)
    {
        // No legal fallback isn't an excuse to wait forever. Only a known intentional hold resets
        // the timer; the caller still must never press a candidate that failed its legality checks.
        if (!g.HasTarget || g.GcdRemaining > 0.05 || g.AnimationLock > 0.05 || intentionalHold) { stallSince = null; return false; }
        stallSince ??= now;
        return (now - stallSince.Value).TotalSeconds >= g.GcdLength * 2;
    }

    public static bool IntentionalHold(GameState g, Jobs.JobBinding job, PlannerSettings set, bool hasSafeCandidate,
        bool facingHeld, bool moverMoving, Func<uint, uint>? adjusted = null, Func<uint, ulong, uint>? actionStatus = null) =>
        !g.PlayerCanAct || !g.HasTarget || facingHeld || g.AnimationLock > 0.05 ||
        !(ReachableDamageGcd(g, job, set, moverMoving) ||
          (adjusted != null && actionStatus != null && NativeReadyDamageGcd(g, job, set, moverMoving, adjusted, actionStatus)));

    // Native-ready reach is evidence of a model discrepancy, not authority to bypass a modeled
    // requirement or spend a reserve. SafeCandidates below still controls every fallback press.
    public static bool NativeReadyDamageGcd(GameState g, Jobs.JobBinding job, PlannerSettings set, bool moverMoving,
        Func<uint, uint> adjusted, Func<uint, ulong, uint> actionStatus)
    {
        if (!g.PlayerCanAct || !g.HasTarget || g.GcdRemaining > 0.05 || g.AnimationLock > 0.05) return false;
        var sim = Sim.From(g); sim.MpFloor = set.MpFloor;
        return job.Actions.Any(a => a.IsGcd && a.Potency > 0 && !a.IsItem && a.Def.Sequence == null && !a.Def.PlanNever &&
            (a.Def.PlanUntil <= 0 || job.Level <= a.Def.PlanUntil) && !set.Held.Contains(a.Name) &&
            Planner.Reaches(a, g, set) && TankResourceReserve.CanSpend(g.Mp, sim.MpCostOf(a), set.MpFloor) &&
            !(sim.CastFor(a) is > 0 and var cast && (g.PlayerMoving || moverMoving ||
                (Planner.CastRoom(g) is { } room && cast - 0.5 > room))) &&
            adjusted(a.PressId) == a.Id && actionStatus(a.Id, g.TargetId) == 0);
    }

    public static bool ReachableDamageGcd(GameState g, Jobs.JobBinding job, PlannerSettings set, bool moverMoving)
    {
        var sim = Sim.From(g); sim.MpFloor = set.MpFloor;
        return job.Actions.Any(a => a.IsGcd && a.Potency > 0 && !a.Def.PlanNever &&
            (a.Def.PlanUntil <= 0 || job.Level <= a.Def.PlanUntil) && !set.Held.Contains(a.Name) &&
            Planner.Reaches(a, g, set) && sim.Ready(a) && sim.Allowed(a, job) &&
            !(sim.CastFor(a) is > 0 and var cast && (g.PlayerMoving || moverMoving ||
                (Planner.CastRoom(g) is { } room && cast - 0.5 > room))));
    }

    // Exact live SafeCandidates loop. The adapter injects only the native adjusted ID and status code.
    public static System.Collections.Generic.List<Jobs.BoundAction> SafeCandidates(GameState g, Jobs.JobBinding job,
        PlannerSettings set, bool holdBurst, int mpFloor, bool moverMoving, Func<uint, uint> adjusted,
        Func<uint, ulong, uint> actionStatus)
    {
        var list = new System.Collections.Generic.List<Jobs.BoundAction>();
        var sim = Sim.From(g); sim.MpFloor = mpFloor;
        foreach (var name in job.Def.SafeOrder)
        {
            if (!job.ByName.TryGetValue(name, out var a) || !a.IsGcd || a.Def.Sequence != null) continue;
            if (holdBurst && job.Def.Burst.Contains(a.Name)) continue;
            var id = adjusted(a.PressId);
            if (id != a.Id) continue;
            if (a.Def.PlanNever || (a.Def.PlanUntil > 0 && job.Level > a.Def.PlanUntil) || !Planner.Reaches(a, g, set) || !sim.Ready(a) || !sim.Allowed(a, job)) continue;
            if (actionStatus(id, g.TargetId) != 0 && g.GcdRemaining <= 0.05) continue;
            if (a.IsGcd && Sim.From(g).CastFor(a) is > 0 and var cast &&
                (g.PlayerMoving || moverMoving || (Planner.CastRoom(g) is { } room && cast - 0.5 > room))) continue;
            list.Add(a);
        }
        return list;
    }

    // Existing CheckStall decision after target/GCD guards and native candidate collection.
    public static StallDecision CheckReadyStall(ref DateTime? stallSince, GameState g, Jobs.JobBinding job,
        PlannerSettings set, bool hasSafeCandidate, bool facingHeld, bool moverMoving, bool safeMode, DateTime now,
        Func<uint, uint>? adjusted = null, Func<uint, ulong, uint>? actionStatus = null)
    {
        var intentional = IntentionalHold(g, job, set, hasSafeCandidate, facingHeld, moverMoving, adjusted, actionStatus);
        if (intentional) return StallDecision.ResetAll;
        var fallback = ShouldFallback(ref stallSince, g, hasSafeCandidate, intentional, now);
        return fallback || safeMode ? StallDecision.TrySafeMode : StallDecision.Wait;
    }

    public static bool ShouldWarn(DateTime? safeSince, GameState g, DateTime now, DateTime lastWarn) =>
        TimeoutAction(safeSince, g, now) == StallTimeoutAction.Warn && (now - lastWarn).TotalSeconds >= 15;

    public static bool ShouldRetry(bool allowPress, DateTime now, DateTime lastRetry) =>
        allowPress && (now - lastRetry).TotalSeconds >= 1;

    public static StallTimeoutAction TimeoutAction(DateTime? safeSince, GameState g, DateTime now) => SafeTimeout(safeSince, g, now) ? StallTimeoutAction.Warn : StallTimeoutAction.None;

    public static bool SafeTimeout(DateTime? safeSince, GameState g, DateTime now) =>
        g.HasTarget && safeSince is { } since && (now - since).TotalSeconds > g.GcdLength * 4 &&
        g.GcdRemaining <= 0.05 && g.AnimationLock <= 0.05;
}

public enum StallTimeoutAction { None, Warn, Pause }
public enum StallDecision { ResetAll, Wait, TrySafeMode }

public enum OpenerTargetAction { Continue, Hold, Stop }

public sealed class OpenerTargetGate
{
    private DateTime? missingSince;
    private bool sawCombat;
    /// <summary>Actual transient hold to subtract from the opener slot's age on reacquisition.</summary>
    public TimeSpan ResumedAfter { get; private set; }

    public void Reset() { missingSince = null; sawCombat = false; ResumedAfter = TimeSpan.Zero; }

    public OpenerTargetAction Check(bool active, bool inCombat, bool hasTarget, DateTime now, double gcdLength)
    {
        ResumedAfter = TimeSpan.Zero;
        if (!active) { Reset(); return OpenerTargetAction.Continue; }
        if (!inCombat)
        {
            if (sawCombat) { Reset(); return OpenerTargetAction.Stop; } // actual fight ended, not a countdown
            missingSince = null;
            return OpenerTargetAction.Continue;
        }
        sawCombat = true;
        var limit = TimeSpan.FromSeconds(Math.Clamp(gcdLength * 2, 3, 6));
        if (!hasTarget)
        {
            missingSince ??= now;
            if (now - missingSince.Value >= limit) { Reset(); return OpenerTargetAction.Stop; }
            return OpenerTargetAction.Hold;
        }
        if (missingSince is { } start)
        {
            missingSince = null;
            var elapsed = now - start;
            // Reacquisition after the grace window still falls back, even if no update occurred in between.
            if (elapsed >= limit) { Reset(); return OpenerTargetAction.Stop; }
            if (elapsed > TimeSpan.Zero) ResumedAfter = elapsed;
        }
        return OpenerTargetAction.Continue;
    }
}

public enum PlayerFrameCondition
{
    Mounted, BetweenAreas, BetweenAreas51, OccupiedInCutSceneEvent, WatchingCutscene,
    Occupied, OccupiedInEvent, Crafting, Gathering, Jumping
}

// Native inability, not ordinary movement: jumping is handled by the action-specific movement/cast and downtime guards.
// Native callers supply only the raw actor-alive observation and game-condition lookup.
public static class PlayerFrameGate
{
    public static void Dispatch<T>(bool available, Func<T?> prepare, Action observe, Action<T> afterObserve, Action inhibited)
        where T : struct
    {
        if (!available) { try { observe(); } finally { inhibited(); } return; }
        if (prepare() is not { } context) return;
        observe();
        afterObserve(context);
    }

    public static void DispatchSlots(bool managerAvailable, bool casting, Action proceed)
    {
        if (Slots(managerAvailable, casting)) proceed();
    }

    public static void DispatchActions(Func<bool> sequence, Func<bool> pendingPlan, Func<bool> prepareSlot,
        Func<bool> manual, Func<bool> raise, Func<bool> heal, Func<bool> opener, Action damage)
    {
        if (sequence() || pendingPlan() || !prepareSlot() || manual() || raise() || heal() || opener()) return;
        damage();
    }
    public static bool Live(bool live, bool paused) => live && !paused;
    public static bool Slots(bool managerAvailable, bool casting) => managerAvailable && !casting;
    public static bool Heal(bool hasKit, bool live, bool paused) => hasKit && Live(live, paused);
    public static bool Press(bool snapshotAvailable, Func<bool> currentAvailable) => snapshotAvailable && currentAvailable();
    public static bool Available(bool hasLivingPlayer, Func<PlayerFrameCondition, bool> condition) =>
        hasLivingPlayer && !new[] { PlayerFrameCondition.Mounted, PlayerFrameCondition.BetweenAreas,
            PlayerFrameCondition.BetweenAreas51, PlayerFrameCondition.OccupiedInCutSceneEvent,
            PlayerFrameCondition.WatchingCutscene, PlayerFrameCondition.Occupied,
            PlayerFrameCondition.OccupiedInEvent, PlayerFrameCondition.Crafting,
            PlayerFrameCondition.Gathering }.Any(condition);
}
