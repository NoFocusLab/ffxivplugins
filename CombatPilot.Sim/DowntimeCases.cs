using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CombatPilot.Engine;

namespace CombatPilot.Sim;

/// <summary>Holding cooldowns and counting DoT ticks around boss downtime (part of <c>check</c>).</summary>
public static class DowntimeCases
{
    public static bool Run(TextWriter o)
    {
        var fails = 0;
        void Ok(string name, bool ok, string got = "")
        {
            o.WriteLine($"  {(ok ? "ok  " : "FAIL")} downtime case: {name}{(ok ? "" : $" (got: {got})")}");
            if (!ok) fails++;
        }

        var war = Data.Bind(Data.Job("WAR"), 100, out _);
        var release = war.ByName["Inner Release"];
        void Hold(string name, bool want, double from, double until, double recast = 60, int charges = 1, double dead = double.PositiveInfinity)
        {
            var s = Engine.Sim.From(new GameState
            {
                Cooldowns = new() { [release.CooldownGroup] = new CdState { MaxCharges = charges, Charges = charges, RecastPerCharge = recast } },
                Downtime = from < 0 ? new() : new() { (from, until) },
            });
            var got = Planner.HeldForReturn(s, release, war, dead);
            Ok(name, got == want, got ? "held" : "pressed");
        }
        Hold("no downtime known", false, -1, 0);
        Hold("boss stays long enough", false, 20, 40);
        Hold("boss about to leave, back long before the recast", true, 3, 13);
        Hold("banked charges wait for the boss", true, 3, 13, charges: 2);
        Hold("the boss dies before it would leave", false, 6, 16, dead: 5);
        Hold("the boss leaves before it dies", true, 3, 13, dead: 8);
        Hold("boss gone", true, 0, 20);
        Hold("boss about to return", false, 0, 1);
        Hold("long phase change: it's back by then anyway", false, 4, 80);

        // A damage buff with nothing to collect one GCD at a time: only long, single-charge ones wait.
        var gnb = Data.Bind(Data.Job("GNB"), 100, out _);
        var mercy = gnb.ByName["No Mercy"];
        void Buff(string name, bool want, double recast = 60, int charges = 1)
        {
            var s = Engine.Sim.From(new GameState
            {
                Cooldowns = new() { [mercy.CooldownGroup] = new CdState { MaxCharges = charges, Charges = charges, RecastPerCharge = recast } },
                Downtime = new() { (3, 23) },
            });
            var got = Planner.HeldForReturn(s, mercy, gnb);
            Ok(name, got == want, got ? "held" : "pressed");
        }
        Buff("a long buff waits out a phase change", true);
        Buff("a short cooldown's buff doesn't", false, recast: 30);
        Buff("a charged buff doesn't", false, charges: 2);

        // Manafication's stacked buff: half of its six GCDs landing is enough, since the rest of what it gives waits.
        var rdm = Data.Bind(Data.Job("RDM"), 100, out _);
        var mana = rdm.ByName["Manafication"];
        void Stacked(string name, bool want, double leaves)
        {
            var s = Engine.Sim.From(new GameState
            {
                Cooldowns = new() { [mana.CooldownGroup] = new CdState { MaxCharges = 1, Charges = 1, RecastPerCharge = 110 } },
                Downtime = new() { (leaves, leaves + 40) },
            });
            var got = Planner.HeldForReturn(s, mana, rdm);
            Ok(name, got == want, got ? "held" : "pressed");
        }
        Stacked("Manafication with most of its GCDs on the boss", false, 10);
        Stacked("Manafication just before the boss leaves", true, 1);

        // A DoT's ticks under downtime don't count.
        var whm = Data.Bind(Data.Job("WHM"), 100, out _);
        var dia = whm.ByName["Dia"];
        double Gain(params (double, double)[] down)
        {
            var s = Engine.Sim.From(new GameState { Downtime = down.ToList() });
            return s.DotGain(dia, whm, Engine.Sim.NoDeath);
        }
        var full = Gain();
        var clipped = Gain((15, 100));
        Ok("Dia before a phase change counts only the ticks that land", full > 0 && Math.Abs(clipped - full / 2) < 0.01, $"{clipped:0} of {full:0}");

        BossWindows(Ok);
        LiveRecovery(Ok);
        ReviewRecovery(Ok);
        FollowupRecovery(Ok);

        return fails > 0;
    }

    private static void LiveRecovery(Action<string, bool, string> ok)
    {
        ok("live damageability rejects invulnerable target", !BossDowntime.Damageable(true, true, true), "attackable");
        ok("live damageability rejects dead/untargetable targets", !BossDowntime.Damageable(false, true, false) && !BossDowntime.Damageable(true, false, false), "attackable");
        ok("return or vulnerable add is immediately damageable", BossDowntime.Damageable(true, true, false), "held");
        var job = Data.Bind(Data.Job("SAM"), 100, out _);
        var tenka = job.ByName["Tenka Goken"];
        // Only the two-Sen area cast is in reach. Its three-target preference must not stall a
        // legal attack after an invulnerability phase with no other available damage GCD.
        var g = new GameState { HasTarget = false, TargetTtk = 90, TargetRing = 2, InCombat = true, Mp = 10000 };
        g.Statuses["Getsu"] = (999, 1); g.Statuses["Ka"] = (999, 1);
        g.InRange.Add(tenka.Id); g.HitTtks[tenka.Id] = new[] { 90.0 };
        var set = new PlannerSettings { HorizonGcds = 2, BeamWidth = 8, StaticRules = true, NoPull = true };
        var hold = Planner.Decide(g, job, set, true);
        ok("no target is deliberate hold, not planner error", hold.Action == null && hold.Error == null, hold.Label);
        g.HasTarget = true;
        var resumed = Planner.Decide(g, job, set, true);
        ok("resume with only optimization-rejected legal damage GCD", resumed.Action?.Name == tenka.Name && resumed.Error == null, resumed.Label + " " + resumed.Error);
        g.WouldPull.Add(tenka.Id);
        ok("recovery preserves NoPull", Planner.Decide(g, job, set, true).Action == null, "pressed");
        g.WouldPull.Clear(); g.UnsafeDash.Add(tenka.Id);
        ok("recovery preserves safety rejection", Planner.Decide(g, job, set, true).Action == null, "pressed");
        g.UnsafeDash.Clear(); g.PlayerMoving = true;
        ok("recovery cannot cast while moving", Planner.Decide(g, job, set, true).Action == null, "pressed");
        g.PlayerMoving = false; g.Statuses.Clear();
        ok("recovery cannot bypass expired Sen requirement", Planner.Decide(g, job, set, true).Action == null, "pressed");
    }

    private static void ReviewRecovery(Action<string, bool, string> ok)
    {
        var t0 = new DateTime(2027, 1, 1);
        var g = new GameState { HasTarget = true, InCombat = true, GcdLength = 2.5, GcdRemaining = 0 };
        DateTime? stalled = null, safe = null;
        for (var t = 0; t <= 16; t++)
            if (RotationStallGate.ShouldFallback(ref stalled, g, false, false, t0.AddSeconds(t))) safe ??= t0.AddSeconds(t);
        ok("review: unexplained empty safe list reaches bounded diagnostic", RotationStallGate.SafeTimeout(safe, g, t0.AddSeconds(16)), "never alerted");
        stalled = safe = null;
        for (var t = 0; t <= 16; t++)
            if (RotationStallGate.ShouldFallback(ref stalled, g, false, true, t0.AddSeconds(t))) safe ??= t0.AddSeconds(t);
        ok("review: intentional movement hold does not start watchdog", stalled == null && safe == null, "timed out");
        g.PlayerMoving = true;
        ok("review: actual moving without legal fallback is intentional", RotationStallGate.IntentionalHold(g, Data.Bind(Data.Job("MNK"), 100, out _), new PlannerSettings(), false, false, false), "not intentional");
        g.InRange.Add(Data.Bind(Data.Job("MNK"), 100, out _).ByName["Leaping Opo"].Id);
        ok("review: moving with a legal instant action is not unexplained hold", !RotationStallGate.IntentionalHold(g, Data.Bind(Data.Job("MNK"), 100, out _), new PlannerSettings(), true, false, false), "masked stall");
        g.InRange.Clear();
        g.PlayerMoving = false; g.SafeHere = false; g.CastLeeway = 0.2;
        ok("review: actual imminent mechanic is an intentional hold", RotationStallGate.IntentionalHold(g, Data.Bind(Data.Job("MNK"), 100, out _), new PlannerSettings(), false, false, false), "not intentional");
        g.SafeHere = null; g.CastLeeway = null;
        ok("review: gaze hold is intentional even with a candidate", RotationStallGate.IntentionalHold(g, Data.Bind(Data.Job("MNK"), 100, out _), new PlannerSettings(), true, true, false), "not intentional");
        stalled = safe = null;
        for (var t = 0; t <= 16; t++)
            if (RotationStallGate.ShouldFallback(ref stalled, g, true, false, t0.AddSeconds(t))) safe ??= t0.AddSeconds(t);
        ok("review: ordinary stall with safe candidate still times out", RotationStallGate.SafeTimeout(safe, g, t0.AddSeconds(16)), "not alerted");
        g.HasTarget = false;
        // The live caller explicitly resets its safe-mode watchdog on no damageable target.
        stalled = null;
        ok("review: no damageable target never starts fallback", !RotationStallGate.ShouldFallback(ref stalled, g, false, true, t0.AddSeconds(20)) && stalled == null, "fallback");

        var opener = new OpenerTargetGate();
        ok("review: transient target loss holds the same opener step", opener.Check(true, true, false, t0, 2.5) == OpenerTargetAction.Hold, "stopped instead");
        ok("review: target reacquired promptly resumes opener", opener.Check(true, true, true, t0.AddSeconds(0.3), 2.5) == OpenerTargetAction.Continue, "did not resume");
        ok("review: resumed opener receives the exact held time to preserve slot age", Math.Abs(opener.ResumedAfter.TotalSeconds - 0.3) < 0.001, $"{opener.ResumedAfter}");
        opener.Check(true, true, false, t0.AddSeconds(3), 2.5);
        ok("review: long target loss hands opener back", opener.Check(true, true, false, t0.AddSeconds(10), 2.5) == OpenerTargetAction.Stop, "never stopped");
        ok("review: explicit cancellation cannot be revived", opener.Check(false, true, true, t0.AddSeconds(11), 2.5) == OpenerTargetAction.Continue, "revived");
        ok("review: countdown outside combat is not target-loss cancelled", opener.Check(true, false, false, t0.AddSeconds(12), 2.5) == OpenerTargetAction.Continue, "cancelled countdown");
        opener.Check(true, true, true, t0.AddSeconds(13), 2.5);
        ok("review: actual end of a started fight cancels opener", opener.Check(true, false, false, t0.AddSeconds(14), 2.5) == OpenerTargetAction.Stop, "continued after fight");
        opener.Reset(); opener.Check(true, true, false, t0.AddSeconds(15), 2.5);
        ok("review: target returning only after grace still hands back", opener.Check(true, true, true, t0.AddSeconds(21), 2.5) == OpenerTargetAction.Stop, "stale step resumed");
        opener.Reset();
        ok("review: explicitly restarted opener has fresh target grace", opener.Check(true, true, false, t0.AddSeconds(22), 2.5) == OpenerTargetAction.Hold, "stale timeout");
    }

    private static void FollowupRecovery(Action<string, bool, string> ok)
    {
        var t0 = new DateTime(2027, 1, 1);
        var mnk = Data.Bind(Data.Job("MNK"), 100, out _);
        var brd = Data.Bind(Data.Job("BRD"), 100, out _);
        var set = new PlannerSettings { NoPull = true };
        var g = new GameState { HasTarget = true, InCombat = true, GcdLength = 2.5, TargetRing = 12, Mp = 10000 };
        // InRange may contain self-only actions, but no reachable actual damaging Monk GCD.
        foreach (var a in mnk.Actions.Where(a => a.Potency == 0)) g.InRange.Add(a.Id);
        bool Held(GameState gs, CombatPilot.Jobs.JobBinding j) => RotationStallGate.IntentionalHold(gs, j, set, false, false, false);
        StallTimeoutAction Outcome(GameState gs, CombatPilot.Jobs.JobBinding j)
        {
            DateTime? stall = null, safe = null;
            for (var t = 0; t <= 20; t++)
            {
                var held = Held(gs, j);
                if (held) { stall = safe = null; continue; }
                if (RotationStallGate.ShouldFallback(ref stall, gs, false, held, t0.AddSeconds(t))) safe ??= t0.AddSeconds(t);
            }
            return RotationStallGate.TimeoutAction(safe, gs, t0.AddSeconds(20));
        }
        ok("followup: Monk 12y with only self actions in range is intentional for 20s", Outcome(g, mnk) == StallTimeoutAction.None, "false stall/pause");
        g.TargetRing = 2; var monkHit = mnk.ByName["Leaping Opo"]; g.InRange.Add(monkHit.Id);
        g.PlayerCanAct = false;
        ok("followup: dead player with retained in-range target does not stall for 20s", Outcome(g, mnk) == StallTimeoutAction.None, "false stall/pause");
        g.PlayerCanAct = true;
        ok("followup: revived reachable Monk resumes without intentional hold", !Held(g, mnk), "still held");
        g.TargetRing = 12; g.InRange.Clear(); var ranged = brd.ByName["Burst Shot"]; g.InRange.Add(ranged.Id);
        ok("followup: ranged Bard at 12y has actual reachable GCD", !Held(g, brd), "range falsely held");
        ok("followup: genuine eligible but refused GCD warns and retries instead of permanent pause", Outcome(g, brd) == StallTimeoutAction.Warn, "permanent pause");
    }

    private static void BossWindows(Action<string, bool, string> ok)
    {
        var mit = new List<(double From, double Until)> { (50, 60) };
        void Pick(string name, double leaves, double returns, params (double, double)[] want) => PickAt(name, false, leaves, returns, want);
        void PickAt(string name, bool here, double leaves, double returns, params (double, double)[] want)
        {
            var got = BossDowntime.Pick(leaves, returns, mit, here);
            ok(name, got.Count == want.Length && got.Zip(want).All(p => p.First == p.Second), string.Join(" ", got));
        }
        Pick("BossMod knows nothing: Mit Planner's", float.MaxValue, float.MaxValue, (50, 60));
        Pick("BossMod: leaves and returns", 10, 25, (10, 25));
        Pick("BossMod: away now", float.MaxValue, 8, (0, 8));
        Pick("BossMod: away now, leaves again", 40, 8, (0, 8), (40, 70));
        Pick("BossMod: no return named", 10, float.MaxValue, (10, 40));
        PickAt("BossMod names only a return, but there's a target", true, float.MaxValue, 40, (50, 60));
        PickAt("target there, a later window still counts", true, 40, 8, (40, 70));
        PickAt("the boss is a little late to leave", true, -2, 10, (1, 13));
        PickAt("the boss is long overdue to leave: released", true, -20, float.MaxValue, (50, 60));
        PickAt("long overdue, with a return named", true, -20, 5, (50, 60));
        mit = new() { (-20, 30), (-2, 12), (60, 70) };
        PickAt("Mit Planner says away, but there's a target", true, float.MaxValue, float.MaxValue, (1, 12), (60, 70));
        Pick("Mit Planner says away, no target", float.MaxValue, float.MaxValue, (-20, 30), (-2, 12), (60, 70));
    }
}
