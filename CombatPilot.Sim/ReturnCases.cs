using System;
using System.IO;
using System.Linq;
using System.Numerics;
using CombatPilot.Engine;
using CombatPilot.Jobs;

namespace CombatPilot.Sim;

/// <summary>When "dash back" dashes and when it waits (part of <c>check</c>).</summary>
public static class ReturnCases
{
    public static bool Run(TextWriter o)
    {
        var fails = 0;
        void Is(string name, object? got, object? want)
        {
            var ok = Equals(got, want);
            o.WriteLine($"  {(ok ? "ok  " : "FAIL")} dash back case: {name}{(ok ? "" : $" (got: {got ?? "go"})")}");
            if (!ok) fails++;
        }
        JobBinding Bind(string job, int level = 100) => Data.Bind(Data.Job(job), level, out _);
        GameState State(JobBinding job, double ring = 14, int charges = 1)
        {
            var g = new GameState { HasTarget = true, InCombat = true, TargetEngaged = true, TargetRing = ring };
            if (job.Def.Travel is { } t && job.ByName.TryGetValue(t.Action, out var a))
            {
                g.InRange.Add(a.Id);
                g.Cooldowns[a.CooldownGroup] = new CdState { Charges = charges, MaxCharges = 2, RecastPerCharge = 30, NextChargeIn = 20 };
            }
            return g;
        }
        var fine = new ReturnCheck(Melee: true, Toward: 6, DangerKnown: true, PathSafe: true, MechanicAway: false, KnockIn: null);

        // Every job with a dash to its target has one to use, down to the last charge.
        foreach (var name in new[] { "WAR", "PLD", "DRK", "GNB", "DRG", "MNK", "SAM", "VPR", "RDM", "BST" })
        {
            var b = Bind(name);
            var g = State(b);
            g.Gauge = 10;
            Is($"{name} dashes with {b.Def.Travel?.Action}", ReturnDash.Ready(b, g)?.Name ?? "none", b.Def.Travel?.Action);
        }
        var war = Bind("WAR");
        Is("no charge left", ReturnDash.Ready(war, State(war, charges: 0)), null);
        Is("not learned yet", ReturnDash.Ready(Bind("WAR", 50), State(Bind("WAR", 50))), null);
        var far = State(war, 30);
        far.InRange.Clear();
        Is("too far for the dash", ReturnDash.Ready(war, far), null);
        var sam = Bind("SAM");
        Is("Samurai without the Kenki", ReturnDash.Ready(sam, State(sam)), null);

        Is("walking back, path clear", ReturnDash.Hold(war, State(war), fine), null);
        Is("a few steps out", ReturnDash.Hold(war, State(war, 4), fine), "close enough to walk");
        Is("standing out there", ReturnDash.Hold(war, State(war), fine with { Toward = 0 }), "not walking back to the target");
        Is("walking away", ReturnDash.Hold(war, State(war), fine with { Toward = -6 }), "not walking back to the target");
        Is("through an AoE", ReturnDash.Hold(war, State(war), fine with { PathSafe = false }), "AoE or no floor on the way");
        Is("no BossMod", ReturnDash.Hold(war, State(war), fine with { DangerKnown = false }), "BossMod isn't loaded, AoEs unknown");
        Is("a mechanic elsewhere", ReturnDash.Hold(war, State(war), fine with { MechanicAway = true }), "a mechanic wants you elsewhere");
        Is("knockback in 2 s", ReturnDash.Hold(war, State(war), fine with { KnockIn = 2 }), "knockback coming");
        Is("knockback in 8 s", ReturnDash.Hold(war, State(war), fine with { KnockIn = 8 }), null);
        var idle = State(war);
        idle.TargetEngaged = false;
        Is("never pulls", ReturnDash.Hold(war, idle, fine), "no target in the fight");

        var rdm = Bind("RDM");
        var cast = State(rdm);
        Is("Red Mage while casting", ReturnDash.Hold(rdm, cast, fine with { Melee = false }), "not in a melee combo");
        cast.Combo = "Enchanted Riposte";
        cast.ComboRemaining = 20;
        Is("Red Mage in the melee combo", ReturnDash.Hold(rdm, cast, fine with { Melee = false }), null);
        cast.Combo = "Verflare";
        cast = State(rdm);
        Is("Red Mage without mana stays at range", ReturnDash.StepIn(rdm, cast), false);
        cast.Statuses["Black Mana"] = (999, 58);
        cast.Statuses["White Mana"] = (999, 46);
        Is("...at 58/46 too", ReturnDash.StepIn(rdm, cast), false);
        cast.Statuses["White Mana"] = (999, 52);
        Is("...at 58/52 it walks in", ReturnDash.StepIn(rdm, cast), true);
        cast.Statuses["Black Mana"] = cast.Statuses["White Mana"] = (999, 30);
        cast.Combo = "Enchanted Riposte";
        cast.ComboRemaining = 20;
        Is("...and stays in for Zwerchhau", ReturnDash.StepIn(rdm, cast), true);
        cast.Combo = "Verflare";
        Is("...not for Scorch", ReturnDash.StepIn(rdm, cast), false);
        Is("Warrior needs no such rule", ReturnDash.StepIn(war, State(war)), false);
        Is("Red Mage before Scorch", ReturnDash.Hold(rdm, cast, fine with { Melee = false }), "not in a melee combo");

        var vpr = Bind("VPR");
        Is("before Writhing Snap", ReturnDash.BeforeGcd(vpr.ByName["Writhing Snap"], State(vpr)), true);
        Is("after Uncoiled Fury", ReturnDash.BeforeGcd(vpr.ByName["Uncoiled Fury"], State(vpr)), false);
        Is("nothing in reach", ReturnDash.BeforeGcd(null, State(vpr)), true);
        var pld = Bind("PLD");
        var might = State(pld);
        might.Statuses["Divine Might"] = (20, 1);
        Is("after an instant Holy Spirit", ReturnDash.BeforeGcd(pld.ByName["Holy Spirit"], might), false);

        // Speed toward a boss 20 y north, 60 frames a second.
        double Speed(Vector3 perSecond, double seconds = 0.5)
        {
            var r = new ReturnDash();
            for (var t = 0.0; t < seconds; t += 1 / 60.0) r.Track(t, perSecond * (float)t);
            return Math.Round(r.Toward(new Vector3(0, 0, 20)));
        }
        Is("running in is 6 y/s", Speed(new(0, 0, 6)), 6.0);
        Is("running out is negative", Speed(new(0, 0, -6)), -6.0);
        Is("running past isn't heading in", Speed(new(6, 0, 0)) < ReturnDash.MinToward, true);
        Is("one step isn't a direction yet", Speed(new(0, 0, 6), 0.1), 0.0);
        return fails > 0;
    }
}
