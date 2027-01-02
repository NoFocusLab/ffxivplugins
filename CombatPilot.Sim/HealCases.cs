using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CombatPilot.Engine;
using CombatPilot.Engine.Healing;

namespace CombatPilot.Sim;

/// <summary>
/// Heal planner timing cases (part of <c>check</c>): small made-up parties, one rule each, for what went late
/// in the owner's Dec 23 WHM dungeon run (0.38): heals stopped for a whole pack because one mob was about to die,
/// no warning from a dungeon enemy's cast bar, and a damage GCD started in the second between a raid-wide
/// landing and the party's HP showing it. Numbers here are invented, not from his logs.
/// </summary>
public static class HealCases
{
    public static bool Run(TextWriter o)
    {
        var fails = 0;
        void Check(string name, bool ok, string got)
        {
            o.WriteLine($"  {(ok ? "ok  " : "FAIL")} heal case: {name}{(ok ? "" : $" (got: {got})")}");
            if (!ok) fails++;
        }
        var kit = Data.Job("WHM").Heals!;
        var data = Data.Actions("WHM");

        HealState State(params (string Key, string Job, HealRole Role, double Frac)[] who)
        {
            var s = new HealState { InCombat = true, InDuty = true, HealHp = n => data.TryGetValue(n, out var a) ? a.CurePotency * 34 : 0 };
            foreach (var (k, j, r, f) in who)
                s.Members.Add(new HealMember { Key = k, Job = j, Role = r, IsMe = k == "me", MaxHp = 80000, Hp = 80000 * f, Distance = 5 });
            return s;
        }
        var party = new (string, string, HealRole, double)[] { ("me", "WHM", HealRole.Healer, 1), ("p1", "SAM", HealRole.Dps, 1), ("p2", "MCH", HealRole.Dps, 1), ("p3", "PLD", HealRole.Tank, 1) };
        string Show(HealDecision? d) => d == null ? "nothing" : $"{d.Action} on {d.Target?.Key ?? "party"} after {d.After:0.0}s: {d.Reason}";

        // 0. The rolling GCD doesn't hide a GCD heal; a recast of its own does, and an off-GCD heal on cooldown stays out.
        {
            uint Rolling(bool recast) => recast ? 582u : 0;
            Check("GCD heal counts as ready while the GCD rolls", HealReady.Check(true, 0, Rolling), "not ready");
            Check("Pneuma with 60 s left on its own recast doesn't", !HealReady.Check(true, 60, Rolling), "ready");
            Check("an off-GCD heal on cooldown doesn't", !HealReady.Check(false, 0, Rolling), "ready");
            Check("a GCD heal the game refuses for another reason (no Lily) doesn't", !HealReady.Check(true, 0, _ => 1), "ready");
        }

        // Swiftcast pressed for a raise stays the raise's, unless someone is in danger or the raise is on its way.
        {
            var ast = Data.Job("AST").Heals!;
            HealState Fallen(double other, double away, string? pending = null)
            {
                var s = State(("me", "AST", HealRole.Healer, 1), ("p1", "SGE", HealRole.Healer, 0), ("p2", "DRK", HealRole.Tank, other));
                s.Members[0].Statuses["Swiftcast"] = 9;
                s.Members[1].Dead = true;
                s.Members[1].Distance = away;
                if (pending != null) s.Members[1].Statuses[pending] = 100;
                return s;
            }
            Check("Swiftcast is kept for a raise just out of reach", HealArbiter.KeepsSwiftcast(Fallen(1, 32), ast), "not kept");
            Check("...not for a body far away", !HealArbiter.KeepsSwiftcast(Fallen(1, 50), ast), "kept");
            Check("...not with someone in danger", !HealArbiter.KeepsSwiftcast(Fallen(0.2, 10), ast), "kept");
            Check("...not once the raise is on them", !HealArbiter.KeepsSwiftcast(Fallen(1, 10, "Raise"), ast), "kept");
        }

        // TBN reserve is independent of healer raise MP and vanishes without an imminent available plan.
        {
            int Floor(string job, int level, double? due) => TankResourceReserve.MpFloor(job, level, due);
            Check("TBN 3k MP held with imminent plan only", Floor("DRK", 100, 3) == 3000 && Floor("DRK", 100, null) == 0 && Floor("DRK", 100, 16) == 0, "wrong reserve");
            Check("TBN below level 70 does not reserve; other jobs untouched", Floor("DRK", 69, 0) == 0 && Floor("PLD", 100, 0) == 0, "wrong reserve");
            Check("Edge spend cannot leave TBN short; reserve not a total spending ban", !TankResourceReserve.CanSpend(5000, 3000, 3000) && TankResourceReserve.CanSpend(6000, 3000, 3000), "wrong spend");
            Check("free Dark Arts attack allowed even while recovering TBN MP", TankResourceReserve.CanSpend(2000, 0, 3000), "refused free action");
            var drk = Data.Bind(Data.Job("DRK"), 100, out _);
            var edge = drk.ByName["Edge of Shadow"];
            var gs = new GameState { Mp = 3000 };
            var state = CombatPilot.Engine.Sim.From(gs); state.MpFloor = 3000;
            Check("normal Edge cannot spend reserved TBN MP", !state.Allowed(edge, drk), "allowed");
            gs.Statuses["Dark Arts"] = (999, 1);
            state = CombatPilot.Engine.Sim.From(gs); state.MpFloor = 3000;
            Check("live Dark Arts status makes Edge MP-free", state.MpCostOf(edge) == 0 && state.Allowed(edge, drk), "not free");
        }

        // Cooldowns Mit Planner needs. (max, charges, recast, next charge in, all at once, uses)
        {
            double? S(int max, int c, double recast, double next, params double[] uses) => CooldownReserve.Short(max, c, recast, next, false, uses);
            Check("2-minute cooldown needed in 45 s is held", S(1, 1, 120, 120, 45) == 45, "free");
            Check("2-minute cooldown needed in 100 s is held", S(1, 1, 120, 120, 100) == 100, "free");
            Check("2-minute cooldown needed in 130 s is free", S(1, 1, 120, 120, 130) == null, "held");
            Check("30 s cooldown needed in 45 s is free", S(1, 1, 30, 30, 45) == null, "held");
            Check("two charges, one needed: the spare is free", S(2, 2, 60, 60, 20) == null, "held");
            Check("two charges, both needed: held", S(2, 2, 60, 60, 20, 30) == 30, "free");
            Check("last charge needed in 20 s, next one in 10 s: free", S(2, 1, 60, 10, 20) == null, "held");
            Check("last Aetherflow needed in 25 s is held", CooldownReserve.Short(3, 1, 60, 60, true, new[] { 25.0 }) == 25, "free");
        }
        // The plan's hold and someone about to die: single-target heals are released, group tools never.
        {
            HealState Dying(double low, double rest, params string[] held)
            {
                var s = State(("me", "WHM", HealRole.Healer, rest), ("p1", "SAM", HealRole.Dps, low), ("p2", "MCH", HealRole.Dps, rest), ("p3", "PLD", HealRole.Tank, rest));
                var off = new[] { "Benediction", "Tetragrammaton", "Liturgy of the Bell", "Temperance", "Asylum" };
                Func<string, HealMember?, bool> up = (n, _) => off.Contains(n);
                s.ReadyUnheld = up;
                s.Ready = (n, w) => up(n, w) && !held.Contains(n);
                return s;
            }
            var all = new[] { "Benediction", "Tetragrammaton", "Liturgy of the Bell", "Temperance", "Asylum" };
            var d = HealPlanner.Decide(Dying(0.05, 1, all), kit, false);
            Check("one at 5%, everything held: Benediction released", d?.Action == "Benediction" && d.Target?.Key == "p1", Show(d));
            d = HealPlanner.Decide(Dying(0.05, 1, "Benediction"), kit, false);
            Check("...but a free Tetragrammaton goes first", d?.Action == "Tetragrammaton", Show(d));
            d = HealPlanner.Decide(Dying(0.35, 1, all), kit, false);
            Check("at 35% the hold stands", d == null, Show(d));
            d = HealPlanner.Decide(Dying(0.05, 0.75), kit, false);
            Check("one at 5%, three at 75%: a single heal, no Liturgy or Temperance", d is { Aoe: false } && d.Target?.Key == "p1", Show(d));
            var g = Dying(0.05, 0.75);
            g.Ready = (n, _) => n is "Liturgy of the Bell" or "Temperance" or "Asylum";
            g.ReadyUnheld = null;
            d = HealPlanner.Decide(g, kit, false);
            Check("...and none of them when they're all that's left", d == null, Show(d));
            g = Dying(0.45, 0.5);
            g.Ready = (n, _) => n is "Liturgy of the Bell" or "Temperance" or "Asylum";
            d = HealPlanner.Decide(g, kit, false);
            Check("the whole party at 45-50% still gets one", d is { Aoe: true }, Show(d));
        }
        // Heal sizes from stats against what plain heals did in the Dec 8-9 runs (HP per potency).
        foreach (var (what, lv, mnd, det, wd, real) in new[] { ("WHM 100", 100, 6486.0, 2389.0, 158.0, 76.2), ("SGE 100 synced", 100, 4388, 2161, 139, 45.6), ("SGE 60", 60, 705, 593, 67, 4.18), ("SCH 50", 50, 370, 337, 58, 1.89) })
        {
            var got = HealPlanner.FromStats(lv, new HealStats(mnd, det, wd)) ?? 0;
            Check($"heal size from stats, {what}: {real} HP per potency", Math.Abs(got / real - 1) < 0.02, $"{got:0.00}");
        }
        // Mind and Determination from the Dec 21-24 recordings, weapon damage at those duties' item level cap.
        foreach (var (what, lv, mnd, det, wd, real) in new[] { ("AST 90 synced (Thaleia)", 90, 3536.0, 1933.0, 132.0, 32.4), ("WHM 92 synced", 92, 3515, 1943, 132, 32.6), ("AST 100", 100, 6548, 2389, 158, 76.4) })
        {
            var got = HealPlanner.FromStats(lv, new HealStats(mnd, det, wd)) ?? 0;
            Check($"heal size from stats, {what}: {real} HP per potency", Math.Abs(got / real - 1) < 0.02, $"{got:0.00}");
        }
        Check("sizes grow from 60 to 90 (published values between)", new[] { (60, 705.0, 593.0, 67.0), (70, 1400, 900, 90), (80, 2300, 1300, 110), (90, 3536, 1933, 132) }
            .Select(x => HealPlanner.FromStats(x.Item1, new HealStats(x.Item2, x.Item3, x.Item4)) ?? 0).Aggregate((Last: 0.0, Ok: true), (a, v) => (v, a.Ok && v > a.Last)).Ok, "not growing");

        // Differential contract: reproduce the Jan 1 healthy-pending and listed-shield behavior.
        {
            var b = State(party);
            b.Ready = (n, _) => n == "Aquaveil";
            b.Incoming.Add(new IncomingHit { In = 4.9, Weight = 0.4, Taken = true, Buster = true, EventKey = "Buster#1", Planned = true, Targets = { "p3" }, Pending = { new("Buster#1", 7432, 1.9, true, true, true, new[] { "p3" }) } });
            Check("differential: healthy buster planned Benison waits instead of Aquaveil", HealPlanner.Decide(b, kit, false) == null, Show(HealPlanner.Decide(b, kit, false)));
            var bh = b.Incoming[0]; var bp = bh.Pending[0];
            void BCheck(string label, Shared.PendingMitigation pending, bool hold)
            {
                bh.Pending[0] = pending;
                Check(label, (HealPlanner.Decide(b, kit, false) == null) == hold, Show(HealPlanner.Decide(b, kit, false)));
            }
            BCheck("pending: deliberate manual plan waits", bp with { Auto = false }, true);
            BCheck("pending: due now waits", bp with { DueIn = 0 }, true);
            BCheck("pending: signed late deadline within grace waits", bp with { DueIn = -0.5 }, true);
            BCheck("pending: missed signed deadline releases", bp with { DueIn = -1.1 }, false);
            BCheck("pending: cancelled or ineligible releases", bp with { Eligible = false }, false);
            BCheck("pending: wrong recipient releases", bp with { Recipients = new[] { "p1" } }, false);
            BCheck("pending: adjacent event releases", bp with { EventKey = "Buster#2" }, false);
            BCheck("pending: healthy scheduled owner remains despite fallback cast-window estimate (ownership contract)", bp with { DueIn = 3.9 }, true);
            bh.Weight = 0.85;
            BCheck("pending: healthy current HP retains owner despite unmitigated projected HP (ownership contract)", bp, true);
            bh.Weight = 0.4;
            BCheck("pending: healthy same exact hit restored", bp, true);
            bh.CastActor = "ABC"; bh.CastAction = 123;
            var aimed = new IncomingHit { FromCast = true, Unseen = true, Buster = true, In = 4.9, Targets = { "p3" }, CastActor = "ABC", CastAction = 123 };
            b.Aimed.Add(aimed);
            Check("pending: exact observed aimed cast holds", HealPlanner.Decide(b, kit, false) == null, Show(HealPlanner.Decide(b, kit, false)));
            aimed.CastAction++;
            Check("pending: adjacent observed cast never holds by time alone", HealPlanner.Decide(b, kit, false)?.Action == "Aquaveil", Show(HealPlanner.Decide(b, kit, false)));
            b.Aimed.Clear();
            var wire = new Shared.TimelineHitV3(bh.EventKey, bh.In, 1, 0.4, 1, new(), new[] { bp }, new[] { "p3" }, "ABC", 123);
            var decoded = TimelineHitWire.Version3(new[] { System.Text.Json.JsonSerializer.Serialize(wire) }).Single();
            Check("wire V3 preserves exact event and pending signed deadline", decoded.EventKey == bh.EventKey && decoded.Pending.Single().DueIn == bp.DueIn && decoded.CastAction == 123, "did not decode");
            Check("wire V2 and legacy still have no pending proof", TimelineHitWire.Versioned(new[] { "4.9", "1", "0.4", "1", "{}" }).Single().Pending.Count == 0 &&
                TimelineHitWire.Legacy(new float[] { 4.9f, 1, 0.4f, 1, 1 }).Single().Pending.Count == 0, "legacy promoted");
            Check("wire V3 rejects wrong event and ineligible", TimelineHitWire.Version3(new[] { System.Text.Json.JsonSerializer.Serialize(wire with { Pending = new[] { bp with { EventKey = "other" }, bp with { Eligible = false } } }) }).Single().Pending.Count == 0, "bad evidence accepted");
            Check("pending producer rejects cooldown beyond grace, absent recipient or known ineligibility", Shared.PendingMitigation.Create("x", 1, 1, 3, false, true, new[] { "p3" }, true, 2.1) == null &&
                Shared.PendingMitigation.Create("x", 1, 1, 3, true, true, Array.Empty<string>(), true, 0) == null &&
                Shared.PendingMitigation.Create("x", 1, 1, 3, true, true, new[] { "p3" }, false, 0) == null, "ineligible intent accepted");
            Check("producer instant ready1.5/due1/hit3 can arrive within grace",Shared.PendingMitigation.Create("x",1,1,3,true,true,new[]{"p3"},true,1.5,arrivalLead:0)!=null,"rejected plausible instant");
            Check("producer same timing with remaining 2s cast cannot land before impact",Shared.PendingMitigation.Create("x",1,1,3,true,true,new[]{"p3"},true,1.5,arrivalLead:2)==null,"accepted impossible arrival");
            Check("producer readiness after impact cannot claim even inside grace",Shared.PendingMitigation.Create("x",1,.2,.5,true,true,new[]{"p3"},true,.8,arrivalLead:0)==null,"accepted impact miss");
            Check("pending producer preserves manual and signed deadlines", Shared.PendingMitigation.Create("x", 1, -0.5, 3, false, true, new[] { "p3" }, true, 0) is { DueIn: -0.5, Auto: false } &&
                Shared.PendingMitigation.Create("x", 1, -1.1, 3, true, true, new[] { "p3" }, true, 0) == null, "invalid deadline");
            var sage = Data.Job("SGE").Heals!;
            var rw = State(party);
            rw.Ready = (n, _) => n is "Eukrasian Prognosis" or "Eukrasia";
            rw.Incoming.Add(new IncomingHit { In = 4.5, Weight = 0.45, Taken = true, EventKey = "Raid#1", Planned = true, Pending = { new("Raid#1", 24298, 1.5, true, true, false, rw.Members.Select(m => m.Key).ToArray()) } });
            Check("differential: healthy raidwide planned Kerachole waits instead of Eukrasian Prognosis", HealPlanner.Decide(rw, sage, true) == null, Show(HealPlanner.Decide(rw, sage, true)));
            var unknown = State(party);
            unknown.Ready = (n, _) => n == "Aquaveil";
            unknown.Members[3].Statuses["Divine Benison"] = 10;
            unknown.Aimed.Add(new IncomingHit { In = 4, Buster = true, Unseen = true, Taken = true, FromCast = true, Targets = { "p3" } });
            Check("differential: healthy listed lasting Benison covers first-seen buster", HealPlanner.Decide(unknown, kit, false) == null, Show(HealPlanner.Decide(unknown, kit, false)));
            unknown.Members[3].Statuses["Divine Benison"] = 2;
            Check("listed shield expiring before first-seen hit releases fallback", HealPlanner.Decide(unknown, kit, false)?.Action == "Aquaveil", Show(HealPlanner.Decide(unknown, kit, false)));
            unknown.Members[3].Statuses["Divine Benison"] = 10;
            // Original Jan1 production oracle b08e936: Aquaveil's actual reactive Below=.60 is strict.
            // Status-only Benison already covers the unknown buster; do not spend another shield at exactly .60.
            unknown.Members[3].Hp=unknown.Members[3].MaxHp*.599;
            Check("listed lasting shield HP59.9% keeps actual reactive fallback",HealPlanner.Decide(unknown,kit,false)?.Action=="Aquaveil",Show(HealPlanner.Decide(unknown,kit,false)));
            unknown.Members[3].Hp=unknown.Members[3].MaxHp*.60;
            Check("listed lasting shield HP60.0% waits (exact Jan1 baseline)",HealPlanner.Decide(unknown,kit,false)==null,Show(HealPlanner.Decide(unknown,kit,false)));
            unknown.Members[3].Hp=unknown.Members[3].MaxHp*.601;
            Check("listed lasting shield HP60.1% waits (exact Jan1 baseline)",HealPlanner.Decide(unknown,kit,false)==null,Show(HealPlanner.Decide(unknown,kit,false)));
            unknown.Members[3].Hp=unknown.Members[3].MaxHp*.60;
            unknown.Members[3].Statuses["Divine Benison"]=2;
            Check("expired shield at exact60% still releases buster fallback",HealPlanner.Decide(unknown,kit,false)?.Action=="Aquaveil",Show(HealPlanner.Decide(unknown,kit,false)));
            unknown.Members[3].Statuses.Remove("Divine Benison");
            Check("absent shield at exact60% still releases buster fallback",HealPlanner.Decide(unknown,kit,false)?.Action=="Aquaveil",Show(HealPlanner.Decide(unknown,kit,false)));
            var rh = rw.Incoming[0]; var rp = rh.Pending[0];
            rh.Pending[0] = rp with { Recipients = new[] { "p3" } };
            Check("pending raid mitigation lacking party coverage releases", HealPlanner.Decide(rw, sage, true)?.Action == "Eukrasian Prognosis", Show(HealPlanner.Decide(rw, sage, true)));
            rh.Pending[0] = rp;
            rw.PreventionLead = (_, _, _) => 3;
            Check("pending raid mitigation owns healthy prevention despite fallback lead estimate (ownership contract)", HealPlanner.Decide(rw, sage, true)==null,Show(HealPlanner.Decide(rw, sage, true)));
        }

        // A tank buster nothing covers: one mit or shield on the tank, off the GCD.
        {
            HealState Buster(Action<HealState> with, params (string, string, HealRole, double)[] who)
            {
                var s = State(who.Length > 0 ? who : party);
                s.Ready = (n, _) => n is "Divine Benison" or "Aquaveil";
                with(s);
                return s;
            }
            IncomingHit Aim(double at, double weight, bool unseen = false) => new() { In = at, Buster = true, Weight = weight, Taken = true, FromCast = true, Unseen = unseen, Targets = { "p3" }, Name = "Cleave" };
            var d = HealPlanner.Decide(Buster(s => s.Aimed.Add(Aim(3, 0.4))), kit, false);
            Check("a buster cast at the tank: Divine Benison first", d is { Action: "Divine Benison" } && d.Target?.Key == "p3", Show(d));
            Check("...never in a GCD slot", HealPlanner.Decide(Buster(s => s.Aimed.Add(Aim(3, 0.4))), kit, true) == null, "a GCD");
            Check("...not 8 s ahead", HealPlanner.Decide(Buster(s => s.Aimed.Add(Aim(8, 0.4))), kit, false) == null, "pressed");
            Check("...not with a shield of it on already", HealPlanner.Decide(Buster(s => { s.Aimed.Add(Aim(3, 0.4)); s.Members[3].Statuses["Divine Benison"] = 12; }), kit, false) == null, "pressed");
            Check("...not on an invulnerable tank", HealPlanner.Decide(Buster(s => { s.Aimed.Add(Aim(3, 0.4)); s.Members[3].Statuses["Hallowed Ground"] = 8; }), kit, false) == null, "pressed");
            Check("...a planned flag alone cannot prevent a fallback shield", HealPlanner.Decide(Buster(s => { s.Aimed.Add(Aim(3, 0.4)); s.Incoming.Add(new IncomingHit { In = 3.5, Buster = true, Weight = 0.8, Planned = true }); }), kit, false)?.Action == "Divine Benison", "nothing");
            var safeCovered = Buster(s => { s.Aimed.Add(Aim(3, 0.4)); s.Members[3].Statuses["Temperance"] = 10; s.Incoming.Add(new IncomingHit { In = 3.2, Buster = true, Weight = 0.4, Taken = true, Targets = { "p3" }, ConfirmedEffects = { ["p3"] = "Temperance" } }); });
            Check("review: a confirmed cross-tool mit on the actual tank avoids duplicate shield when safe", HealPlanner.Decide(safeCovered, kit, false) == null, Show(HealPlanner.Decide(safeCovered, kit, false)));
            var unknownSize = Buster(s => {
                s.Aimed.Add(Aim(3, 0, true)); s.Members[3].Statuses["Temperance"] = 10;
                s.Incoming = TimelineHitWire.Versioned(new[] { "3.2", "1", "0.5", "0", "{\"p3\":\"Temperance\"}" });
            });
            Check("review: first-seen buster plus unmeasured timeline default cannot prove safe HP", HealPlanner.Decide(unknownSize, kit, false)?.Action == "Divine Benison", "unknown weight suppressed fallback");
            unknownSize.Incoming[0].WeightFromTable = true;
            Check("review: observed cross-tool protection plus measured matching buster permits safe hold", HealPlanner.Decide(unknownSize, kit, false) == null, "redundant shield");
            safeCovered.Aimed[0].Weight = 0.8;
            Check("review: even confirmed cross-tool mitigation cannot veto a projected emergency", HealPlanner.Decide(safeCovered, kit, false)?.Action == "Divine Benison", "nothing");
            safeCovered.Aimed[0].Weight = 0.4;
            safeCovered.Members[3].Statuses["Temperance"] = 1;
            Check("review: expired cross-tool evidence permits the shield", HealPlanner.Decide(safeCovered, kit, false)?.Action == "Divine Benison", "nothing");
            var insufficient = Buster(s => { s.Aimed.Add(Aim(3, 0.85)); s.Members[3].Statuses["Aquaveil"] = 10; });
            Check("review: existing Aquaveil cannot suppress a different shield for lethal buster", HealPlanner.Decide(insufficient, kit, false)?.Action == "Divine Benison", "nothing");
            Check("...an expiring shield cannot cover the next hit", HealPlanner.Decide(Buster(s => { s.Aimed.Add(Aim(3, 0.4)); s.Members[3].Statuses["Divine Benison"] = 1; }), kit, false)?.Action == "Divine Benison", "nothing");
            Check("...once per hit", HealPlanner.Decide(Buster(s => { var a = Aim(3, 0.4); a.Guarded = true; s.Aimed.Add(a); }), kit, false) == null, "pressed");
            d = HealPlanner.Decide(Buster(s => s.Aimed.Add(Aim(3, 0, true))), kit, false);
            Check("a boss's first cast at the tank counts", d?.Action == "Divine Benison", Show(d));

            var w = new HitWatch();
            var hp = new Dictionary<string, double> { ["t"] = 1, ["me"] = 1 };
            w.Tick(9.9, hp, true);
            w.Casting(1, 77, "t", 3, 10, "Peck");
            Check("a trash mob's first cast at the tank doesn't", w.Aimed(10, new[] { "t" }).Count == 0, "a buster");
            w.Mitigation("t", new[] { "Rampart" }, true, 10.5);
            Check("...unless the tank presses a mit for it", w.Aimed(10.5, new[] { "t" }).Count == 1, "nothing");
            w.Casting(2, 78, "t", 3, 10.5, "Boss Bite", boss: true);
            Check("a boss's does", w.Aimed(10.6, new[] { "t" }).Any(h => h.Name == "Boss Bite" && h.Unseen), "nothing");
        }

        // Sun Sign, from Neutral Sect.
        {
            var ast = Data.Job("AST").Heals!;
            HealState Sun(double left, params IncomingHit[] hits)
            {
                var s = State(("me", "AST", HealRole.Healer, 1), ("p1", "SAM", HealRole.Dps, 1), ("p2", "MCH", HealRole.Dps, 1), ("p3", "PLD", HealRole.Tank, 1));
                if (left > 0) s.Members[0].Statuses["Suntouched"] = left;
                s.Ready = (n, _) => n == "Sun Sign";
                s.Incoming.AddRange(hits);
                return s;
            }
            var raid = new IncomingHit { In = 6, Weight = 0.5, Name = "Raid" };
            Check("Sun Sign before a raid-wide", HealPlanner.Decide(Sun(25, raid), ast, false)?.Action == "Sun Sign", "nothing");
            Check("...kept with none coming", HealPlanner.Decide(Sun(25), ast, false) == null, "pressed");
            Check("...used before it's lost", HealPlanner.Decide(Sun(3), ast, false)?.Action == "Sun Sign", "nothing");
            Check("...not without Suntouched", HealPlanner.Decide(Sun(0, raid), ast, false) == null, "pressed");
        }

        // After the fight, in the duty: the dead get up. Swiftcast first, then the raise.
        {
            HealState After(bool duty, bool swiftReady, bool swiftUp)
            {
                var s = State(party);
                s.InCombat = false; s.InDuty = duty;
                s.Members[1].Dead = true; s.Members[1].Hp = 0; s.Members[1].DeadFor = 10;
                if (swiftUp) s.Members[0].Statuses["Swiftcast"] = 9;
                s.Ready = (n, _) => n == "Raise" || (n == "Swiftcast" && swiftReady);
                return s;
            }
            Check("a raise after the fight: Swiftcast", HealPlanner.Decide(After(true, true, false), kit, false)?.Action == "Swiftcast", "nothing");
            Check("...then Raise", HealPlanner.Decide(After(true, false, true), kit, true)?.Action == "Raise", "nothing");
            Check("...or a hard cast with Swiftcast down", HealPlanner.Decide(After(true, false, false), kit, true)?.Action == "Raise", "nothing");
            Check("...not in the open world", HealPlanner.Decide(After(false, true, true), kit, true) == null, "a raise");
        }

        // Low levels: Medica until Medica II, and after it when the party still needs one.
        {
            var s = State(("me", "WHM", HealRole.Healer, 0.5), ("p1", "SAM", HealRole.Dps, 0.4), ("p2", "MCH", HealRole.Dps, 0.4), ("p3", "PLD", HealRole.Tank, 0.4));
            s.Ready = (n, _) => n == "Medica";
            s.HealHp = _ => 4000;
            Check("Medica on a hurt party below 50", HealPlanner.Decide(s, kit, true)?.Action == "Medica", Show(HealPlanner.Decide(s, kit, true)));
        }

        // 1. One mob about to die doesn't end the pull: the planner reads when the LAST enemy dies.
        {
            var s = State(("me", "WHM", HealRole.Healer, 1), ("p1", "SAM", HealRole.Dps, 0.55), ("p2", "MCH", HealRole.Dps, 1), ("p3", "PLD", HealRole.Tank, 0.9));
            s.FightEndsIn = 30;
            var d = HealPlanner.Decide(s, kit, true);
            Check("melee at 55% mid-pull gets a GCD heal", d?.Target?.Key == "p1", Show(d));
            s.FightEndsIn = 4;
            d = HealPlanner.Decide(s, kit, true);
            Check("every enemy dying within 4 s: no heal for 55%", d == null, Show(d));
            s.Incoming.Add(new IncomingHit { In = 2, Weight = 0.4, Taken = true, Targets = new() { "p1" }, FromCast = true, Name = "a cast" });
            d = HealPlanner.Decide(s, kit, true);
            Check("...unless a 40% hit on them lands first", d?.Target?.Key == "p1", Show(d));
        }

        // 2. A dungeon cast seen before: the hit watcher learns its size, then the next cast tops up ahead of it.
        {
            var w = new HitWatch();
            var full = new Dictionary<string, double> { ["me"] = 1, ["p1"] = 1, ["p2"] = 1, ["p3"] = 1 };
            w.Casting(7, 123, "p1", 2.7, 0, "Big Swing");
            for (double t = 0; t <= 2.6; t += 0.5) w.Tick(t, full, live: false);
            w.Tick(3.0, full, live: false);
            var hit = new Dictionary<string, double>(full) { ["p1"] = 0.46 };
            for (double t = 3.5; t <= 6; t += 0.5) w.Tick(t, hit, live: false);
            Check("learns the cast took 54% off its target", Math.Abs(w.WeightOf(123) - 0.54) < 0.02, $"{w.WeightOf(123):0.00}");
            var now = 20.0;
            var mid = new Dictionary<string, double>(full) { ["p1"] = 0.71 };
            w.Casting(7, 123, "p1", 2.7, now, "Big Swing");
            w.Tick(now + 0.5, mid, live: false);
            var inc = w.Incoming(now + 0.5, full.Keys.ToList());
            Check("the next cast shows as a 54% hit on its target", inc.Count == 1 && inc[0].Targets.SequenceEqual(new[] { "p1" }) && inc[0].In > 1.5, string.Join(", ", inc.Select(i => $"{i.Name} {i.Weight:0.00} in {i.In:0.0}")));
            var s = State(("me", "WHM", HealRole.Healer, 1), ("p1", "SAM", HealRole.Dps, 0.71), ("p2", "MCH", HealRole.Dps, 1), ("p3", "PLD", HealRole.Tank, 1));
            s.Incoming = inc;
            var d = HealPlanner.Decide(s, kit, true);
            Check("melee at 71% is topped up before it lands", d?.Target?.Key == "p1" && d.Reason.Contains("before"), Show(d));
            // Never seen and untargeted twice on different members: no guess.
            var w2 = new HitWatch();
            w2.Casting(8, 9, null, 2, 0); w2.Tick(2, full, false); w2.Tick(3, new Dictionary<string, double>(full) { ["p1"] = 0.5 }, false); w2.Tick(5, full, false);
            w2.Casting(8, 9, null, 2, 10); w2.Tick(12, full, false); w2.Tick(13, new Dictionary<string, double>(full) { ["p2"] = 0.5 }, false); w2.Tick(15, full, false);
            w2.Casting(8, 9, null, 2, 20);
            Check("an untargeted cast that hit someone different each time isn't guessed", w2.Incoming(20.5, full.Keys.ToList()).Count == 0, "a hit");
        }

        // 3. A raid-wide landing within a GCD: the slot goes to the party heal, held until it lands; once.
        {
            var s = State(party);
            var rw = new IncomingHit { In = 0.8, Weight = 0.45, Taken = true, Name = "Raid-wide", LandsAt = 10.8 };
            s.Incoming.Add(rw);
            var d = HealPlanner.Decide(s, kit, true);
            Check("GCD slot 0.8 s before a 45% raid-wide: party heal held until it lands", d is { Aoe: true, AfterHit: true } && d.After > 0.5, Show(d));
            rw.Answered = true;
            d = HealPlanner.Decide(s, kit, true);
            Check("...and not a second one for the same hit", d == null, Show(d));
            // The same hit 4 s off on a full party: no plain heal yet (nothing to heal before it lands).
            var s2 = State(party);
            s2.Incoming.Add(new IncomingHit { In = 4, Weight = 0.45, Taken = true, Name = "Raid-wide" });
            d = HealPlanner.Decide(s2, kit, true);
            Check("4 s before it on a full party: no plain heal", d == null || d.Action != "Afflatus Rapture", Show(d));
            var shieldParty = State(party);
            shieldParty.Ready = (n, _) => n is "Eukrasian Prognosis" or "Eukrasia";
            shieldParty.Incoming.Add(new IncomingHit { In = 4, Weight = 0.8, Taken = true, Planned = true });
            var sageKit = Data.Job("SGE").Heals!;
            d = HealPlanner.Decide(shieldParty, sageKit, true);
            Check("a planned raid-wide flag alone does not suppress a needed barrier", d?.Action == "Eukrasian Prognosis", Show(d));
            foreach (var m in shieldParty.Members) m.Statuses["Eukrasian Prognosis"] = 10;
            Check("an observed barrier covering the hit prevents a duplicate", HealPlanner.Decide(shieldParty, sageKit, true) == null, "duplicate");
            foreach (var m in shieldParty.Members) m.Statuses["Eukrasian Prognosis"] = 1;
            Check("a barrier expiring before the hit permits a replacement", HealPlanner.Decide(shieldParty, sageKit, true)?.Action == "Eukrasian Prognosis", "nothing");
            var cross = State(party);
            cross.Ready = shieldParty.Ready;
            var verified = new IncomingHit { In = 4, Weight = 0.45, Taken = true };
            cross.Incoming.Add(verified);
            foreach (var m in cross.Members) { m.Statuses["Holos"] = 12; verified.ConfirmedEffects[m.Key] = "Holos"; }
            Check("review: confirmed other raidwide mit avoids safe duplicate proactive barrier", HealPlanner.Decide(cross, sageKit, true) == null, Show(HealPlanner.Decide(cross, sageKit, true)));
            verified.Weight = 0.8;
            Check("review: confirmed other raidwide mit cannot hide projected emergency", HealPlanner.Decide(cross, sageKit, true)?.Action == "Eukrasian Prognosis", "nothing");
            verified.Weight = 0.45; cross.Members[1].Statuses["Holos"] = 1;
            Check("review: if one required member's effect expires, keep proactive fallback", HealPlanner.Decide(cross, sageKit, true)?.Action == "Eukrasian Prognosis", "nothing");
            cross.Members[1].Statuses["Holos"] = 12; verified.ConfirmedEffects.Clear(); verified.Planned = true;
            Check("review: legacy plan-only is not confirmed evidence", HealPlanner.Decide(cross, sageKit, true)?.Action == "Eukrasian Prognosis", "nothing");
            var legacy = TimelineHitWire.Legacy(new float[] { 4, 2, 0.45f, 4, 1 });
            Check("review: wire legacy bit never becomes confirmed evidence", legacy.Count == 1 && legacy[0].Planned && legacy[0].ConfirmedEffects.Count == 0, "legacy promoted");
            var v2 = TimelineHitWire.Versioned(new[] { "3.2", "1", "0.8", "1", "{\"p3\":\"Temperance\"}" });
            Check("review: wire confirmed buster keeps exact actor and status", v2.Count == 1 && v2[0].WeightFromTable && v2[0].Targets.SequenceEqual(new[] { "p3" }) && v2[0].ConfirmedEffects["p3"] == "Temperance", "wrong identity");
            var malformed = TimelineHitWire.Versioned(new[] { "4", "2", "0.45", "4", "bad json" });
            Check("review: malformed evidence preserves hit timing without confirmation", malformed.Count == 1 && malformed[0].ConfirmedEffects.Count == 0, "bad fallback");
            verified.In = 0.5; verified.Weight = 0.55; cross.Ready = (n, _) => n == "Prognosis";
            foreach (var m in cross.Members) verified.ConfirmedEffects[m.Key] = "Holos";
            Check("review: verified mitigation never suppresses the ordinary post-hit recovery", HealPlanner.Decide(cross, sageKit, true) is { Action: "Prognosis", AfterHit: true }, "post-hit recovery vetoed");
        }
        // 4. Live: which slot a heal takes from damage, and what's already on its way.
        {
            double Cast(string n) => data.TryGetValue(n, out var a) ? a.Cast : 0;
            string ShowSlot(HealSlot? x) => x == null ? "damage" : $"{(x.Hold ? $"hold {x.Wait:0.0}s for " : "")}{Show(x.Do)}";
            Func<string, HealMember?, bool> Only(params string[] n) => (a, _) => n.Contains(a);
            HealState Hurt(double low) => State(("me", "WHM", HealRole.Healer, 1), ("p1", "SAM", HealRole.Dps, low), ("p2", "MCH", HealRole.Dps, 1), ("p3", "PLD", HealRole.Tank, 1));

            var c = HealArbiter.Choose(State(party), kit, true, 0.3, 0, 0, Cast);
            Check("full party: the GCD is damage's", c == null, ShowSlot(c));
            c = HealArbiter.Choose(Hurt(0.5), kit, true, 0.3, 0, 0, Cast);
            Check("one at 50%: the GCD is a heal's", c is { Hold: false, Do.Gcd: true } && c.Do.Target?.Key == "p1", ShowSlot(c));
            var s = Hurt(0.5); s.Ready = Only("Tetragrammaton");
            c = HealArbiter.Choose(s, kit, false, 1.5, 0, 2, Cast);
            Check("...and a weave slot an off-GCD heal's", c?.Do.Action == "Tetragrammaton", ShowSlot(c));
            c = HealArbiter.Choose(s, kit, false, 0.6, 0, 1, Cast);
            Check("no weave that would clip the GCD", c == null, ShowSlot(c));
            c = HealArbiter.Choose(s, kit, false, 1.0, 0, 0, Cast);
            Check("Mit Planner's weave stays free at 50%", c == null, ShowSlot(c));
            c = HealArbiter.Choose(s, kit, true, 0, 0, 0, Cast);
            Check("at 50% an off-GCD heal doesn't push the GCD back", c == null, ShowSlot(c));
            c = HealArbiter.Choose(s, kit, true, 0, 1, 0, Cast);
            Check("...unless the GCD is idle anyway", c?.Do.Action == "Tetragrammaton", ShowSlot(c));
            s = Hurt(0.1); s.Ready = Only("Benediction", "Cure II");
            c = HealArbiter.Choose(s, kit, true, 0.2, 0, 0, Cast);
            Check("one at 10% in a GCD slot: Benediction now, before a 2 s cast", c?.Do.Action == "Benediction", ShowSlot(c));

            // A raid-wide 1.4 s off: an instant heal waits for it, a cast starts so it ends after it.
            HealState Before(params string[] ready)
            {
                var b = State(party); b.Ready = Only(ready);
                b.Incoming.Add(new IncomingHit { In = 1.4, Weight = 0.45, Taken = true, Name = "Raid-wide", LandsAt = 11.4 });
                return b;
            }
            c = HealArbiter.Choose(Before("Afflatus Rapture"), kit, true, 0, 0, 0, Cast);
            Check("raid-wide in 1.4 s: Rapture holds the slot until it lands", c is { Hold: true, Do.Action: "Afflatus Rapture" } && Math.Abs(c.Wait - 1.6) < 0.05, ShowSlot(c));
            c = HealArbiter.Choose(Before("Medica II"), kit, true, 0, 0, 0, Cast);
            Check("...Medica II's cast starts now", c is { Hold: false, Do.Action: "Medica II" }, ShowSlot(c));

            // Pressed, HP not showing it yet: no second heal; once the time is up without it, again.
            var cr = new HealCredits();
            s = Hurt(0.5); s.Ready = Only("Tetragrammaton");
            var first = HealPlanner.Decide(s, kit, false)!;
            cr.Pressed(first, kit, s, 0, 100);
            var again = Hurt(0.5); again.Ready = Only("Tetragrammaton"); cr.Apply(again, kit, 100.7);
            var d = HealPlanner.Decide(again, kit, false);
            Check("no second Tetragrammaton before the first one shows", d == null, Show(d));
            again = Hurt(0.5); again.Ready = Only("Tetragrammaton"); cr.Apply(again, kit, 102);
            d = HealPlanner.Decide(again, kit, false);
            Check("...but it's called again if it never landed", d?.Action == "Tetragrammaton", Show(d));
            cr = new HealCredits(); cr.Pressed(first, kit, s, 0, 100);
            again = Hurt(0.75); cr.Apply(again, kit, 101);
            Check("a heal that shows isn't counted twice", Math.Abs(again.Members[1].Frac - 0.75) < 0.001, $"{again.Members[1].Frac:0.00}");

            // Swallowed (the owner's Dec 26 run, Devour): heals go out, the HP stays. After two they're left out, then tried again.
            cr = new HealCredits();
            HealState At(double f, double t) { var h = Hurt(f); h.Ready = Only("Tetragrammaton"); cr.Apply(h, kit, t); return h; }
            void Heal(HealState h, double t) { if (HealPlanner.Decide(h, kit, false) is { } x) cr.Pressed(x, kit, h, 0, t); }
            Heal(At(0.5, 100), 100); At(0.5, 100.2); At(0.5, 101.4);
            var swallowed = At(0.51, 101.6);
            Check("one heal that did nothing: another try", swallowed.Members.Any(m => m.Key == "p1"), "left out already");
            Heal(swallowed, 101.6); At(0.51, 101.8); At(0.51, 103);
            Check("two that did nothing: left out", At(0.51, 103.2).Members.All(m => m.Key != "p1"), "still there");
            Check("...and back after a while", At(0.51, 109.5).Members.Any(m => m.Key == "p1"), "still left out");
            cr = new HealCredits();
            Heal(At(0.5, 100), 100); At(0.5, 100.2); At(0.8, 101); At(0.4, 101.2);
            Heal(At(0.4, 102), 102); At(0.4, 102.2); At(0.7, 103); At(0.3, 103.2);
            Check("healed, then hit again: never left out", At(0.3, 104).Members.Any(m => m.Key == "p1"), "left out");
            cr = new HealCredits(); cr.Pressed(new HealDecision("Temperance", null, null, "", false, true), kit, s, 0, 100);
            again = State(("me", "WHM", HealRole.Healer, 0.5), ("p1", "SAM", HealRole.Dps, 0.5), ("p2", "MCH", HealRole.Dps, 0.5), ("p3", "PLD", HealRole.Tank, 0.5));
            again.Ready = Only("Asylum", "Liturgy of the Bell"); cr.Apply(again, kit, 101);
            d = HealPlanner.Decide(again, kit, false);
            Check("no second group tool right after one", d == null, Show(d));

            // Mit Planner's Helios Conjunction just went out and its regen doesn't show yet (the owner's Dec 26 run: a second one 2.5 s later).
            var astro = Data.Job("AST").Heals!;
            HealState Hit() { var h = State(("me", "AST", HealRole.Healer, 0.6), ("p1", "SAM", HealRole.Dps, 0.6), ("p2", "MCH", HealRole.Dps, 0.6), ("p3", "PLD", HealRole.Tank, 0.6)); h.Ready = Only("Aspected Helios"); return h; }
            d = HealPlanner.Decide(Hit(), astro, true);
            Check("a hurt party gets Aspected Helios", d?.Action == "Aspected Helios", Show(d));
            cr = new HealCredits(); cr.Other(astro.Entries.First(e => e.Action == "Aspected Helios"), astro, Hit(), 1.5, 100);
            again = Hit(); cr.Apply(again, astro, 102);
            d = HealPlanner.Decide(again, astro, true);
            Check("...not a second one while the plan's isn't showing yet", d == null, Show(d));

            // Esuna: when no one is in danger.
            s = State(party); s.Members[2].Cleansable = true;
            d = HealPlanner.Decide(s, kit, true);
            Check("a removable debuff gets Esuna", d?.Action == "Esuna" && d.Target?.Key == "p2", Show(d));
            s = Hurt(0.1); s.Members[2].Cleansable = true;
            d = HealPlanner.Decide(s, kit, true);
            Check("...not while someone is at 10%", d != null && d.Action != "Esuna", Show(d));

            // Sage: Eukrasia first, one step early; the tank's barrier between pulls in dungeons only.
            var sge = Data.Job("SGE").Heals!;
            HealState Pulls(int n)
            {
                var b = State(Enumerable.Range(0, n).Select(i => (i == 0 ? "me" : $"p{i}", i == 1 ? "PLD" : i == 0 ? "SGE" : "SAM", i == 1 ? HealRole.Tank : i == 0 ? HealRole.Healer : HealRole.Dps, 1.0)).ToArray());
                b.InCombat = false; b.Members[1].Statuses["Kardion"] = 0;
                return b;
            }
            d = HealPlanner.Decide(Pulls(4), sge, true);
            Check("Sage between pulls: Eukrasia then the tank's barrier", d is { Via: "Eukrasia", Action: "Eukrasian Diagnosis" } && d.Target?.Key == "p1", Show(d));
            d = HealPlanner.Decide(Pulls(8), sge, true);
            Check("...not in an 8-player group", d == null, Show(d));

            // What the damage planner may spend.
            string Kept(string job, double gauge, double refill) => string.Join(", ", HealArbiter.Kept(Data.Job(job).Heals!, _ => gauge, _ => refill));
            Check("Scholar keeps Aetherflow for heals", Kept("SCH", 3, 40).Contains("Energy Drain"), Kept("SCH", 3, 40));
            Check("...and drains what's left when it comes back", !Kept("SCH", 2, 6).Contains("Energy Drain"), Kept("SCH", 2, 6));
            // Mit Planner's plan comes before Energy Drain (the owner's Dec 26 run: the last one went 0.5 s before a planned Sacred Soil).
            var flow = Data.Job("SCH").Heals!.Gauges.First(x => x.Name == "Aetherflow");
            bool Needs(int have, double refill, params double[] uses) => CooldownReserve.ShortGauge(flow, have, refill, uses.ToList());
            Check("the last Aetherflow isn't drained half a second before a planned Sacred Soil", Needs(1, 0, 0.5), "drained");
            Check("...nor two of three with two planned uses before the refill", Needs(2, 40, 10, 20) && !Needs(3, 40, 10, 20), "wrong");
            Check("...but it is when it's back in time", !Needs(1, 5, 20), "held");
            var drain = string.Join(", ", HealArbiter.Kept(Data.Job("SCH").Heals!, _ => 1, _ => 0, 0, k => k.Action == "Energy Drain"));
            Check("...and a planned use wins over the refill rule", drain.Contains("Energy Drain") && !Kept("SCH", 1, 0).Contains("Energy Drain"), drain);
            Check("Sage keeps Addersgall under 3", Kept("SGE", 2, 99).Contains("Druochole") && !Kept("SGE", 3, 99).Contains("Druochole"), Kept("SGE", 2, 99));
        }

        // The four the owner asked for on Dec 24: Aetherpact, Seraphism, Lady of Crowns, Synastry.
        {
            HealState Of(string job, double tank, double rest, params string[] ready)
            {
                var acts = Data.Actions(job);
                var s = State(("me", job, HealRole.Healer, rest), ("p1", "SAM", HealRole.Dps, rest), ("p2", "MCH", HealRole.Dps, rest), ("p3", "PLD", HealRole.Tank, tank));
                s.HealHp = n => acts.TryGetValue(n, out var a) ? a.CurePotency * 34 : 0;
                s.Ready = (n, _) => ready.Contains(n);
                s.PetOut = true; s.TankHoldsAggro = true;
                return s;
            }
            var sch = Data.Job("SCH").Heals!;
            HealState Pact(double tank, double gauge, bool linked)
            {
                var s = Of("SCH", tank, 1, linked ? "Dissolve Union" : "Aetherpact", "Lustrate", "Excogitation");
                s.Gauge = n => n == "Faerie" ? gauge : 3;
                s.Linked = linked;
                if (linked) s.Members[3].Statuses["Fey Union"] = 0;
                return s;
            }
            var d = HealPlanner.Decide(Pact(0.85, 50, false), sch, false);
            Check("Aetherpact on the tank at 85%", d?.Action == "Aetherpact" && d.Target?.Key == "p3", Show(d));
            d = HealPlanner.Decide(Pact(0.55, 50, false), sch, false);
            Check("...before Aetherflow heals at 55%", d?.Action == "Aetherpact", Show(d));
            d = HealPlanner.Decide(Pact(0.2, 50, false), sch, false);
            Check("...but a tank at 20% gets a direct heal first", d is { Action: "Lustrate" or "Excogitation" }, Show(d));
            d = HealPlanner.Decide(Pact(0.85, 20, false), sch, false);
            Check("...not with 20 gauge", d == null, Show(d));
            var early = Pact(0.85, 50, false); early.TankHoldsAggro = false;
            d = HealPlanner.Decide(early, sch, false);
            Check("...not before the tank holds aggro", d == null, Show(d));
            d = HealPlanner.Decide(Pact(0.85, 50, true), sch, false);
            Check("Fey Union keeps running at 85%", d == null, Show(d));
            d = HealPlanner.Decide(Pact(1, 50, true), sch, false);
            Check("...and stops on a full tank", d?.Action == "Dissolve Union", Show(d));
            var after = Pact(1, 50, true); after.InCombat = false;
            d = HealPlanner.Decide(after, sch, false);
            Check("...after the pull too", d?.Action == "Dissolve Union", Show(d));

            var s2 = Of("SCH", 0.45, 0.45, "Seraphism");
            d = HealPlanner.Decide(s2, sch, false);
            Check("Seraphism with the party at 45%", d is { Action: "Seraphism", Aoe: true }, Show(d));
            s2.Members[0].Statuses["Dissipation"] = 20;
            d = HealPlanner.Decide(s2, sch, false);
            Check("...not during Dissipation", d == null, Show(d));
            d = HealPlanner.Decide(Of("SCH", 0.45, 1, "Seraphism"), sch, false);
            Check("...not for the tank alone", d == null, Show(d));
            HealState Seraphic(double frac)
            {
                var s = Of("SCH", frac, frac, "Succor", "Emergency Tactics");
                s.Moving = true;
                foreach (var m in s.Members) m.Statuses["Galvanize"] = 25;
                s.Members[0].Statuses["Seraphism"] = 15;
                return s;
            }
            d = HealPlanner.Decide(Seraphic(0.6), sch, true);
            Check("during it: Accession while moving, barriers up or not", d?.Action == "Succor", Show(d));
            d = HealPlanner.Decide(Seraphic(0.6), sch, false);
            Check("...with Emergency Tactics first", d?.Action == "Emergency Tactics", Show(d));
            d = HealPlanner.Decide(Seraphic(0.9), sch, true);
            Check("...and damage again at 90%", d == null, Show(d));

            var ast = Data.Job("AST").Heals!;
            d = HealPlanner.Decide(Of("AST", 0.7, 0.7, "Lady of Crowns"), ast, false);
            Check("Lady of Crowns with the party at 70%", d is { Action: "Lady of Crowns", Aoe: true }, Show(d));
            var card = Of("AST", 0.9, 0.9, "Lady of Crowns"); card.ReadyIn = _ => 30;
            d = HealPlanner.Decide(card, ast, false);
            Check("...kept at 90%", d == null, Show(d));
            card.ReadyIn = _ => 3;
            d = HealPlanner.Decide(card, ast, false);
            Check("...unless the next draw would replace it", d?.Action == "Lady of Crowns", Show(d));

            d = HealPlanner.Decide(Of("AST", 0.5, 1, "Synastry", "Benefic II"), ast, false);
            Check("Synastry on the tank before a GCD heal", d?.Action == "Synastry" && d.Target?.Key == "p3", Show(d));
            var other = Of("AST", 0.55, 1, "Synastry", "Benefic II"); other.Members[1].Hp = 0.4 * other.Members[1].MaxHp;
            d = HealPlanner.Decide(other, ast, false);
            Check("...also when the heal is for someone else", d?.Action == "Synastry" && d.Target?.Key == "p3", Show(d));
            d = HealPlanner.Decide(Of("AST", 0.5, 1, "Synastry"), ast, false);
            Check("...not without a GCD heal to copy", d == null, Show(d));
            other.Members[3].Hp = other.Members[3].MaxHp;
            d = HealPlanner.Decide(other, ast, false);
            Check("...nor on a healthy tank", d == null, Show(d));
        }
        // 0.44.0, from the owner's Dec 24 alliance raid as Astrologian (numbers rounded from its log).
        {
            var ast = Data.Job("AST").Heals!;
            var acts = Data.Actions("AST");
            HealState Party(double tank, double sam, double mch, double sge, params string[] ready)
            {
                var s = State(("me", "AST", HealRole.Healer, 1), ("p1", "SAM", HealRole.Dps, sam), ("p2", "MCH", HealRole.Dps, mch), ("p3", "DRK", HealRole.Tank, tank), ("p4", "SGE", HealRole.Healer, sge));
                s.HealHp = n => acts.TryGetValue(n, out var a) ? a.CurePotency * 34 : 0;
                s.Ready = (n, _) => ready.Contains(n);
                s.ReadyIn = _ => 30;
                return s;
            }
            // Another healer in the party is no reason to hold back...
            var d = HealPlanner.Decide(Party(1, 1, 0.55, 1, "Benefic II"), ast, true);
            Check("a second healer in the party: 55% still gets a GCD heal", d?.Action == "Benefic II" && d.Target?.Key == "p2", Show(d));
            d = HealPlanner.Decide(Party(1, 1, 1, 0.36, "Benefic II"), ast, true);
            Check("...and so does the Sage at 36%", d?.Target?.Key == "p4", Show(d));
            // ...only a heal they're casting that covers it.
            HealDecision? With(HealState s, double hp, double at, double seenUntil, params string[] on)
            {
                var casts = new HealCasts();
                var from = s.Members.Where(m => on.Contains(m.Key)).ToList();
                for (var t = 0.0; t <= seenUntil + 0.001; t += 0.1) casts.Casting("SGE", 1, "Diagnosis", hp, from, 1.5 - t, t);
                casts.Apply(s, ast, at);
                return HealPlanner.Decide(s, ast, true);
            }
            d = With(Party(1, 1, 0.55, 1, "Benefic II"), 20000, 0.5, 0.5, "p2");
            Check("the other healer is casting one that covers it: ours waits", d == null, Show(d));
            d = With(Party(1, 1, 0.55, 1, "Benefic II"), 20000, 2.0, 1.5, "p2");
            Check("...also just after its cast, before the HP shows", d == null, Show(d));
            d = With(Party(1, 1, 0.55, 1, "Benefic II"), 5000, 0.5, 0.5, "p2");
            Check("...but not for one that's too small", d?.Target?.Key == "p2", Show(d));
            d = With(Party(1, 1, 0.55, 1, "Benefic II"), 20000, 0.5, 0.5, "p1");
            Check("...nor for one on somebody else", d?.Target?.Key == "p2", Show(d));
            // Same-job co-healers are separate actors, not overwritten by the last cast.
            var both = Party(1, 0.55, 0.55, 1, "Benefic II");
            var two = new HealCasts();
            two.Casting("sge1", 1, "Diagnosis", 20000, both.Members.Where(m => m.Key == "p1"), 1, 1, "SGE");
            two.Casting("sge2", 1, "Diagnosis", 20000, both.Members.Where(m => m.Key == "p2"), 1, 1, "SGE");
            two.Apply(both, ast, 1);
            Check("two same-job co-healers keep independent recipients", both.Members[1].Frac > 0.79 && both.Members[2].Frac > 0.79, "one overwritten");
            var moved = Party(1, 0.55, 0.55, 1, "Benefic II");
            two.Casting("sge1", 1, "Diagnosis", 20000, moved.Members.Where(m => m.Key == "p2"), 0.8, 1.2, "SGE");
            two.Absent("sge2", 1.2, dead: true);
            two.Apply(moved, ast, 1.2);
            Check("range/recipient changes and dead co-healer remove obsolete credit", Math.Abs(moved.Members[1].Frac - 0.55) < 0.001 && moved.Members[2].Frac > 0.79, "stale credit");
            var interrupted = Party(1, 1, 0.55, 1, "Benefic II");
            two.Absent("sge1", 1.3);
            two.Apply(interrupted, ast, 1.3);
            Check("early interruption removes forecast immediately", Math.Abs(interrupted.Members[2].Frac - 0.55) < 0.001, "stale forecast");
            var incoming = Party(1, 1, 0.55, 1, "Benefic II");
            incoming.Incoming.Add(new IncomingHit { In = 0.6, Weight = 0.75, Targets = { "p2" } });
            two.Casting("sge1", 1, "Diagnosis", 20000, incoming.Members.Where(m => m.Key == "p2"), 1.2, 2, "SGE");
            two.Apply(incoming, ast, 2);
            Check("a co-healer cast landing after an incoming hit cannot pre-credit its HP", Math.Abs(incoming.Members[2].Frac - 0.55) < 0.001, "credited too early");
            var aimedOnly = Party(0.55, 1, 0.55, 1, "Benefic II");
            var watch = new HitWatch();
            watch.Casting(2, 777, "p3", 0.6, 2, "unknown boss buster", boss: true);
            aimedOnly.Aimed = watch.Aimed(2, new[] { "p3" });
            aimedOnly.Incoming = watch.Incoming(2, aimedOnly.Members.Select(m => m.Key).ToList());
            var co = new HealCasts();
            co.Casting("sge1", 1, "Diagnosis", 20000, aimedOnly.Members.Where(m => m.Key is "p3" or "p2"), 1.2, 2, "SGE");
            co.Apply(aimedOnly, ast, 2);
            Check("review: first-seen aimed buster with no timeline prevents a late co-heal credit on only its target", aimedOnly.Incoming.Count == 0 && aimedOnly.Aimed.Count == 1 && aimedOnly.Aimed[0].Unseen && Math.Abs(aimedOnly.Members[3].Frac - 0.55) < 0.001 && aimedOnly.Members[2].Frac > 0.79, $"tank {aimedOnly.Members[3].Frac:0.00}, safe {aimedOnly.Members[2].Frac:0.00}");
            var ampleTime = Party(0.55, 1, 0.55, 1, "Benefic II");
            var watchLater = new HitWatch();
            watchLater.Casting(2, 778, "p3", 3.5, 2, "later unknown boss buster", boss: true);
            ampleTime.Aimed = watchLater.Aimed(2, new[] { "p3" });
            ampleTime.Incoming = watchLater.Incoming(2, ampleTime.Members.Select(m => m.Key).ToList());
            co.Clear(); co.Casting("sge1", 1, "Diagnosis", 20000, ampleTime.Members.Where(m => m.Key is "p2" or "p3"), 1.2, 2, "SGE");
            co.Apply(ampleTime, ast, 2);
            Check("review: first-seen aimed hit after completion and display permits co-heal credit", ampleTime.Aimed.Count == 1 && ampleTime.Members[3].Frac > 0.79 && ampleTime.Members[2].Frac > 0.79, "premature veto");
            var partial = Party(1, 1, 0.675, 1, "Benefic II"); // 10k HP already seen from the 20k estimate
            two.Casting("sge1", 1, "Diagnosis", 20000, incoming.Members.Where(m => m.Key == "p2"), 0.1, 3.1, "SGE");
            two.Apply(partial, ast, 3.3);
            Check("partly visible co-heal only credits its remaining HP", Math.Abs(partial.Members[2].Frac - 0.8) < 0.001, $"{partial.Members[2].Frac:0.00}");
            d = With(Party(1, 1, 0.55, 1, "Benefic II"), 20000, 1.1, 0.5, "p2");
            Check("...nor for one they broke off", d?.Target?.Key == "p2", Show(d));
            d = With(Party(1, 1, 0.2, 1, "Benefic II"), 40000, 0.5, 0.5, "p2");
            Check("someone at 20% gets ours as well", d?.Target?.Key == "p2", Show(d));

            // A regen or barrier that's been cast but isn't showing: not cast again.
            foreach (var (job, action) in new[] { ("AST", "Aspected Helios"), ("WHM", "Medica II"), ("SCH", "Succor"), ("SGE", "Eukrasian Prognosis") })
            {
                var k = Data.Job(job).Heals!;
                HealState Low()
                {
                    var s = Party(0.5, 0.4, 0.4, 0.4, action, "Eukrasia", "Helios");
                    s.HealHp = _ => 4000;
                    return s;
                }
                var credits = new HealCredits();
                var first = HealPlanner.Decide(Low(), k, true);
                Check($"{job}: {action} on a hurt party", first?.Action == action, Show(first));
                if (first == null) continue;
                credits.Pressed(first, k, Low(), 1.5, 0);
                var next = Low(); credits.Apply(next, k, 2.4);
                d = HealPlanner.Decide(next, k, true);
                Check($"...not again 2.4 s later{(job == "AST" ? ", a plain Helios instead" : "")}", job == "AST" ? d?.Action == "Helios" : d?.Action != action, Show(d));
            }

            d = HealPlanner.Decide(Party(1, 1, 0.19, 0.34, "Benefic II"), ast, true);
            Check("a DPS at 19% before the healer at 34%", d?.Target?.Key == "p2", Show(d));

            // The owner's White Mage run, Dec 24 (the Unmaking).
            {
                var whm = Data.Job("WHM").Heals!;
                HealState Tank(double tank, double sge, double mp, params string[] ready)
                {
                    var s = Party(tank, 1, 1, sge, ready);
                    s.TankHoldsAggro = true; s.Mp = mp;
                    return s;
                }
                d = HealPlanner.Decide(Tank(0.81, 0.4, 9000, "Regen", "Cure II"), whm, true);
                Check("WHM: the Sage at 40% before Regen on a tank at 81%", d?.Target?.Key == "p4", Show(d));
                d = HealPlanner.Decide(Tank(0.81, 1, 9000, "Regen", "Cure II"), whm, true);
                Check("...with everyone else fine, Regen on the tank", d is { Action: "Regen" } && d.Target?.Key == "p3", Show(d));
                d = HealPlanner.Decide(Tank(0.81, 1, 1500, "Regen", "Cure II"), whm, true);
                Check("...not with 1500 MP", d == null, Show(d));

                HealState Down(double mp, bool swift, double away, bool moving, params string[] ready)
                {
                    var s = Party(1, 1, 1, 1, ready);
                    var m = s.Members.First(x => x.Key == "p1");
                    m.Dead = true; m.DeadFor = 10; m.Hp = 0; m.Distance = away;
                    s.Mp = mp; s.Moving = moving;
                    if (swift) s.Me!.Statuses["Swiftcast"] = 9;
                    return s;
                }
                d = HealPlanner.Decide(Down(9000, true, 10, false, "Raise", "Thin Air"), whm, false);
                Check("Thin Air after Swiftcast, before Raise", d?.Action == "Thin Air", Show(d));
                var hurt = Down(9000, true, 10, false, "Raise", "Thin Air", "Tetragrammaton");
                hurt.Members.First(x => x.Key == "p2").Hp *= 0.5;
                d = HealPlanner.Decide(hurt, whm, false);
                Check("...but a heal off the GCD goes first", d?.Action == "Tetragrammaton", Show(d));
                d = HealPlanner.Decide(Down(400, false, 10, false, "Thin Air", "Swiftcast"), whm, false);
                Check("...and with 400 MP, so the raise can go at all", d?.Action == "Thin Air", Show(d));
                d = HealPlanner.Decide(Down(9000, false, 10, true, "Raise", "Swiftcast"), whm, false);
                Check("Swiftcast for a raise while walking near the body", d?.Action == "Swiftcast", Show(d));
                d = HealPlanner.Decide(Down(9000, false, 25, true, "Raise", "Swiftcast"), whm, false);
                Check("...not while walking 25 y from it", d == null, Show(d));
                Check("Lucid Dreaming isn't damage's to press at 9858 MP", HealArbiter.Kept(whm, _ => 0, _ => 99, 9858).Contains("Lucid Dreaming") && !HealArbiter.Kept(whm, _ => 0, _ => 99, 7900).Contains("Lucid Dreaming"), "wrong");
            }

            var big = Party(1, 1, 1, 1, "Macrocosmos");
            big.Incoming.Add(new IncomingHit { In = 4, Weight = 0.7, Name = "a big one" });
            Check("Macrocosmos ahead of a big hit, in a GCD slot", HealPlanner.Decide(big, ast, true)?.Action == "Macrocosmos" && HealPlanner.Decide(big, ast, false) == null, Show(HealPlanner.Decide(big, ast, true)));

            HealState Cards(double sam, double drawIn) { var s = Party(1, sam, 1, 1, "Play II", "Play III"); s.ReadyIn = _ => drawIn; return s; }
            Check("a full party 30 s before the draw keeps its cards", HealPlanner.Decide(Cards(1, 30), ast, false) == null, Show(HealPlanner.Decide(Cards(1, 30), ast, false)));
            d = HealPlanner.Decide(Cards(1, 10), ast, false);
            Check("...10 s before it they go on the tank", d is { Action: "Play II" } && d.Target?.Key == "p3", Show(d));
            d = HealPlanner.Decide(Cards(0.6, 10), ast, false);
            Check("...or on whoever is hurt", d?.Target?.Key == "p1", Show(d));
            d = HealPlanner.Decide(Cards(0.6, 30), ast, false);
            Check("the Spire or the Ewer on a hurt DPS any time", d is { Action: "Play III" } && d.Target?.Key == "p1", Show(d));
        }
        // A kit entry in the wrong kind of slot is refused every time (Macrocosmos until 0.44.0).
        foreach (var job in new[] { "WHM", "SCH", "AST", "SGE" })
        {
            var acts = Data.Actions(job);
            var wrong = Data.Job(job).Heals!.Entries.Where(e => acts.TryGetValue(e.Action, out var a) && e.Gcd != (a.CdGroup == 58 || a.CdGroup2 == 58)).Select(e => e.Action).ToList();
            Check($"{job}: every heal is in its kind of slot", wrong.Count == 0, string.Join(", ", wrong));
        }
        return fails > 0;
    }
}
