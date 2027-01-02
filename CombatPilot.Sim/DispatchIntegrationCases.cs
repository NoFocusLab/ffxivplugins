using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CombatPilot.Engine;
using CombatPilot.Jobs;

namespace CombatPilot.Sim;

/// <summary>Offline frame-boundary and watchdog integration probes. Native actor flags, adjusted
/// action IDs, range and action status codes are deterministic fixtures, not a game replay.
/// The live Tick continuation, slot/press gates and safe candidate scan are production seams;
/// downstream native actions are represented by recording callbacks (not game execution).</summary>
public static class DispatchIntegrationCases
{
    private sealed record FrameResult(int Observed, int Attempts, int Accepted, int Inhibited, string Action, string Trace);
    private sealed record StallResult(bool Safe, int Warnings, int Retries, bool Paused, int Candidates, int ModelRejected, double FirstSafeAt, double FirstRetryAt);
    private static readonly DateTime T0 = new(2027, 1, 1);
    private static JobBinding Job(string name) => Data.Bind(Data.Job(name), 100, out _);

    private static BoundAction RouteAction(string route, out JobBinding job)
    {
        job = Job(route == "heal" ? "WHM" : route == "mudra" ? "NIN" : "MNK");
        return route switch
        {
            "heal" => job.ByName["Tetragrammaton"],
            "opener" => job.ByName[job.Def.Openers.First().Steps.First().First()],
            "mudra" => job.ByName[job.ByName["Raiton"].Def.Sequence!.First()],
            _ => job.ByName["Leaping Opo"]
        };
    }

    private static GameState Reach(BoundAction action, bool inReach = true, bool moving = false, bool canAct = true)
    {
        var g = new GameState { InCombat = true, HasTarget = true, TargetId = 0x100, GcdLength = 2.5,
            GcdRemaining = 0, AnimationLock = 0, Mp = 10000, TargetTtk = 90, TargetRing = inReach ? 2 : 35,
            PlayerMoving = moving };
        if (inReach) g.InRange.Add(action.Id);
        if (inReach && action.IsAoe) g.HitTtks[action.Id] = new[] { 90.0 };
        g.PlayerCanAct = canAct;
        return g;
    }

    private static void Probe(Action<string, bool, string> check, string name, FrameResult got,
        bool observed, bool attempted, bool accepted) =>
        check(name, (got.Observed != 0) == observed && (got.Attempts != 0) == attempted && (got.Accepted != 0) == accepted,
            $"observe={got.Observed} attempt={got.Attempts} accepted={got.Accepted} inhibited={got.Inhibited} action={got.Action} trace={got.Trace}");

    private static FrameResult Frame(string route, bool jumping = false, bool dead = false, bool transition = false,
        bool paused = false, bool casting = false, bool preludeReady = true, bool slotReady = true, bool allRoutesReady = false)
    {
        var action = RouteAction(route, out var job);
        var flags = new HashSet<PlayerFrameCondition>();
        if (jumping) flags.Add(PlayerFrameCondition.Jumping);
        if (transition) flags.Add(PlayerFrameCondition.BetweenAreas);
        bool Availability() => PlayerFrameGate.Available(!dead, flags.Contains);
        var snapshotAvailable = Availability();
        // Raw native action status independently rejects death/transition. A jump is not native refusal.
        uint NativeStatus(uint id) => id == action.Id && !dead && !transition ? 0u : 1u;
        int observed = 0, attempted = 0, accepted = 0, inhibited = 0;
        var trace = new List<string>();
        void NativePress()
        {
            attempted++;
            if (NativeStatus(action.Id) == 0) accepted++;
        }
        bool Claims(string owner)
        {
            trace.Add(owner);
            if (route != owner && !allRoutesReady) return false;
            if (owner == "heal" && !PlayerFrameGate.Heal(job.Def.Heals != null, true, paused)) return false;
            if (owner != "damage" && owner != "heal" && !PlayerFrameGate.Live(true, paused)) return false;
            // A completed damage plan still consumes the frame even if Act cannot fly while paused.
            if (owner == "damage" && !PlayerFrameGate.Live(true, paused)) return true;
            if (owner is "heal" or "mudra") NativePress(); // their native paths do not use generic Pilot.Press
            else if (PlayerFrameGate.Press(snapshotAvailable, Availability)) NativePress();
            return true;
        }
        // Dispatch itself owns the observer call, the slot continuation and the exact live branch
        // priority. Fixtures only provide raw observations and route callbacks at native boundaries.
        PlayerFrameGate.Dispatch<(bool InCombat, bool Following)>(snapshotAvailable,
            () => { trace.Add("prelude"); return preludeReady ? (true, false) : null; },
            () => { trace.Add("observe"); observed++; },
            _ => PlayerFrameGate.DispatchSlots(true, casting, () =>
                PlayerFrameGate.DispatchActions(
                    () => Claims("mudra"),
                    () => Claims("damage"),
                    () => { trace.Add("prepare-slot"); return slotReady; },
                    () => Claims("manual"),
                    () => { trace.Add("raise"); return false; },
                    () => Claims("heal"),
                    () => Claims("opener"),
                    () => trace.Add("schedule-damage"))),
            () => { trace.Add("inhibited"); inhibited++; });
        return new FrameResult(observed, attempted, accepted, inhibited, action.Name, string.Join(">", trace));
    }

    private static StallResult Stall(JobBinding job, BoundAction action, GameState g, PlannerSettings set,
        uint nativeStatus = 0, bool manualPaused = false, Action<int, GameState>? refresh = null)
    {
        uint Adjust(uint pressId) => pressId == action.PressId ? action.Id : pressId;
        uint Status(uint id, ulong target) => id == action.Id && target == g.TargetId ? nativeStatus : 1u;
        var candidates = RotationStallGate.SafeCandidates(g, job, set, false, set.MpFloor, false, Adjust, Status);
        var modelRejected = Engine.Sim.From(g).Allowed(action, job) ? 0 : 1;
        DateTime? stallSince = null, safeSince = null;
        var lastWarn = DateTime.MinValue;
        var lastRetry = DateTime.MinValue;
        bool safeMode = false, everSafe = false;
        int warnings = 0, retries = 0;
        double firstSafeAt = -1, firstRetryAt = -1;
        for (int frame = 0; frame <= 80; frame++)
        {
            var now = T0.AddSeconds(frame * 0.25);
            refresh?.Invoke(frame, g);
            // The live path rescans from the freshest native/model snapshot each frame.
            candidates = RotationStallGate.SafeCandidates(g, job, set, false, set.MpFloor, false, Adjust, Status);
            // Act's live gate prevents all CheckStall calls while user-paused.
            if (!PlayerFrameGate.Live(true, manualPaused)) continue;
            if (!g.HasTarget || g.GcdRemaining > 0.05) { stallSince = null; continue; }
            var step = RotationStallGate.CheckReadyStall(ref stallSince, g, job, set, candidates.Count > 0, false, false, safeMode, now, Adjust, Status);
            if (step == StallDecision.ResetAll) { stallSince = safeSince = null; safeMode = false; continue; }
            if (step != StallDecision.TrySafeMode) continue;
            // SafePress rechecks intentional holds before entering safe mode, then uses the same
            // production warning and retry predicates. Native press is recorded as refused/no progress.
            if (RotationStallGate.IntentionalHold(g, job, set, candidates.Count > 0, false, false, Adjust, Status)) continue;
            if (!safeMode) { safeMode = true; safeSince = now; everSafe = true; if (firstSafeAt < 0) firstSafeAt = (now - T0).TotalSeconds; }
            if (RotationStallGate.ShouldWarn(safeSince, g, now, lastWarn)) { lastWarn = now; warnings++; }
            if (RotationStallGate.ShouldRetry(true, now, lastRetry) && candidates.FirstOrDefault() is not null)
            { lastRetry = now; retries++; if (firstRetryAt < 0) firstRetryAt = (now - T0).TotalSeconds; }
        }
        return new StallResult(everSafe, warnings, retries, manualPaused, candidates.Count, modelRejected, firstSafeAt, firstRetryAt);
    }

    public static bool Run(TextWriter o)
    {
        int fails = 0;
        void Check(string name, bool ok, string got)
        { o.WriteLine($"  {(ok ? "ok  " : "FAIL")} dispatch case: {name} ({got})"); if (!ok) fails++; }
        foreach (var route in new[] { "damage", "heal", "manual", "opener", "mudra" })
        {
            Probe(Check, $"normal {route} reaches shipped action", Frame(route), true, true, true);
            Probe(Check, $"jump {route} still reaches native instant/sequence action", Frame(route, jumping: true), true, true, true);
        }
        Probe(Check, "dead actor: observation continues, no native press", Frame("damage", dead: true), true, false, false);
        Probe(Check, "area transition: observation continues, no native press", Frame("damage", transition: true), true, false, false);
        Probe(Check, "actual animation/cast hold retains observation", Frame("damage", casting: true), true, false, false);
        Probe(Check, "manual pause retains observation and prevents press", Frame("manual", paused: true), true, false, false);
        var staleAvailable = PlayerFrameGate.Available(true, _ => false);
        Check("fresh jump after frame snapshot cannot veto native-approved instant press",
            PlayerFrameGate.Press(staleAvailable, () => PlayerFrameGate.Available(true, f => f == PlayerFrameCondition.Jumping)), "actual press boundary");
        Check("fresh death after frame snapshot blocks stale press",
            !PlayerFrameGate.Press(staleAvailable, () => PlayerFrameGate.Available(false, _ => false)), "actual press boundary");
        Check("fresh area transition after frame snapshot blocks stale press",
            !PlayerFrameGate.Press(staleAvailable, () => PlayerFrameGate.Available(true, f => f == PlayerFrameCondition.BetweenAreas)), "actual press boundary");

        var precedence = Frame("mudra", allRoutesReady: true);
        Check("production sequence route owns slot before completed damage or any other route",
            precedence.Accepted == 1 && precedence.Trace == "prelude>observe>mudra", precedence.ToString());
        var manualOrder = Frame("manual");
        Check("production manual route owns slot ahead of raise/heal/opener",
            manualOrder.Accepted == 1 && manualOrder.Trace == "prelude>observe>mudra>damage>prepare-slot>manual", manualOrder.ToString());
        var healOrder = Frame("heal");
        Check("production heal route follows manual and raise and precedes opener",
            healOrder.Accepted == 1 && healOrder.Trace == "prelude>observe>mudra>damage>prepare-slot>manual>raise>heal", healOrder.ToString());
        var endedPrelude = Frame("damage", preludeReady: false);
        Check("production prelude short-circuit prevents observer and route calls",
            endedPrelude.Trace == "prelude" && endedPrelude.Observed == 0 && endedPrelude.Attempts == 0, endedPrelude.ToString());
        var unavailableSlot = Frame("heal", slotReady: false);
        Check("production slot preparation hold occurs after observation and before manual/heal",
            unavailableSlot.Trace == "prelude>observe>mudra>damage>prepare-slot" && unavailableSlot.Observed == 1 && unavailableSlot.Attempts == 0, unavailableSlot.ToString());

        var blm = Job("BLM");
        var xeno = blm.ByName["Xenoglossy"];
        var modelMismatch = Reach(xeno);
        var set = new PlannerSettings { NoPull = true };
        var mismatch = Stall(blm, xeno, modelMismatch, set);
        Check("native-approved reachable Xenoglossy, stale missing Polyglot model must diagnose rather than suppress",
            mismatch.ModelRejected == 1 && mismatch.Safe && mismatch.Warnings > 0 && !mismatch.Paused, mismatch.ToString());
        Check("native-only model disagreement diagnoses but cannot bypass model legality for fallback press",
            mismatch.Safe && mismatch.Retries == 0 && mismatch.Candidates == 0, mismatch.ToString());
        var nativeRejectedMismatch = Stall(blm, xeno, Reach(xeno), set, nativeStatus: 1);
        Check("neither modeled legal nor native-approved reachable action is a genuine intentional hold",
            !nativeRejectedMismatch.Safe && nativeRejectedMismatch.Retries == 0, nativeRejectedMismatch.ToString());
        var recovered = Stall(blm, xeno, Reach(xeno), set, refresh: (frame, snapshot) =>
        {
            if (frame >= 28) snapshot.Statuses["Polyglot"] = (30, 1); // game/model snapshots agree at seven seconds
        });
        Check("model disagreement starts bounded diagnostic at two GCDs; retry starts only once model legality returns",
            recovered.Safe && recovered.FirstSafeAt == 5 && recovered.FirstRetryAt == 7 &&
            recovered.Retries > 0 && !recovered.Paused, recovered.ToString());
        var modeled = Reach(xeno); modeled.Statuses["Polyglot"] = (30, 1);
        var retry = Stall(blm, xeno, modeled, set);
        Check("native and model legal GCD with no observed progress retries and warns without auto-pause",
            retry.ModelRejected == 0 && retry.Candidates > 0 && retry.Safe && retry.Retries > 0 && retry.Retries <= 16 && retry.Warnings > 0 && !retry.Paused, retry.ToString());
        var refusal = Stall(blm, xeno, modeled, set, nativeStatus: 1);
        Check("model legal but native actual refusal does not cause unsafe fallback press",
            refusal.Safe && refusal.Warnings > 0 && refusal.Retries == 0 && !refusal.Paused, refusal.ToString());
        var deadG = Reach(xeno, canAct: false); deadG.Statuses["Polyglot"] = (30, 1);
        var dead = Stall(blm, xeno, deadG, set, nativeStatus: 1);
        Check("dead retains target but no watchdog diagnostic or retry", !dead.Safe && dead.Retries == 0 && !dead.Paused, dead.ToString());
        var farG = Reach(xeno, inReach: false); farG.Statuses["Polyglot"] = (30, 1);
        var far = Stall(blm, xeno, farG, set, nativeStatus: 1);
        Check("native physical out-of-range holds quietly", !far.Safe && far.Retries == 0 && !far.Paused, far.ToString());
        var fire = blm.ByName["Fire IV"]; var movingG = Reach(fire, moving: true);
        movingG.Statuses["Astral Fire"] = (30, 3);
        var moving = Stall(blm, fire, movingG, set);
        Check("moving with only a cast GCD does not watchdog or attempt it", !moving.Safe && moving.Retries == 0 && !moving.Paused, moving.ToString());
        var nin = Job("NIN"); var phantom = nin.ByName["Phantom Kamaitachi"]; var pullG = Reach(phantom);
        pullG.Statuses["Phantom Kamaitachi Ready"] = (30, 1); pullG.WouldPull.Add(phantom.Id);
        var noPull = Stall(nin, phantom, pullG, set);
        Check("NoPull disallows native-approved AoE and holds quietly", !noPull.Safe && noPull.Retries == 0 && noPull.Candidates == 0 && !noPull.Paused, noPull.ToString());
        var paused = Stall(blm, xeno, modeled, set, manualPaused: true);
        Check("manual pause never starts watchdog; existing pause preserved", !paused.Safe && paused.Retries == 0 && paused.Paused, paused.ToString());
        return fails > 0;
    }
}
