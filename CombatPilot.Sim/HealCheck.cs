using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using CombatPilot.Engine.Healing;
using MitPlanner;

namespace CombatPilot.Sim;

/// <summary>
/// dotnet run --project CombatPilot.Sim -- heal-check [JOB]
///
/// The heal planner's look-ahead (Pre layer) on the current savage and extreme fights, offline: Mit Planner's
/// bundled timelines and hit table (public FFLogs top kills) feed a crude party of 8 at level 100. Each
/// tank buster and raid-wide lands for raw share x taken share of max HP ([Estimate] 0.4 / 0.65); our healer
/// alone acts (no co-healer, no Mit Planner plan, no regen from anyone else), so it's harder than a real pull.
/// Reported per fight: heavy hits (25%+ raw), how many got a barrier or top-up from the planner ahead of the
/// hit, the lowest anyone was left on, and deaths from hits that weren't one-shots; then the same with the
/// look-ahead off, to show what it adds. Report only (not a CI gate): the party model is too rough for one.
/// </summary>
public static class HealCheck
{
    public static readonly uint[] Fights = { 1321, 1323, 1325, 1327, 1362, 1308, 1306, 1296, 1271 };
    private const double TankHp = 300_000, OtherHp = 190_000;
    private static bool Trace => Environment.GetEnvironmentVariable("HEAL_TRACE") == "1";

    public static int Run(string? onlyJob)
    {
        var root = Data.Root();
        var fights = LoadFights(root).Where(f => Fights.Contains(f.Fight.TerritoryId)).ToList();
        var weights = HitWeights.Parse(File.ReadAllText(Path.Combine(root, "MitPlanner", "Data", "hitweights.json")));
        var jobs = onlyJob != null ? new[] { onlyJob } : new[] { "WHM", "SCH", "AST", "SGE" };
        Console.WriteLine("| Fight | Job | Heavy hits | Barrier/top-up ahead | Lowest after a hit | Deaths (not one-shots) | Look-ahead off: lowest / deaths |");
        Console.WriteLine("|---|---|---|---|---|---|---|");
        foreach (var (fight, text) in fights.OrderBy(f => Array.IndexOf(Fights, f.Fight.TerritoryId)))
        {
            var timeline = Timeline.Parse(fight.Name, text);
            MechanicType Tag(string label) => fight.DefaultTags.TryGetValue(label, out var t) ? t : MechanicType.Other;
            foreach (var (label, type) in weights.DerivedTags(fight.TerritoryId, timeline, Tag,
                         label => CuratedFights.ByTerritory.TryGetValue(fight.TerritoryId, out var c) && c.Tags.ContainsKey(label)))
                fight.DefaultTags[label] = type;
            var hits = timeline.Events.Where(e => !e.Hidden && Tag(e.Label) is MechanicType.TankBuster or MechanicType.SharedTankBuster or MechanicType.Raidwide or MechanicType.Stack)
                .Where(e => e.Time > 0 && e.Time < 900)
                .Select(e =>
                {
                    var t = Tag(e.Label);
                    var w = weights.For(fight.TerritoryId, timeline, e);
                    return (e.Time, Name: e.Label, Kind: t, Raw: (double)(w?.Raw ?? HitWeights.Default(t, fight)), Targets: (int)Math.Round(w?.Targets ?? 0));
                })
                .GroupBy(h => (Math.Round(h.Time, 1), h.Name)).Select(g => g.First()).OrderBy(h => h.Time).ToList();
            foreach (var job in jobs)
            {
                var on = Simulate(job, hits, true);
                var off = Simulate(job, hits, false);
                Console.WriteLine($"| {fight.Name} | {job} | {on.Heavy} | {on.Covered} ({(on.Heavy > 0 ? 100.0 * on.Covered / on.Heavy : 0):0}%) | {on.Lowest * 100:0}% | {on.Deaths} | {off.Lowest * 100:0}% / {off.Deaths} |");
            }
        }
        return 0;
    }

    private sealed record Outcome(int Heavy, int Covered, double Lowest, int Deaths);

    private static Outcome Simulate(string job, List<(float Time, string Name, MechanicType Kind, double Raw, int Targets)> hits, bool lookAhead)
    {
        var def = Data.Job(job);
        var kit = def.Heals!;
        var data = Data.Actions(job);
        var co = job is "WHM" or "AST" ? "SGE" : "WHM";
        var party = new List<HealMember>
        {
            new() { Key = "mt", Job = "PLD", Role = HealRole.Tank, MaxHp = TankHp },
            new() { Key = "ot", Job = "WAR", Role = HealRole.Tank, MaxHp = TankHp },
            new() { Key = "me", Job = job, Role = HealRole.Healer, IsMe = true, MaxHp = OtherHp },
            new() { Key = "h2", Job = co, Role = HealRole.Healer, MaxHp = OtherHp },
        };
        foreach (var (k, j) in new[] { ("d1", "DRG"), ("d2", "SAM"), ("d3", "BRD"), ("d4", "BLM") })
            party.Add(new HealMember { Key = k, Job = j, Role = HealRole.Dps, MaxHp = OtherHp });
        foreach (var m in party) { m.Hp = m.MaxHp; m.Distance = m.Role == HealRole.Tank ? 8 : 5; }
        var k1 = HealPlanner.HpPerPotency(100, OtherHp);
        var cd = new Dictionary<string, double>();
        var charges = new Dictionary<string, (int N, double Next)>();
        var gauge = kit.Gauges.ToDictionary(g => g.Name, g => (double)g.Start);
        var statusUntil = new Dictionary<(string, string), double>();
        double nextGcd = 0, mp = 10000;
        int weaves = 0, heavy = 0, covered = 0, deaths = 0;
        var lowest = 1.0;
        var preFor = new HashSet<int>();
        var deadAt = new Dictionary<string, double>();
        var hots = new List<(HealMember M, double PerStep, double Until)>();
        var hi = 0;
        var end = hits.Count > 0 ? hits[^1].Time + 5 : 0;
        // Heals held for right after a hit (HealDecision.After), and the hits already answered that way.
        var held = new List<(double At, HealDecision D, ActionData Ad, HealEntry? Entry)>();
        var answered = new HashSet<int>();
        double tNow = 0;

        bool Ready(string name)
        {
            if (!data.TryGetValue(name, out var a) || a.Level > 100) return false;
            var max = a.ChargesFor(100) ?? a.MaxCharges;
            if (max > 1 && charges.TryGetValue(name, out var c) && c.N <= 0) return false;
            if (max <= 1 && cd.TryGetValue(name, out var u) && u > 0) return false;
            var ge = kit.Entries.FirstOrDefault(e => e.Action == name && e.Gauge != null && e.Kind != "gauge");
            if (ge != null && gauge.GetValueOrDefault(ge.Gauge!) < 1) return false;
            return a.MpCost <= mp;
        }

        for (double t = 0; t <= end; t += 0.5)
        {
            tNow = t;
            foreach (var key in cd.Keys.ToList()) cd[key] = Math.Max(0, cd[key] - 0.5);
            foreach (var key in charges.Keys.ToList())
            {
                var c = charges[key];
                var max = data[key].ChargesFor(100) ?? data[key].MaxCharges;
                while (c.N < max && t >= c.Next) { c.N++; c.Next += data[key].RecastFor(100); }
                charges[key] = c;
            }
            foreach (var g in kit.Gauges) gauge[g.Name] = g.RefillAll ? (t % g.Every < 0.5 && t > 0 ? g.Max : gauge[g.Name]) : Math.Min(g.Max, gauge[g.Name] + 0.5 / g.Every);
            mp = Math.Min(10000, mp + 100);
            hots.RemoveAll(h => t > h.Until);
            foreach (var h in hots) if (!h.M.Dead) h.M.Hp = Math.Min(h.M.MaxHp, h.M.Hp + h.PerStep);
            // Everyone else's healing [Estimate]: the co-healer and regen bring 4% of max HP a second back; a
            // death is raised 10 s later at half HP, so one bad hit doesn't end the run.
            foreach (var m in party)
            {
                if (m.Dead) { if (t - deadAt.GetValueOrDefault(m.Key) >= 10) { m.Dead = false; m.Hp = m.MaxHp / 2; } continue; }
                m.Hp = Math.Min(m.MaxHp, m.Hp + 0.02 * m.MaxHp);
            }
            foreach (var m in party)
            {
                foreach (var key in statusUntil.Keys.Where(x => x.Item1 == m.Key).ToList())
                    if (t >= statusUntil[key]) { statusUntil.Remove(key); m.Statuses.Remove(key.Item2); }
                    else m.Statuses[key.Item2] = statusUntil[key] - t;
            }

            // Hits landing now.
            while (hi < hits.Count && hits[hi].Time <= t)
            {
                var h = hits[hi];
                var buster = h.Kind is MechanicType.TankBuster or MechanicType.SharedTankBuster;
                var taken = h.Raw * (buster ? kit.Rules.BusterTaken : kit.Rules.RaidwideTaken);
                // A raid-wide hits everyone; a hit the table saw on fewer (spreads, stacks) hits that many, non-tanks first.
                var n = h.Targets is > 0 and < 8 ? h.Targets : 8;
                var who = h.Kind == MechanicType.TankBuster ? party.Take(1) : h.Kind == MechanicType.SharedTankBuster ? party.Take(2)
                    : n >= 8 ? party.AsEnumerable() : party.OrderBy(m => m.Role == HealRole.Tank ? 1 : 0).Take(n);
                if (h.Raw >= 0.25) { heavy++; if (preFor.Contains(hi)) covered++; }
                if (Trace) Console.WriteLine($"  {t,6:0.0} HIT {h.Name} {h.Kind} raw {h.Raw:0.00} | " + string.Join(" ", party.Select(m => $"{m.Key}:{(m.Dead ? "dead" : $"{m.Frac * 100:0}")}")));
                foreach (var m in who.Where(m => !m.Dead))
                {
                    var dmg = taken * m.MaxHp;
                    var absorbed = Math.Min(m.Shield, dmg);
                    m.Shield -= absorbed;
                    m.Hp -= dmg - absorbed;
                    if (m.Hp <= 0)
                    {
                        m.Hp = 0; m.Dead = true; deadAt[m.Key] = t;
                        if (taken < 1) deaths++;
                    }
                    else lowest = Math.Min(lowest, m.Hp / m.MaxHp);
                }
                hi++;
            }
            // Heals held for right after a hit (HealDecision.After) go out once it has landed.
            foreach (var hd in held.Where(x => x.At <= t).ToList()) { held.Remove(hd); Land(hd.D, hd.Ad, hd.Entry); }

            var s = new HealState
            {
                Members = party, InCombat = true, InDuty = true, Mp = mp,
                Ready = (n, _) => Ready(n), Gauge = g => gauge.TryGetValue(g, out var v) ? Math.Floor(v) : 99,
                HealHp = n => data.TryGetValue(n, out var a) ? a.CurePotency * k1 : 0, PetOut = true,
            };
            if (lookAhead)
                for (var i = hi; i < hits.Count && hits[i].Time <= t + kit.Rules.PreWindow; i++)
                {
                    var h = hits[i];
                    var buster = h.Kind is MechanicType.TankBuster or MechanicType.SharedTankBuster;
                    s.Incoming.Add(new IncomingHit
                    {
                        In = h.Time - t, Buster = buster, Weight = h.Raw, Name = h.Name, LandsAt = h.Time, Answered = answered.Contains(i),
                        Targets = h.Kind == MechanicType.TankBuster ? new() { "mt" } : h.Kind == MechanicType.SharedTankBuster ? new() { "mt", "ot" }
                            : h.Targets is > 0 and < 8 ? party.OrderBy(m => m.Role == HealRole.Tank ? 1 : 0).Take(h.Targets).Select(m => m.Key).ToList() : new(),
                    });
                }
            var gcd = t >= nextGcd;
            if (!gcd && weaves >= 2) continue;
            var d = HealPlanner.Decide(s, kit, gcd);
            if (gcd) { nextGcd = t + 2.5; weaves = 0; }
            if (d == null) continue;
            if (d.ForHit is { } fh) { var at = hits.FindIndex(hi, x => Math.Abs(x.Time - fh.LandsAt) < 0.01 && x.Name == fh.Name); if (at >= 0) answered.Add(at); }
            if (!gcd) weaves++;
            if (Trace) Console.WriteLine($"  {t,6:0.0} {d.Action} {d.Target?.Key} {d.Reason}");
            if (d.Reason.Contains(" before ") && !d.Reason.StartsWith("before "))
                for (var i = hi; i < hits.Count && hits[i].Time <= t + kit.Rules.PreWindow; i++) preFor.Add(i);
            if (!data.TryGetValue(d.Action, out var ad)) continue;
            var maxC = ad.ChargesFor(100) ?? ad.MaxCharges;
            if (maxC > 1)
            {
                var c = charges.TryGetValue(d.Action, out var x) ? x : (maxC, 0);
                if (c.N == maxC) c.Next = t + ad.RecastFor(100);
                c.N--; charges[d.Action] = c;
            }
            else if (ad.RecastFor(100) > 2.5) cd[d.Action] = ad.RecastFor(100);
            mp -= ad.MpCost;
            var ge = kit.Entries.FirstOrDefault(e => e.Action == d.Action && e.Gauge != null && e.Kind != "gauge");
            if (ge != null) gauge[ge.Gauge!] -= 1;
            var entry = kit.Entries.FirstOrDefault(e => e.Action == d.Action);
            if (d.After > 0) held.Add((t + d.After + 0.1, d, ad, entry));
            else Land(d, ad, entry);
        }
        return new Outcome(heavy, covered, lowest, deaths);

        // Land it: the direct cure, a barrier of 1.8x it for entries that keep a status [Estimate], a regen's whole value.
        void Land(HealDecision d, ActionData ad, HealEntry? entry)
        {
            var t = tNow;
            var targets = d.Target != null ? new List<HealMember> { d.Target } : d.Aoe ? party.Where(m => !m.Dead).ToList() : new();
            foreach (var m in targets)
            {
                m.Hp = Math.Min(m.MaxHp, m.Hp + ad.CurePotency * k1);
                // A regen ticks over its duration (every 3 s in game; spread per half second here).
                if (ad.RegenPotency > 0) hots.Add((m, ad.RegenPotency * k1 / 6, t + ad.RegenSeconds));
                if (entry?.SkipIfStatus is { } st)
                {
                    var name = st.Split('|')[0];
                    if (ad.RegenPotency <= 0) m.Shield = Math.Max(m.Shield, 1.8 * ad.CurePotency * k1);
                    m.Statuses[name] = 30; statusUntil[(m.Key, name)] = t + 30;
                }
            }
        }
    }

    private sealed class IndexEntry
    {
        public uint territory { get; set; }
        public string zoneKey { get; set; } = "";
        public string path { get; set; } = "";
        public string category { get; set; } = "";
        public Dictionary<string, string> tags { get; set; } = new();
    }

    /// <summary>The bundled cactbot timelines with their tags (as MitPlanner.Check loads them).</summary>
    private static List<(FightDefinition Fight, string Text)> LoadFights(string root)
    {
        var result = new List<(FightDefinition, string)>();
        using var zip = ZipFile.OpenRead(Path.Combine(root, "MitPlanner", "Timelines", "cactbot.zip"));
        string Read(string name)
        {
            using var r = new StreamReader(zip.GetEntry(name)!.Open());
            return r.ReadToEnd();
        }
        foreach (var e in JsonSerializer.Deserialize<List<IndexEntry>>(Read("index.json"))!)
        {
            if (!Fights.Contains(e.territory)) continue;
            var tags = new Dictionary<string, MechanicType>(StringComparer.Ordinal);
            foreach (var (label, type) in e.tags)
                if (Enum.TryParse<MechanicType>(type, out var t)) tags[label] = t;
            if (CuratedFights.ByTerritory.TryGetValue(e.territory, out var curated))
                foreach (var (label, t) in curated.Tags) tags[label] = t;
            var name = Regex.Replace(e.zoneKey, "(?<=[a-z0-9])(?=[A-Z])", " ");
            result.Add((new FightDefinition(e.territory, name, e.category, e.path, tags), Read($"timelines/{e.path}.txt")));
        }
        return result;
    }
}
