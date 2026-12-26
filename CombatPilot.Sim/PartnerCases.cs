using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CombatPilot.Engine;

namespace CombatPilot.Sim;

/// <summary>Who an Astrologian's cards go on (part of <c>check</c>): AST.json's own job orders, made-up parties.</summary>
public static class PartnerCases
{
    public static bool Run(TextWriter o)
    {
        var fails = 0;
        var actions = Data.Job("AST").Actions;
        void Case(string card, string want, params PartnerCandidate[] party)
        {
            var def = actions.First(a => a.Name == card);
            var i = PartnerOrder.Best(party, PartnerOrder.For(System.Array.Empty<string>(), def.AllyOrder));
            var got = i < 0 ? "nobody" : party[i].Job;
            var ok = def.AllyTarget && def.AllySelfIfAlone && got == want;
            o.WriteLine($"  {(ok ? "ok  " : "FAIL")} card case: {card} in {string.Join("/", party.Select(p => p.Job + (p.Weak ? " (weak)" : "") + (p.HasIt ? " (has it)" : "")))} -> {want}{(ok ? "" : $" (got: {got})")}");
            if (!ok) fails++;
        }
        PartnerCandidate P(string job, bool weak = false, bool has = false) => new(job, weak, has);

        Case("the Balance", "SAM", P("PCT"), P("WAR"), P("SAM"));
        Case("the Spear", "PCT", P("SAM"), P("WAR"), P("PCT"));
        Case("the Balance", "WAR", P("MCH"), P("BLM"), P("WAR"));
        Case("the Spear", "NIN", P("WAR"), P("DRG"), P("NIN"));
        Case("the Spear", "DNC", P("SAM"), P("SGE"), P("DNC"));
        Case("the Balance", "DRG", P("SAM", weak: true), P("DRG"), P("PLD"));
        Case("the Balance", "RPR", P("SAM", has: true), P("RPR"));
        Case("the Balance", "nobody");

        // Your own order, set in Settings, wins over the card's.
        var own = PartnerOrder.For(new[] { "MNK" }, actions.First(a => a.Name == "the Balance").AllyOrder);
        var mine = PartnerOrder.Best(new[] { P("SAM"), P("MNK") }, own) == 1;
        o.WriteLine($"  {(mine ? "ok  " : "FAIL")} card case: your own order wins");

        // Auto-target: the most damage from the next GCDs (300 single, 150 AoE without falloff).
        void Pick(string name, ulong want, ulong current, bool yours, params TargetCandidate[] all)
        {
            var got = TargetPick.Choose(all, current, yours, 300, 25, 2.5)?.Id ?? 0;
            o.WriteLine($"  {(got == want ? "ok  " : "FAIL")} target case: {name}{(got == want ? "" : $" (got: {got})")}");
            if (got != want) fails++;
        }
        TargetCandidate E(ulong id, double ring = 10, double ttk = 60, bool tank = false, bool hidden = false, params double[] around) =>
            new(id, ring, ttk, tank, hidden, new[] { new TargetAoe(150, 0, around) });
        Pick("no target: the one the AoE hits three from", 2, 0, false, E(1, 5), E(2, 15, around: new[] { 60.0, 60, 60 }));
        Pick("equal: the tank's target", 2, 0, false, E(1, 5), E(2, 15, tank: true));
        Pick("equal and none on the tank: the nearest", 1, 0, false, E(1, 5), E(2, 15));
        Pick("one about to die is worth less", 2, 0, false, E(1, 5, 2), E(2, 15));
        Pick("one behind a wall is worth less", 2, 0, false, E(1, 5, hidden: true), E(2, 15));
        Pick("a target you picked stays", 0, 1, true, E(1), E(2, around: new[] { 60.0, 60, 60, 60 }));
        Pick("a living target stays for 10% more", 0, 1, false, E(1, around: new[] { 60.0, 60, 60 }), E(2, around: new[] { 60.0, 60, 60, 3 }));
        Pick("...but not for twice as much", 2, 1, false, E(1), E(2, around: new[] { 60.0, 60, 60, 60 }));
        Pick("one with 5 s left is finished", 0, 1, false, E(1, ttk: 5), E(2));
        // Surecast / Arm's Length: hits on a 0.1 s clock, each cast's bar ending 0.35 s before its push.
        void Knock(string name, double[] pressedAt, params double[] hits)
        {
            var k = new KnockGuard();
            var got = new List<double>();
            for (var t = 0.0; t < 40; t += 0.1)
                if (k.Press(hits.Where(h => h - t is > 0.35 and < 12), t, got.Count == 0)) got.Add(t);
            var ok = got.Count == pressedAt.Length && got.Zip(pressedAt).All(z => Math.Abs(z.First - z.Second) < 0.15);
            o.WriteLine($"  {(ok ? "ok  " : "FAIL")} knockback case: {name}{(ok ? "" : $" (got: {string.Join(", ", got.Select(g => g.ToString("0.0")))})")}");
            if (!ok) fails++;
        }
        Knock("one knockback: pressed 3.5 s before", new[] { 16.5 }, 20);
        Knock("two 3 s apart: one press for both", new[] { 17.4 }, 20, 23);
        Knock("three over 6 s (Thaleia's last boss): the first is taken, then one press", new[] { 20.4 }, 20, 22.9, 26.0);
        Knock("four over 9 s: no press", Array.Empty<double>(), 20, 23, 26, 29);
        Knock("two copies of one push count once", new[] { 16.5 }, 20, 20.1);
        Knock("two 10 s apart aren't a chain: the first", new[] { 11.5 }, 15, 25);
        var (pushes, ignores) = KnockGuard.Parse("# note 1\n35015 35411\r\n-28931\n");
        if (!pushes.SetEquals(new uint[] { 35015, 35411 }) || !ignores.SetEquals(new uint[] { 28931 })) { o.WriteLine("  FAIL knockback case: list"); fails++; }
        // Red Mage's Verraise: instant only.
        void Raise(string name, RaiseStep want, bool dual = false, bool swift = false, bool forGcd = true, double gcd = 0.3,
            bool ready = true, bool moving = false, bool canHit = true, double since = 5)
        {
            var got = RdmRaise.Next(dual, swift, forGcd, gcd, ready, moving, canHit, since);
            o.WriteLine($"  {(got == want ? "ok  " : "FAIL")} raise case: {name}{(got == want ? "" : $" (got {got})")}");
            if (got != want) fails++;
        }
        Raise("Dualcast up: Verraise", RaiseStep.Raise, dual: true);
        Raise("Swiftcast up: Verraise", RaiseStep.Raise, swift: true);
        Raise("Dualcast up in a weave: nothing to do", RaiseStep.None, dual: true, forGcd: false);
        Raise("neither, in a weave: Swiftcast", RaiseStep.Swiftcast, forGcd: false, gcd: 1.5);
        Raise("neither, next GCD due: the cast that gives Dualcast goes", RaiseStep.None);
        Raise("neither, GCD idle: Swiftcast", RaiseStep.Swiftcast, gcd: 0);
        Raise("a cast just ended: wait for Dualcast to show", RaiseStep.Wait, since: 0.1);
        Raise("Swiftcast down, nothing to hit: Vercure", RaiseStep.Cure, gcd: 0, ready: false, canHit: false);
        Raise("Swiftcast down, in a fight: the rotation", RaiseStep.None, gcd: 0, ready: false);
        Raise("Swiftcast down, moving: nothing", RaiseStep.None, gcd: 0, ready: false, canHit: false, moving: true);
        return fails > 0 || !mine;
    }
}
