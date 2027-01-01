using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CombatPilot.Engine;

namespace CombatPilot.Sim;

/// <summary>Your raid buff waiting for the party's burst in fights where parties hold it (part of <c>check</c>).</summary>
public static class BurstHoldCases
{
    private const uint Arkveld = 1306, M10S = 1323, Enuo = 1362, Zelenia = 1271;

    public static bool Run(TextWriter o)
    {
        var fails = 0;
        void Ok(string name, bool ok, string got = "")
        {
            o.WriteLine($"  {(ok ? "ok  " : "FAIL")} burst hold case: {name}{(ok ? "" : $" (got: {got})")}");
            if (!ok) fails++;
        }

        var two = new[] { "Divination", "Battle Litany" };
        // want: seconds until the wait ends (null: no wait), from: seconds until it starts.
        void Wait(string name, double? want, uint fight, float clock, double from = 0, string[]? others = null,
            Func<string, float, float?>? learned = null, Dictionary<string, float>? started = null, double waited = 0)
        {
            var got = BurstHolds.Wait(fight, clock, others ?? two, learned ?? ((_, _) => null), started ?? new(), waited);
            Ok(name, want == null ? got == null : got is { } g && Math.Abs(g.Until - want.Value) < 0.1 && Math.Abs(g.From - from) < 0.1, $"{got}");
        }
        Wait("Arkveld: ready at 247, the party bursts at 271.5", 24.5, Arkveld, 247);
        Wait("Arkveld: known ahead of time", 71.5, Arkveld, 200, from: 30);
        Wait("Arkveld: over when the time comes", null, Arkveld, 271.5f);
        Wait("Arkveld: the other bursts aren't held", null, Arkveld, 390);
        Wait("M10 savage: the third burst isn't held", null, M10S, 247);
        Wait("M10 savage: the fourth waits for the boss", 25.5, M10S, 367);
        Wait("Zelenia: the second waits for the adds", 11.5, Zelenia, 125);
        Wait("Enuo: adds, clock looping", 187, Enuo, 310);
        Wait("Enuo: the clock jumped, the boss is about to return", 10, Enuo, 487);
        Wait("a slow add phase gives up", null, Enuo, 310, waited: BurstHolds.MaxWait);
        Wait("another fight", null, 1321, 247);
        Wait("no timeline running", null, Arkveld, -1);
        Wait("no other raid buff in the party", null, Arkveld, 247, others: Array.Empty<string>());
        Wait("the party went early", null, Arkveld, 250, started: new() { ["Divination"] = 248 });
        Wait("one of three went early", 21.5, Arkveld, 250, others: new[] { "Divination", "Battle Litany", "Embolden" }, started: new() { ["Divination"] = 248 });
        Wait("last time's burst doesn't count as early", 24.5, Arkveld, 247, started: new() { ["Divination"] = 128, ["Battle Litany"] = 130 });
        Wait("your party doesn't hold", null, Arkveld, 249, learned: (_, _) => 248);
        Wait("your party holds a little longer", 31, Arkveld, 247, learned: (_, _) => 278);
        Wait("your party's next burst is another one", 24.5, Arkveld, 247, learned: (_, _) => 392);
        Ok("a party buff ready at 247 is expected at 271.5", BurstHolds.Expected(Arkveld, 247) == 271.5f);
        Ok("one ready at 120 isn't moved", BurstHolds.Expected(Arkveld, 120) == 120);

        // The planner: every raid-buff job presses its buff at the hold's end, not before (a dance is started early).
        var presses = new[] { ("DRG", "Battle Litany"), ("MNK", "Brotherhood"), ("RPR", "Arcane Circle"), ("RDM", "Embolden"), ("DNC", "Technical Step"),
            ("SMN", "Searing Light"), ("PCT", "Starry Muse"), ("BRD", "Battle Voice"), ("BRD", "Radiant Finale"), ("AST", "Divination"), ("SCH", "Chain Stratagem"), ("NIN", "Dokumori") };
        foreach (var (name, press) in presses)
        {
            var job = Data.Bind(Data.Job(name), 100, out _);
            var a = job.ByName[press];
            var set = new PlannerSettings { RaidBuffs = new() { press }, PartyHold = (5, 25) };
            bool Held(double t) { var s = Engine.Sim.From(new GameState()); s.T = t; return Planner.HeldForParty(s, a, set); }
            var lead = press == "Technical Step" ? 5.5 : 0;
            Ok($"{press} waits, then goes out", !Held(4.9 - lead) && Held(6 - lead) && Held(24.9 - lead) && !Held(25.1 - lead));
        }
        // On time in every fight: your raid buff within a few seconds of its recast, on a party that bursts every 2 minutes.
        // Before 0.50.11 the dance started 6.5 s late here by its third use, Litany 7.5 s, and Radiant Finale 20 s early.
        foreach (var (name, press, max) in new[] { ("DRG", "Battle Litany", 3.0), ("DNC", "Technical Step", 4.5), ("BRD", "Radiant Finale", 4.0) })
        {
            var times = new FightSim(Data.Bind(Data.Job(name), 100, out _), new FightTimeline { Duration = 255, StandardPartyBuffsFrom = 7 }, 2.5).Run()
                .Log.Where(u => u.Name == press).Select(u => u.At).ToList();
            Ok($"{name}'s {press} keeps to two minutes", times.Count == 3 && Math.Abs(times[2] - times[0] - 240) <= max, string.Join(" ", times.Select(t => t.ToString("0.0"))));
        }
        var brd = Data.Bind(Data.Job("BRD"), 100, out _);
        var party = RaidBuffs.LateCosts(brd, RaidBuffs.FullPartyWithout("BRD"));
        bool Waits(double voiceIn, bool alone = false, params string[] held)
        {
            var s = Engine.Sim.From(new GameState());
            s.Cd[brd.ByName["Battle Voice"].CooldownGroup] = new CdState { MaxCharges = 1, Charges = voiceIn > 0 ? 0 : 1, RecastPerCharge = 120, NextChargeIn = voiceIn };
            return Planner.WaitsFor(s, brd.ByName["Radiant Finale"].Def.With!, brd, new PlannerSettings { Held = held.ToHashSet(), LateCosts = alone ? new() : party });
        }
        Ok("Radiant Finale waits for a Battle Voice 10 s away", Waits(10));
        Ok("Radiant Finale goes when Battle Voice just went", !Waits(118));
        Ok("Radiant Finale doesn't wait for a Battle Voice held on the bar", !Waits(0, held: "Battle Voice"));
        Ok("alone, Radiant Finale doesn't wait", !Waits(10, alone: true));
        var drg = Data.Bind(Data.Job("DRG"), 100, out _);
        Ok("alone, a late raid buff costs nobody anything", RaidBuffs.LateCosts(drg, 0).Count == 0);
        Ok("a second late costs a full party about 0.5 to 1 s of your damage",
            RaidBuffs.LateCosts(drg, RaidBuffs.FullPartyWithout("DRG"))["Battle Litany"] / drg.Def.PotencyPerSecondFor(100) is > 0.5 and < 1);

        return fails > 0;
    }
}
