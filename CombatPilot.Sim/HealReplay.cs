using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using CombatPilot.Engine.Healing;
using Newtonsoft.Json.Linq;

namespace CombatPilot.Sim;

/// <summary>
/// dotnet run --project CombatPilot.Sim -- heal-replay SGE|WHM|SCH|AST|auto &lt;recorder log .jsonl.gz&gt; [healer slot]
/// ("auto": the kit of the healer you played in that log)
///
/// Plays a Combat Recorder log through the heal planner as if our healer stood where the real one did:
/// party HP, shields, statuses and positions from the log; our own cooldowns and Addersgall kept virtually
/// (a heal it "uses" goes on cooldown; HP stays what the real party had). Prints its calls next to the real
/// healer's heals, how often they line up (within 3 s), overhealing of the real heals, and low-HP moments.
/// </summary>
public static class HealReplay
{
    private static readonly HashSet<string> Tanks = new() { "PLD", "WAR", "DRK", "GNB", "GLA", "MRD" };
    private static readonly HashSet<string> Healers = new() { "WHM", "SCH", "AST", "SGE", "CNJ" };

    private sealed class Ev { public double T; public string Who = ""; public uint Act; public List<string> To = new(); public double Healed, Over, Lowest = 1, Avg = 1; public string Party = ""; }

    public static int Run(string job, string path, string? healerSlot)
    {
        if (job == "auto")
        {
            // The job you played, from the log's first line.
            using var hz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            using var hr = new StreamReader(hz);
            job = (string?)JObject.Parse(hr.ReadLine() ?? "{}")["job"] ?? "SGE";
            if (!Healers.Contains(job)) job = "SGE";
        }
        var def = Data.Job(job);
        if (def.Heals is not { } kit) { Console.Error.WriteLine($"{job}: no heal kit in the job file"); return 2; }
        var data = Data.Actions(job);

        var members = new Dictionary<string, HealMember>();
        var pos = new Dictionary<string, (double X, double Z)>();
        var statusName = new Dictionary<int, string>();
        var expires = new Dictionary<(string Who, string Name), double>();
        string? healer = healerSlot;
        var healerJob = "";
        var level = 100;
        bool inCombat = false, inDuty = false;
        double targetHp = 100, lastT = 0;
        var thpHistory = new Queue<(double T, double Hp)>();
        var actual = new List<Ev>();
        var calls = new List<(double T, HealDecision D, string Who)>();
        var lows = new List<string>();
        var lowSince = new Dictionary<string, double>();

        // Our virtual healer.
        var cdUntil = new Dictionary<string, double>();
        var charges = new Dictionary<string, (int N, double Next)>();
        var gauge = kit.Gauges.ToDictionary(gg => gg.Name, gg => (double)gg.Start);
        var gaugeOf = kit.Entries.Where(x => x.Gauge != null).GroupBy(x => x.Action).ToDictionary(gg => gg.Key, gg => gg.First().Gauge!);
        double nextGcd = 0;
        int weaves = 0;

        void SetParty(JArray party)
        {
            foreach (var p in party)
            {
                var slot = (string)p["slot"]!;
                var j = (string?)p["job"] ?? "";
                if (!members.TryGetValue(slot, out var m)) members[slot] = m = new HealMember { Key = slot };
                m.Job = j;
                m.Role = Tanks.Contains(j) ? HealRole.Tank : Healers.Contains(j) ? HealRole.Healer : HealRole.Dps;
            }
            var gone = members.Keys.Where(k => !party.Any(p => (string)p["slot"]! == k)).ToList();
            foreach (var k in gone) members.Remove(k);
            if (healer == null || !members.ContainsKey(healer))
                healer = members.Values.Where(m => m.Role == HealRole.Healer).Select(m => m.Key)
                    .OrderBy(k => k == "me" ? 0 : 1).FirstOrDefault() ?? healer;
            if (healerJob.Length == 0 && healer != null && members.TryGetValue(healer, out var hj) && hj.Job.Length > 0) healerJob = hj.Job;
        }

        bool Ready(string name, HealMember? who, double t)
        {
            // Level sync: Great Gubal Library at 60 has no Pneuma, Holos or Panhaima.
            if (data.TryGetValue(name, out var lv) && lv.Level > level) return false;
            if (cdUntil.TryGetValue(name, out var u) && t < u)
            {
                if (!charges.TryGetValue(name, out var c) || c.N <= 0) return false;
            }
            if (gaugeOf.TryGetValue(name, out var gname) && gauge.GetValueOrDefault(gname) < 1) return false;
            return true;
        }

        void Use(string name, double t)
        {
            if (gaugeOf.TryGetValue(name, out var gname)) gauge[gname] = gauge.GetValueOrDefault(gname) - 1;
            if (!data.TryGetValue(name, out var a) || a.Recast <= 2.5) return;
            if (a.MaxCharges > 1)
            {
                var c = charges.TryGetValue(name, out var x) ? x : (a.MaxCharges, 0);
                if (c.N == a.MaxCharges) c.Next = t + a.Recast;
                c.N--;
                charges[name] = c;
                if (c.N <= 0) cdUntil[name] = c.Next;
            }
            else cdUntil[name] = t + a.Recast;
        }

        void Step(double t)
        {
            if (healer == null || !members.TryGetValue(healer, out var hm)) return;
            // Charges and Addersgall come back over time.
            foreach (var k in charges.Keys.ToList())
            {
                var c = charges[k];
                var max = data[k].MaxCharges;
                while (c.N < max && t >= c.Next) { c.N++; c.Next += data[k].Recast; }
                charges[k] = c;
            }
            foreach (var gg in kit.Gauges) gauge[gg.Name] = Math.Min(gg.Max, gauge.GetValueOrDefault(gg.Name) + (t - lastT) / gg.Every);
            lastT = t;
            foreach (var (key, until) in expires.ToList())
            {
                if (until > 0 && t > until) { expires.Remove(key); if (members.TryGetValue(key.Who, out var mm)) mm.Statuses.Remove(key.Name); }
                else if (members.TryGetValue(key.Who, out var mm)) mm.Statuses[key.Name] = until <= 0 ? 0 : until - t;
            }
            var hp0 = pos.TryGetValue(healer, out var hpPos) ? hpPos : (0, 0);
            foreach (var m in members.Values)
            {
                m.IsMe = m.Key == healer;
                m.Distance = pos.TryGetValue(m.Key, out var p) ? Math.Sqrt((p.X - hp0.Item1) * (p.X - hp0.Item1) + (p.Z - hp0.Item2) * (p.Z - hp0.Item2)) : 0;
            }
            // Time to kill from the healer's target's HP trend over the last 5 s.
            double ttk = 999;
            if (thpHistory.Count > 1)
            {
                var (t0, h0) = thpHistory.Peek();
                var rate = (h0 - targetHp) / Math.Max(0.5, t - t0);
                if (rate > 0.01) ttk = targetHp / rate;
            }
            var s = new HealState
            {
                Members = members.Values.ToList(), InCombat = inCombat, InDuty = inDuty, MinEnemyTtk = ttk,
                OtherHealer = members.Values.Count(m => m.Role == HealRole.Healer) > 1,
            };
            s.Ready = (n, w) => Ready(n, w, t);
            var gcd = t >= nextGcd;
            if (!gcd && weaves >= 2) return;
            var d = HealPlanner.Decide(s, kit, gcd);
            if (gcd) { nextGcd = t + 2.5; weaves = 0; }
            if (d == null) return;
            if (!gcd) weaves++;
            Use(d.Action, t);
            calls.Add((t, d, d.Target?.Job ?? ""));
            // Our call's own status lands virtually (the real party's HP doesn't change, but Kardion or a
            // shield we "put up" must count, or the upkeep and shield calls repeat every step).
            var up = kit.Upkeep.FirstOrDefault(u => u.Action == d.Action && d.Reason.StartsWith("upkeep"));
            var put = up?.Status ?? kit.Entries.FirstOrDefault(x => x.Action == d.Action)?.SkipIfStatus?.Split('|')[0];
            if (put != null)
            {
                var dur = put == "Kardion" ? 0 : 30.0;
                var radius = kit.Entries.FirstOrDefault(x => x.Action == d.Action)?.Radius ?? 15;
                var who = d.Target != null ? new[] { d.Target } : members.Values.Where(m => m.IsMe || m.Distance <= radius).ToArray();
                foreach (var m in who)
                {
                    if (put == "Kardion") foreach (var o in members.Values) { o.Statuses.Remove(put); expires.Remove((o.Key, put)); }
                    m.Statuses[put] = dur;
                    expires[(m.Key, put)] = dur > 0 ? t + dur : 0;
                }
            }
        }

        using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var rd = new StreamReader(gz);
        string? line;
        double nextStep = 0;
        while ((line = rd.ReadLine()) != null)
        {
            JObject e;
            try { e = JObject.Parse(line); } catch { continue; }
            var t = (double?)e["t"] ?? 0;
            var kind = (string?)e["e"] ?? "";
            while (t >= nextStep) { Step(nextStep); nextStep += 0.5; }
            switch (kind)
            {
                case "head":
                    inDuty = e["cfc"] != null && (int)e["cfc"]! > 0;
                    level = (int?)e["sync"] is > 0 and var sl ? sl : (int?)e["lvl"] ?? 100;
                    if (e["party"] is JArray hp) SetParty(hp);
                    break;
                case "party":
                    if (e["party"] is JArray pp) SetParty(pp);
                    break;
                case "combat": inCombat = (bool?)e["on"] ?? false; break;
                case "def": statusName[(int?)e["st"] ?? 0] = (string?)e["name"] ?? ""; break;
                case "st":
                {
                    var who = (string?)e["who"] ?? "";
                    if (!members.ContainsKey(who)) break;
                    var name = statusName.TryGetValue((int?)e["id"] ?? 0, out var nn) ? nn : $"#{e["id"]}";
                    if ((string?)e["op"] == "-") { expires.Remove((who, name)); members[who].Statuses.Remove(name); }
                    else { var dur = (double?)e["dur"] ?? 0; expires[(who, name)] = dur > 0 ? t + dur : 0; members[who].Statuses[name] = dur; }
                    break;
                }
                case "snap":
                {
                    if (members.TryGetValue("me", out var me))
                    {
                        me.Hp = (double?)e["hp"] ?? me.Hp; me.MaxHp = (double?)e["mhp"] ?? me.MaxHp; me.Shield = (double?)e["sh"] ?? 0;
                        me.Dead = me.Hp <= 0;
                        pos["me"] = ((double?)e["x"] ?? 0, (double?)e["z"] ?? 0);
                    }
                    if (e["thp"] != null)
                    {
                        targetHp = (double)e["thp"]!;
                        thpHistory.Enqueue((t, targetHp));
                        while (thpHistory.Count > 0 && t - thpHistory.Peek().T > 5) thpHistory.Dequeue();
                    }
                    if (e["party"] is JArray party)
                        foreach (var p in party)
                        {
                            var who = (string)p["who"]!;
                            if (!members.TryGetValue(who, out var m)) continue;
                            m.Hp = (double?)p["hp"] ?? m.Hp; m.MaxHp = (double?)p["mhp"] ?? m.MaxHp; m.Shield = (double?)p["sh"] ?? 0;
                            m.Dead = m.Hp <= 0;
                            pos[who] = ((double?)p["x"] ?? 0, (double?)p["z"] ?? 0);
                        }
                    // Low moments: anyone under 40% (shields counted) for a second or more.
                    foreach (var m in members.Values.Where(m => m.MaxHp > 0))
                    {
                        if (!m.Dead && m.Frac < 0.40) { if (!lowSince.ContainsKey(m.Key)) lowSince[m.Key] = t; }
                        else if (lowSince.Remove(m.Key, out var since) && t - since >= 1)
                            lows.Add($"{since,7:0.0}s {m.Job} under 40% for {t - since:0.0}s");
                    }
                    break;
                }
                case "death":
                    lows.Add($"{t,7:0.0}s {members.GetValueOrDefault((string?)e["who"] ?? "")?.Job ?? (string?)e["who"]} DIED");
                    break;
                case "act":
                {
                    if ((string?)e["who"] != healer || e["hits"] is not JArray hits) break;
                    var ev = new Ev { T = t, Who = healer!, Act = (uint?)e["act"] ?? 0 };
                    var alive = members.Values.Where(m => !m.Dead && m.MaxHp > 0).ToList();
                    if (alive.Count > 0) { ev.Lowest = alive.Min(m => m.Frac); ev.Avg = alive.Average(m => m.Frac); }
                    ev.Party = string.Join(" ", alive.Select(m => $"{m.Job}:{m.Frac * 100:0}"));
                    foreach (var h in hits)
                    {
                        if (h["fx"] is not JArray fx) continue;
                        foreach (var f in fx.Where(f => (string?)f["k"] == "heal"))
                        {
                            var v = (double?)f["v"] ?? 0;
                            var pre = (double?)h["hp"] ?? 0;
                            var mhp = (double?)h["mhp"] ?? 0;
                            ev.Healed += v;
                            if (mhp > 0) ev.Over += Math.Max(0, pre + v - mhp);
                            ev.To.Add(members.GetValueOrDefault((string?)h["to"] ?? "")?.Job ?? (string?)h["to"] ?? "");
                        }
                    }
                    if (ev.Healed > 0) actual.Add(ev);
                    break;
                }
            }
        }

        // Report.
        var names = data.ToDictionary(kv => kv.Value.Id, kv => kv.Key);
        Console.WriteLine($"Heal replay ({job} kit, level {level}) of {Path.GetFileName(path)}; real healer: {healer} ({healerJob})");
        var matchedCalls = calls.Count(c => actual.Any(a => Math.Abs(a.T - c.T) <= 3));
        var matchedReal = actual.Count(a => calls.Any(c => Math.Abs(a.T - c.T) <= 3));
        var healed = actual.Sum(a => a.Healed);
        var over = actual.Sum(a => a.Over);
        Console.WriteLine($"Planner calls: {calls.Count} ({matchedCalls} within 3 s of a real heal). Real heals: {actual.Count} " +
                          $"({matchedReal} within 3 s of a planner call). Real overheal: {(healed > 0 ? over / healed * 100 : 0):0}% of {healed:0}.");
        Console.WriteLine("Planner calls by action: " + string.Join(", ", calls.GroupBy(c => c.D.Action).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}")));
        Console.WriteLine("Real heals by action id: " + string.Join(", ", actual.GroupBy(a => a.Act).OrderByDescending(g => g.Count())
            .Select(g => $"{(names.TryGetValue(g.Key, out var n) ? n : $"#{g.Key}")} {g.Count()} ({g.Sum(x => x.Over) / Math.Max(1, g.Sum(x => x.Healed)) * 100:0}% over)")));
        // Where the real healer healed: the lowest member and the party average at the moment (shields counted).
        if (actual.Count > 0)
        {
            string Band(double f) => f >= 0.9 ? "90+" : f >= 0.8 ? "80-90" : f >= 0.7 ? "70-80" : f >= 0.6 ? "60-70" : f >= 0.5 ? "50-60" : "<50";
            var order = new[] { "90+", "80-90", "70-80", "60-70", "50-60", "<50" };
            Console.WriteLine("Real heals by lowest member's HP: " + string.Join(", ", order.Select(b => $"{b} {actual.Count(a => Band(a.Lowest) == b)}")));
            Console.WriteLine("Real heals by party average:     " + string.Join(", ", order.Select(b => $"{b} {actual.Count(a => Band(a.Avg) == b)}")));
        }
        Console.WriteLine($"Low moments ({lows.Count}):");
        foreach (var l in lows.Take(60)) Console.WriteLine("  " + l);
        Console.WriteLine("Timeline (P = planner, R = real healer):");
        var rows = calls.Select(c => (c.T, $"P {(c.D.Via != null ? c.D.Via + " > " : "")}{c.D.Action}{(c.Who.Length > 0 ? $" on {c.Who}" : "")}: {c.D.Reason}"))
            .Concat(actual.Select(a => (a.T, $"R {(names.TryGetValue(a.Act, out var n) ? n : $"#{a.Act}")} -> {string.Join(",", a.To.Distinct())} +{a.Healed:0} ({(a.Healed > 0 ? a.Over / a.Healed * 100 : 0):0}% over) [{a.Party}]")))
            .OrderBy(x => x.Item1);
        foreach (var (t, text) in rows) Console.WriteLine($"  {t,7:0.0}s {text}");
        return 0;
    }
}
