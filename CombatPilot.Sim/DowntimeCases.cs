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

        return fails > 0;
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
