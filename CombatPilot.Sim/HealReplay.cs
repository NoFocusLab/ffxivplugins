using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using CombatPilot.Engine.Healing;
using CombatPilot.Jobs;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CombatPilot.Sim;

/// <summary>
/// dotnet run --project CombatPilot.Sim -- heal-replay SGE|WHM|SCH|AST|auto &lt;recorder log .jsonl.gz&gt; [healer slot]
///   one log, with the timeline ("auto": the kit of the healer you played in that log)
/// dotnet run --project CombatPilot.Sim -- heal-table [--set JOB.Rule=value ...] &lt;logs or folders&gt;
///   the summary table over many logs (one row per log, one per job)
/// dotnet run --project CombatPilot.Sim -- heal-tune JOB &lt;logs or folders&gt;
///   searches the job's global thresholds for the best score on those logs (prints, writes nothing)
///
/// Plays a Combat Recorder log through the heal planner as if our healer stood where the real one did:
/// party HP, shields, statuses, MP and positions from the log; our own cooldowns, charges and gauges kept
/// virtually (a heal it "uses" goes on cooldown; HP stays what the real party had).
///
/// What it measures, per log:
/// <list type="bullet">
/// <item>Match: real heal presses with a planner call within 3 s (and the other way: planner calls with a real
///   heal within 3 s).</item>
/// <item>Overheal: the real healer's, from the log (HP heals only; barriers aren't counted). The planner's is an
///   [Estimate]: each call's cure potency (tooltip) times the HP one potency restored in this log (median of
///   the real healer's non-critical heals), against the HP missing at the call; a regen also counts the damage
///   the member takes while it ticks.</item>
/// <item>Danger moments: deaths, and anyone under 30% (barriers counted) for a second or more. "Missed": the
///   planner had no call on that member (or an AoE reaching them) in the 5 s before. "Burst": the member was at
///   50%+ a second before, so no heal could have landed in time.</item>
/// </list>
/// Trust / Duty Support (NPC party), solo and unsynced runs are skipped (Combat Recorder marks them).
/// </summary>
public static class HealReplay
{
    private static readonly HashSet<string> Tanks = new() { "PLD", "WAR", "DRK", "GNB", "GLA", "MRD" };
    private static readonly HashSet<string> Healers = new() { "WHM", "SCH", "AST", "SGE", "CNJ" };
    private const double MatchWindow = 3, DangerLine = 0.30, CoverBefore = 5;

    // Second ids the game logs for some heals (Pneuma's heal lands as its own action), and upgrades the
    // game swaps in on the same button (the kit names the base action; ids from the Action sheet).
    private static readonly Dictionary<uint, string> IdAliases = new()
    {
        [27524] = "Pneuma", [37034] = "Eukrasian Prognosis", [37013] = "Succor", [37030] = "Aspected Helios", [37010] = "Medica II",
    };

    public sealed class Danger
    {
        public double T;
        public string Who = "", Job = "";
        public bool Died, Burst, PlannerCovered, RealCovered;
        public override string ToString() =>
            $"{T,7:0.0}s {Job} {(Died ? "DIED" : "under 30%")}{(Burst ? " (burst: 50%+ a second before)" : "")}: planner {(PlannerCovered ? "had a heal on them" : "MISSED")}, real healer {(RealCovered ? "had one" : "none")}";
    }

    public sealed class Result
    {
        public string File = "", Job = "", Zone = "", RealJob = "";
        public int Level;
        public string? Skipped;
        public int RealHeals, RealMatched, Calls, CallsMatched;
        public double RealHealed, RealOver, EstHeal, EstOver, HpPerPotency;
        public List<Danger> Dangers = new();
        public Dictionary<string, int> CallsByAction = new(), RealByAction = new(), Utility = new();
        public Dictionary<string, (double Healed, double Over)> RealOverByAction = new();
        public List<(double T, string Text)> Timeline = new();
        public int Missed => Dangers.Count(d => !d.PlannerCovered && !d.Burst);
        /// <summary>
        /// Big single hits (25%+ of a member's max HP, leaving them under 60% and alive): seconds from the hit to the first planner call / real heal
        /// on that member (negative: before it; null: none in the 6 s after).
        /// </summary>
        public List<(double T, string Job, double? Planner, double? Real)> BigHits = new();
        public static double? Median(IEnumerable<double> xs) { var l = xs.OrderBy(x => x).ToList(); return l.Count == 0 ? null : l[l.Count / 2]; }
        /// <summary>Big hits with no planner call on that member within 2.5 s after (or none at all).</summary>
        public int PlannerLate => BigHits.Count(b => b.Planner is not { } p || p > 2.5);
        public int RealLate => BigHits.Count(b => b.Real is not { } p || p > 2.5);
        /// <summary>Missed when the planner can see the log's heavy hits coming (what a fight timeline gives).</summary>
        public int MissedWithTimeline;
        public double MatchPct => RealHeals == 0 ? 0 : 100.0 * RealMatched / RealHeals;
        public double PrecisionPct => Calls == 0 ? 0 : 100.0 * CallsMatched / Calls;
        public double RealOverPct => RealHealed <= 0 ? 0 : 100 * RealOver / RealHealed;
        public double EstOverPct => EstHeal <= 0 ? 0 : 100 * EstOver / EstHeal;
    }

    // ---------------------------------------------------------------- log parsing (once per file)

    private sealed class Log
    {
        public string Path = "";
        public List<JObject> Events = new();
        public string? Skipped;
        public string Job = "", Zone = "";
        /// <summary>Damage each party member took: slot -> (t, amount), in order.</summary>
        public Dictionary<string, List<(double T, double V)>> Damage = new();
        /// <summary>HP one cure potency restored in this log [Estimate]: median of your non-critical direct heals.</summary>
        public double HpPerPotency;
        /// <summary>Enemy actions that hit the party: (t, action id, [(who, damage)]).</summary>
        public List<(double T, uint Act, List<(string Who, double V)> Hits)> EnemyHits = new();
        public Dictionary<string, double> MaxHp = new();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Log> Cache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, ActionData>> ActionCache = new();
    private static Dictionary<string, ActionData> Actions(string job) => ActionCache.GetOrAdd(job, Data.Actions);

    private static Log Load(string path)
    {
        if (Cache.TryGetValue(path, out var c)) return c;
        var log = new Log { Path = path };
        using var gz = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
        using var rd = new StreamReader(gz);
        string? line;
        while ((line = rd.ReadLine()) != null)
        {
            JObject e;
            try { e = JObject.Parse(line); } catch { continue; }
            log.Events.Add(e);
            var kind = (string?)e["e"];
            if (kind == "head")
            {
                log.Job = (string?)e["job"] ?? "";
                log.Zone = (string?)e["zone"] ?? "";
                if (e["party"] is JArray p && p.Any(x => (bool?)x["npc"] == true)) log.Skipped ??= "trust";
            }
            else if (kind == "party" && e["party"] is JArray pp && pp.Any(x => (bool?)x["npc"] == true)) log.Skipped ??= "trust";
            else if (kind == "snap")
            {
                if ((double?)e["mhp"] is { } mh) log.MaxHp["me"] = Math.Max(log.MaxHp.GetValueOrDefault("me"), mh);
                if (e["party"] is JArray sp)
                    foreach (var x in sp)
                        if ((string?)x["who"] is { } w && (double?)x["mhp"] is { } xm) log.MaxHp[w] = Math.Max(log.MaxHp.GetValueOrDefault(w), xm);
            }
            else if (kind == "excluded") log.Skipped ??= (string?)e["why"] ?? "excluded";
            else if (kind == "act" && ((string?)e["who"])?.StartsWith("e") == true && e["hits"] is JArray hits)
            {
                var t = (double?)e["t"] ?? 0;
                var eh = new List<(string, double)>();
                log.EnemyHits.Add((t, (uint?)e["act"] ?? 0, eh));
                foreach (var h in hits)
                {
                    var to = (string?)h["to"] ?? "";
                    if (!(to == "me" || (to.Length > 1 && to[0] == 'p' && char.IsDigit(to[1])))) continue;
                    if (h["fx"] is not JArray fx) continue;
                    // Parried and blocked hits still take HP (the value is what got through).
                    var v = fx.Where(f => (string?)f["k"] is "dmg" or "parry" or "block").Sum(f => (double?)f["v"] ?? 0);
                    if (v <= 0) continue;
                    if (!log.Damage.TryGetValue(to, out var list)) log.Damage[to] = list = new();
                    list.Add((t, v));
                    eh.Add((to, v));
                }
            }
        }
        // HP per potency, from your own heals (you are the healer in your logs).
        if (Healers.Contains(log.Job))
        {
            var data = Actions(log.Job);
            var byId = data.Values.Where(a => a.CurePotency > 0).GroupBy(a => a.Id).ToDictionary(g => g.Key, g => g.First().CurePotency);
            var ratios = log.Events.Where(e => (string?)e["e"] == "act" && (string?)e["who"] == "me" && e["hits"] is JArray)
                .Where(e => byId.ContainsKey((uint?)e["act"] ?? 0))
                .SelectMany(e => ((JArray)e["hits"]!).SelectMany(h => (h["fx"] as JArray ?? new JArray())
                    .Where(f => (string?)f["k"] == "heal" && (string?)f["f"] != "c")
                    .Select(f => ((double?)f["v"] ?? 0) / byId[(uint)e["act"]!])))
                .Where(x => x > 0).OrderBy(x => x).ToList();
            // Without crits (a bonus, never planned on) and healing buffs. Logs before Combat Recorder 0.4.13 don't mark
            // a heal's crit: plain heals roll +-3%, so what's well above the lowest is a crit or buffed.
            if (ratios.Count > 0) ratios = ratios.Where(x => x <= ratios[ratios.Count / 20] * 1.08).ToList();
            if (ratios.Count > 0) log.HpPerPotency = ratios[ratios.Count / 2];
        }
        // Solo: nobody else in the party at any point.
        var slots = log.Events.Where(e => (string?)e["e"] is "head" or "party").SelectMany(e => e["party"] as JArray ?? new JArray())
            .Select(x => (string?)x["slot"]).Where(s => s != null && s != "me").Distinct().Count();
        if (slots == 0) log.Skipped ??= "solo";
        Cache[path] = log;
        return log;
    }

    private static double DamageTaken(Log log, string who, double from, double to) =>
        log.Damage.TryGetValue(who, out var l) ? l.Where(x => x.T > from && x.T <= to).Sum(x => x.V) : 0;

    // ---------------------------------------------------------------- the replay

    public static Result Replay(string job, string path, string? healerSlot, HealKitDef? kitOverride = null, bool foresee = false)
    {
        var log = Load(path);
        var res = new Result { File = System.IO.Path.GetFileName(path), Zone = log.Zone, RealJob = log.Job };
        if (job == "auto") job = Healers.Contains(log.Job) ? log.Job : "SGE";
        res.Job = job;
        if (log.Skipped != null) { res.Skipped = log.Skipped; return res; }
        var def = Data.Job(job);
        var kit = kitOverride ?? def.Heals;
        if (kit == null) { res.Skipped = "no heal kit"; return res; }
        var data = Actions(job);
        var names = data.ToDictionary(kv => kv.Value.Id, kv => kv.Key);
        foreach (var (id, n) in IdAliases) names.TryAdd(id, n);
        // Which real actions count as heal presses: this kit's (HEAL_PRESSES_FROM=folder of job files: those
        // kits', so an old and a new kit are scored on the same real presses).
        var pressKit = Environment.GetEnvironmentVariable("HEAL_PRESSES_FROM") is { Length: > 0 } pf
            ? JsonConvert.DeserializeObject<JobDef>(File.ReadAllText(System.IO.Path.Combine(pf, job + ".json")))?.Heals ?? kit : kit;
        var kitNames = pressKit.Entries.Where(e => e.Kind != "gauge").Select(e => e.Action).Concat(pressKit.Upkeep.Select(u => u.Action)).ToHashSet();
        if (pressKit.Raise != null) kitNames.Add(pressKit.Raise.Action);
        // Not heals: MP, gauge refills, Swiftcast for a raise, the pet. Counted apart, not in the match.
        var utility = kit.Entries.Where(e => e.Kind == "gauge").Select(e => e.Action).ToHashSet();
        if (kit.Lucid != null) utility.Add(kit.Lucid);
        if (kit.Raise != null) utility.Add(kit.Raise.Swiftcast);
        if (kit.Raise?.Free is { } thin) utility.Add(thin);
        if (kit.Pet != null) utility.Add(kit.Pet.Action);
        // Heavy hits in this log, for the look-ahead (a timeline's knowledge of what's coming, which Mit
        // Planner gives in raids): 3+ hit for 10%+ of max HP each, or a tank hit for 25%+.
        var heavy = new List<IncomingHit>();
        var heavyAt = new List<double>();
        foreach (var (ht, act, hh) in log.EnemyHits)
        {
            var shares = hh.Where(x => log.MaxHp.GetValueOrDefault(x.Who) > 0).Select(x => (x.Who, S: x.V / log.MaxHp[x.Who])).ToList();
            if (shares.Count == 0) continue;
            var raidwide = shares.Count(x => x.S >= 0.10) >= 3;
            var buster = shares.Count == 1 && shares[0].S >= 0.25;
            if (!raidwide && !buster) continue;
            heavy.Add(new IncomingHit { Buster = buster && !raidwide, Weight = shares.Max(x => x.S), Taken = true, Targets = shares.Select(x => x.Who).ToList(), Name = $"#{act}" });
            heavyAt.Add(ht);
        }

        var members = new Dictionary<string, HealMember>();
        var pos = new Dictionary<string, (double X, double Z)>();
        var statusName = new Dictionary<int, string>();
        var expires = new Dictionary<(string Who, string Name), double>();
        string? healer = healerSlot;
        var level = 100;
        bool inCombat = false, inDuty = false;
        double targetHp = 100, lastT = 0, mp = 10000;
        var thpHistory = new Queue<(double T, double Hp)>();
        // Each enemy's HP (%) over the last 5 s: the fight ends when the last one dies (HealState.FightEndsIn).
        var enemyHp = new Dictionary<string, Queue<(double T, double Hp)>>();
        var enemyName = new Dictionary<string, string>();
        // Enemy cast bars as coming hits, sized by how hard each action landed before (the plugin's HitWatch).
        var watch = new HitWatch();
        // Hits a heal is already called for (HealDecision.ForHit): one answer per hit.
        var answered = new List<(string Name, double At)>();
        var guarded = new List<double>();
        // Each member's real HP share (barriers counted) over the log, for the big-hit check.
        var fracLog = new Dictionary<string, List<(double T, double F)>>();
        var real = new List<(double T, string Name, List<string> To, string Party)>();
        var calls = new List<(double T, HealDecision D, List<string> Covers, string Job)>();
        var lowSince = new Dictionary<string, double>();
        var recentFrac = new Dictionary<string, Queue<(double T, double F)>>();
        var deadNow = new HashSet<string>();
        var k = log.HpPerPotency;
        res.HpPerPotency = k;
        var realHp = new Dictionary<string, double>();
        // The planner's own heals land virtually for a moment, so it doesn't call the same heal again before
        // the real party's HP (which its heal never touched) comes back in: (who, HP, from, until).
        var virt = new List<(string Who, double Hp, double From, double Until)>();

        // Our virtual healer.
        var cdUntil = new Dictionary<string, double>();
        var charges = new Dictionary<string, (int N, double Next)>();
        var gauge = kit.Gauges.ToDictionary(gg => gg.Name, gg => (double)gg.Start);
        var gaugeOf = kit.Entries.Where(x => x.Gauge != null).GroupBy(x => x.Action).ToDictionary(gg => gg.Key, gg => gg.First().Gauge!);
        var refillAt = new Dictionary<string, double>();
        var diedAt = new Dictionary<string, double>();
        var aliveAt = new Dictionary<string, double>();
        double nextGcd = 0;
        int weaves = 0;
        // Astrologian's cards, from the real healer's draws (null: not an Astrologian's log). Without this the replay
        // played Lady of Crowns 221 times in one raid.
        var hand = job == "AST" && log.Job == "AST" ? new HashSet<string>() : null;
        // When the real healer's GCDs started [Estimate: a cast lands about 0.5 s before it ends].
        var realGcd = log.Events.Where(e => (string?)e["e"] == "act" && (string?)e["who"] == (healerSlot ?? "me"))
            .Select(e => (T: (double?)e["t"] ?? 0, A: names.TryGetValue((uint?)e["act"] ?? 0, out var gn) && data.TryGetValue(gn, out var gd) ? gd : null))
            .Where(x => x.A != null && (x.A.CdGroup == 58 || x.A.CdGroup2 == 58))
            .Select(x => x.T - Math.Max(0, x.A!.Cast - 0.5)).ToList();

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
        }

        // The game's status check, as the live plugin asks it: 0 fine, else refused. A GCD action is refused while the
        // real healer's GCD rolls if recasts count, whatever slot our virtual healer is in.
        uint Status(string name, HealMember? who, double t, bool countRecast)
        {
            if (!Usable(name, who, t)) return 1;
            return countRecast && OnGcd(name) && realGcd.Any(g => t >= g && t < g + 2.4) ? 582u : 0;
        }
        bool OnGcd(string name) => data.TryGetValue(name, out var x) && (x.CdGroup == 58 || x.CdGroup2 == 58);
        // The plugin's own rule (HealReady), so a fault in it shows here. HEAL_READY=0.39: the rule before it, which
        // lost nearly every GCD heal live while this replay, not asking the game's way, said 72%.
        bool Ready(string name, HealMember? who, double t) =>
            Environment.GetEnvironmentVariable("HEAL_READY") == "0.39" ? Status(name, who, t, true) == 0
                : HealReady.Check(OnGcd(name), 0, recast => Status(name, who, t, recast));

        bool Usable(string name, HealMember? who, double t)
        {
            // Level sync: Great Gubal Library at 60 has no Pneuma, Holos or Panhaima.
            if (!data.TryGetValue(name, out var lv)) return false;
            if (lv.Level > level) return false;
            if (hand != null && name is "Play II" or "Play III" or "Lady of Crowns" && !hand!.Contains(name)) return false;
            if (cdUntil.TryGetValue(name, out var u) && t < u)
            {
                if (!charges.TryGetValue(name, out var c) || c.N <= 0) return false;
            }
            if (gaugeOf.TryGetValue(name, out var gname) && gauge.GetValueOrDefault(gname) < 1) return false;
            if (lv.MpCost > 0 && mp < lv.MpCost) return false;
            return true;
        }

        void Use(string name, double t)
        {
            hand?.Remove(name);
            if (gaugeOf.TryGetValue(name, out var gname)) gauge[gname] = gauge.GetValueOrDefault(gname) - 1;
            if (!data.TryGetValue(name, out var a)) return;
            var recast = a.RecastFor(level);
            if (recast <= 2.5) return;
            var max = a.ChargesFor(level) ?? a.MaxCharges;
            if (max > 1)
            {
                var c = charges.TryGetValue(name, out var x) ? x : (max, 0);
                if (c.N == max) c.Next = t + recast;
                c.N--;
                charges[name] = c;
                if (c.N <= 0) cdUntil[name] = c.Next;
            }
            else cdUntil[name] = t + recast;
        }

        List<string> Covers(HealDecision d)
        {
            if (d.Target != null) return new() { d.Target.Key };
            if (!d.Aoe) return new();
            var radius = kit.Entries.FirstOrDefault(x => x.Action == d.Action)?.Radius ?? 15;
            return members.Values.Where(m => m.IsMe || m.Distance <= radius).Select(m => m.Key).ToList();
        }

        // The planner's healing [Estimate]: cure potency x HP per potency, against the HP missing at the call; a
        // regen also against the damage the member takes while it ticks. Lands virtually (see virt).
        void Estimate(HealDecision d, List<string> cov, double t)
        {
            if (k <= 0 || !data.TryGetValue(d.Action, out var a)) return;
            var dir = a.CurePotency * k;
            var reg = a.RegenPotency * (a.RegenSeconds / 3.0) * k;
            if (dir <= 0 && reg <= 0) return;
            foreach (var who in cov)
            {
                if (!members.TryGetValue(who, out var m)) continue;
                // A heal answering a hit that's landing counts what the hit takes off as missing too.
                var missing = Math.Max(0, m.MaxHp - m.Hp) + (d.AfterHit ? DamageTaken(log, who, t, t + d.After + 1.5) : 0);
                var dirOver = Math.Max(0, dir - missing);
                var left = Math.Max(0, missing - dir) + DamageTaken(log, who, t, t + a.RegenSeconds);
                res.EstHeal += dir + reg;
                res.EstOver += dirOver + Math.Max(0, reg - left);
                if (dir > 0) virt.Add((who, dir, t, t + 3));
                if (reg > 0) virt.Add((who, reg, t, t + a.RegenSeconds));
            }
        }

        void Step(double t)
        {
            if (healer == null || !members.TryGetValue(healer, out _)) return;
            foreach (var k in charges.Keys.ToList())
            {
                var c = charges[k];
                var max = data[k].ChargesFor(level) ?? data[k].MaxCharges;
                var recast = data[k].RecastFor(level);
                while (c.N < max && t >= c.Next) { c.N++; c.Next += recast; }
                charges[k] = c;
            }
            // Gauges fill in combat only.
            if (inCombat)
                foreach (var gg in kit.Gauges)
                {
                    if (!gg.RefillAll) { gauge[gg.Name] = Math.Min(gg.Max, gauge.GetValueOrDefault(gg.Name) + (t - lastT) / gg.Every); continue; }
                    refillAt.TryAdd(gg.Name, t + gg.Every);
                    if (t >= refillAt[gg.Name]) { gauge[gg.Name] = gg.Max; refillAt[gg.Name] = t + gg.Every; }
                }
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
                if (pos.TryGetValue(m.Key, out var pp2)) { m.X = pp2.X; m.Z = pp2.Z; }
                m.DeadFor = m.Dead && diedAt.TryGetValue(m.Key, out var da) ? t - da : 0;
            }
            virt.RemoveAll(v => t > v.Until);
            foreach (var m in members.Values)
            {
                if (!realHp.TryGetValue(m.Key, out var rh)) continue;
                // A regen's share so far; a direct heal in full.
                var add = virt.Where(v => v.Who == m.Key).Sum(v => v.Until - v.From > 3.01 ? v.Hp * Math.Min(1, (t - v.From) / (v.Until - v.From)) : v.Hp);
                m.Hp = m.Dead ? 0 : Math.Min(m.MaxHp, rh + add);
            }
            double ttk = 999;
            if (thpHistory.Count > 1)
            {
                var (t0, h0) = thpHistory.Peek();
                var rate = (h0 - targetHp) / Math.Max(0.5, t - t0);
                if (rate > 0.01) ttk = targetHp / rate;
            }
            // The live plugin: the longest time-to-kill among the enemies fighting (999 when one isn't losing HP).
            if (enemyHp.Count > 0 && Environment.GetEnvironmentVariable("HEAL_OLD_TTK") != "1")
                ttk = enemyHp.Values.Select(q =>
                {
                    if (q.Count < 2) return 999.0;
                    var (t0, h0) = q.Peek();
                    var (t1, h1) = q.Last();
                    if (t1 - t0 < 1.5 || h0 <= h1) return 999.0;
                    return Math.Min(999, h1 / ((h0 - h1) / (t1 - t0)));
                }).Aggregate((x, y) => Environment.GetEnvironmentVariable("HEAL_TTK") == "min" ? Math.Min(x, y) : Math.Max(x, y)); // min: 0.38's rule
            var realFrac = members.Values.Where(m => m.MaxHp > 0 && !m.Dead && realHp.ContainsKey(m.Key))
                .ToDictionary(m => m.Key, m => Math.Min(1, (realHp[m.Key] + m.Shield) / m.MaxHp));
            watch.Tick(t, realFrac, live: false);
            var s = new HealState
            {
                Members = members.Values.ToList(), InCombat = inCombat, InDuty = inDuty, FightEndsIn = ttk, Mp = mp,
                Gauge = gname => gauge.TryGetValue(gname, out var gv) ? Math.Floor(gv) : 99,
                Linked = false, // never started here (aggro unknown), and the real healer's isn't ours to stop
                ReadyIn = n => cdUntil.TryGetValue(n, out var back) ? Math.Max(0, back - t) : 0,
                HealHp = n => data.TryGetValue(n, out var ha) ? ha.CurePotency * k : 0,
            };
            if (foresee)
                for (var i = 0; i < heavy.Count; i++)
                    if (heavyAt[i] > t && heavyAt[i] <= t + kit.Rules.PreWindow)
                        s.Incoming.Add(new IncomingHit { In = heavyAt[i] - t, Buster = heavy[i].Buster, Weight = heavy[i].Weight, Taken = true, Targets = heavy[i].Targets, Name = heavy[i].Name });
            if (inCombat && Environment.GetEnvironmentVariable("HEAL_CASTS") != "0")
                foreach (var h in watch.Incoming(t, members.Keys.ToList()))
                    if (!s.Incoming.Any(x => !x.FromCast && Math.Abs(x.In - h.In) < 1)) s.Incoming.Add(h);
            if (inCombat) s.Aimed = watch.Aimed(t, members.Values.Where(m => m.Role == HealRole.Tank && !m.Dead).Select(m => m.Key).ToList());
            foreach (var h in s.Aimed.Concat(s.Incoming))
            {
                h.LandsAt = t + h.In;
                h.Guarded = guarded.Any(a => Math.Abs(a - h.LandsAt) < 1.5);
                h.Answered = answered.Any(a => a.Name == h.Name && Math.Abs(a.At - h.LandsAt) < 1);
            }
            s.Ready = (n, w) => Ready(n, w, t);
            var gcd = t >= nextGcd;
            if (!gcd && weaves >= 2) return;
            var d = HealPlanner.Decide(s, kit, gcd);
            if (gcd) { nextGcd = t + 2.5; weaves = 0; }
            if (d == null) return;
            if (d.ForHit is { } fh) answered.Add((fh.Name, fh.LandsAt));
            if (d.Guards is { } gh) guarded.Add(gh.LandsAt);
            // A long cast (a hard-cast raise, 8 s) holds the next GCD; Swiftcast makes it instant.
            if (d.Gcd && data.TryGetValue(d.Action, out var cd0) && cd0.Cast > 2.5 && !members[healer].Has("Swiftcast")) nextGcd = t + cd0.Cast;
            if (!gcd) weaves++;
            if (d.Via != null) Use(d.Via, t);
            Use(d.Action, t);
            if (data.TryGetValue(d.Action, out var ad) && ad.MpCost > 0) mp -= ad.MpCost;
            // Statuses our call grants ourselves (Swiftcast before a raise, Zoe, Eukrasia's barrier for Pepsis).
            if (d.Action == kit.Raise?.Swiftcast) { members[healer].Statuses["Swiftcast"] = 10; expires[(healer, "Swiftcast")] = t + 10; }
            else if (kit.Raise?.Free is { } fr && d.Action == fr) { members[healer].Statuses[fr] = 12; expires[(healer, fr)] = t + 12; }
            else if (d.Action == kit.Raise?.Action)
            {
                members[healer].Statuses.Remove("Swiftcast"); expires.Remove((healer, "Swiftcast"));
                if (kit.Raise.Free is { } used && members[healer].Statuses.Remove(used)) { expires.Remove((healer, used)); mp += kit.Raise.Mp; }
                // The raise is on its way (the real member stays dead until the real healer's raise).
                if (d.Target != null) { d.Target.Statuses["Raise"] = 60; expires[(d.Target.Key, "Raise")] = t + 60; }
            }
            var cov = Covers(d);
            if (utility.Contains(d.Action)) { res.Utility[d.Action] = res.Utility.GetValueOrDefault(d.Action) + 1; return; }
            calls.Add((t, d, cov, d.Target?.Job ?? ""));
            Estimate(d, cov, t);
            // Our call's own status lands virtually (the real party's HP doesn't change, but Kardion or a
            // barrier we "put up" must count, or the upkeep and barrier calls repeat every step).
            var up = kit.Upkeep.FirstOrDefault(u => u.Action == d.Action && d.Reason.StartsWith("upkeep"));
            var put = up?.Status ?? kit.Entries.FirstOrDefault(x => x.Action == d.Action)?.SkipIfStatus?.Split('|')[0];
            if (put != null)
            {
                var dur = put == "Kardion" ? 0 : 30.0;
                foreach (var k in cov)
                {
                    if (!members.TryGetValue(k, out var m)) continue;
                    if (put == "Kardion") foreach (var o in members.Values) { o.Statuses.Remove(put); expires.Remove((o.Key, put)); }
                    m.Statuses[put] = dur;
                    expires[(m.Key, put)] = dur > 0 ? t + dur : 0;
                }
            }
        }

        Danger NewDanger(double t, HealMember m, bool died)
        {
            var before = recentFrac.TryGetValue(m.Key, out var q) ? q.Where(x => x.T <= t - 1 && x.T >= t - 2.5).Select(x => x.F).DefaultIfEmpty(0).Max() : 0;
            return new Danger { T = t, Who = m.Key, Job = m.Job, Died = died, Burst = before >= 0.5 };
        }

        double nextStep = 0;
        foreach (var e in log.Events)
        {
            var t = (double?)e["t"] ?? 0;
            var kind = (string?)e["e"] ?? "";
            while (t >= nextStep) { Step(nextStep); nextStep += 0.5; }
            switch (kind)
            {
                case "act" when hand != null && (string?)e["who"] == healer && (uint?)e["act"] is 37017 or 37018:
                    hand!.Clear();
                    hand.UnionWith((uint?)e["act"] == 37018 ? new[] { "Play II", "Play III", "Lady of Crowns" } : new[] { "Play II", "Play III" });
                    goto case "act";
                case "head":
                    inDuty = e["cfc"] != null && (int)e["cfc"]! > 0;
                    level = (int?)e["sync"] is > 0 and var sl ? sl : (int?)e["lvl"] ?? 100;
                    if (e["party"] is JArray hp) SetParty(hp);
                    break;
                case "party":
                    if (e["party"] is JArray pp) SetParty(pp);
                    break;
                case "combat": inCombat = (bool?)e["on"] ?? false; if (!inCombat) enemyHp.Clear(); break;
                case "ent": if ((string?)e["who"] is { } ent) enemyName[ent] = (string?)e["name"] ?? ""; break;
                case "cast":
                {
                    var who = (string?)e["who"] ?? "";
                    if (!who.StartsWith("e") || !ulong.TryParse(who[1..], System.Globalization.NumberStyles.HexNumber, null, out var eid)) break;
                    var tg = (string?)e["tgt"];
                    watch.Casting(eid, (uint?)e["act"] ?? 0, tg != null && members.ContainsKey(tg) ? tg : null, (double?)e["time"] ?? 0, t, enemyName.GetValueOrDefault(who, ""));
                    break;
                }
                case "def": if (e["st"] != null) statusName[(int?)e["st"] ?? 0] = (string?)e["name"] ?? ""; break;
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
                        me.Hp = (double?)e["hp"] ?? me.Hp; realHp["me"] = me.Hp; me.MaxHp = (double?)e["mhp"] ?? me.MaxHp; me.Shield = (double?)e["sh"] ?? 0;
                        me.Dead = me.Hp <= 0;
                        pos["me"] = ((double?)e["x"] ?? 0, (double?)e["z"] ?? 0);
                        if (healer == "me") mp = (double?)e["mp"] ?? mp;
                    }
                    if (e["enemyHp"] is JArray ehp)
                    {
                        var seen = new HashSet<string>();
                        foreach (var x in ehp)
                        {
                            if ((string?)x["who"] is not { } ew || (double?)x["hp"] is not { } eh) continue;
                            seen.Add(ew);
                            if (!enemyHp.TryGetValue(ew, out var q)) enemyHp[ew] = q = new();
                            q.Enqueue((t, eh));
                            while (q.Count > 0 && t - q.Peek().T > 5) q.Dequeue();
                        }
                        foreach (var gone in enemyHp.Keys.Where(k => !seen.Contains(k)).ToList()) enemyHp.Remove(gone);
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
                            m.Hp = (double?)p["hp"] ?? m.Hp; realHp[who] = m.Hp; m.MaxHp = (double?)p["mhp"] ?? m.MaxHp; m.Shield = (double?)p["sh"] ?? 0;
                            m.Dead = m.Hp <= 0;
                            pos[who] = ((double?)p["x"] ?? 0, (double?)p["z"] ?? 0);
                            if (who == healer) mp = (double?)p["mp"] ?? mp;
                        }
                    foreach (var m in members.Values.Where(m => m.MaxHp > 0 && realHp.ContainsKey(m.Key)))
                    {
                        if (!fracLog.TryGetValue(m.Key, out var fl)) fracLog[m.Key] = fl = new();
                        fl.Add((t, m.Dead ? 0 : Math.Min(1, (realHp[m.Key] + m.Shield) / m.MaxHp)));
                    }
                    foreach (var m in members.Values.Where(m => m.MaxHp > 0))
                    {
                        if (!recentFrac.TryGetValue(m.Key, out var q)) recentFrac[m.Key] = q = new();
                        q.Enqueue((t, m.Dead ? 0 : m.Frac));
                        while (q.Count > 0 && t - q.Peek().T > 3) q.Dequeue();
                        if (!m.Dead && deadNow.Remove(m.Key)) aliveAt[m.Key] = t;
                        // Just raised (weakened, low HP by design): not a danger moment for 5 s.
                        var raisedLately = aliveAt.TryGetValue(m.Key, out var al) && t - al < 5;
                        if (!m.Dead && m.Frac < DangerLine && !raisedLately) { if (!lowSince.ContainsKey(m.Key)) lowSince[m.Key] = t; }
                        else if (lowSince.Remove(m.Key, out var since) && t - since >= 1 && !m.Dead)
                            res.Dangers.Add(NewDanger(since, m, false));
                    }
                    break;
                }
                case "death":
                {
                    var who = (string?)e["who"] ?? "";
                    if (!members.TryGetValue(who, out var m) || !deadNow.Add(who)) break;
                    diedAt[who] = t;
                    lowSince.Remove(who);
                    res.Dangers.Add(NewDanger(t, m, true));
                    break;
                }
                case "act":
                {
                    if ((string?)e["who"] != healer) break;
                    var id = (uint?)e["act"] ?? 0;
                    var name = names.TryGetValue(id, out var n) ? n : $"#{id}";
                    double healed = 0, over = 0;
                    var to = new List<string>();
                    if (e["hits"] is JArray hits)
                        foreach (var h in hits)
                        {
                            if (h["fx"] is not JArray fx) continue;
                            foreach (var f in fx.Where(f => (string?)f["k"] == "heal"))
                            {
                                var v = (double?)f["v"] ?? 0;
                                var pre = (double?)h["hp"] ?? 0;
                                var mhp = (double?)h["mhp"] ?? 0;
                                healed += v;
                                if (mhp > 0) over += Math.Max(0, pre + v - mhp);
                                to.Add((string?)h["to"] ?? "");
                            }
                        }
                    // A heal press: a kit heal (barriers and fairy orders land no HP in the log) or anything that healed.
                    // Not counted: a damage action that heals on the side (Assize) unless the kit has it; the DPS
                    // rotation presses those for their damage.
                    if (name is "Eukrasia" || (!kitNames.Contains(name) && (healed <= 0 || (data.TryGetValue(name, out var da) && da.TooltipPotency > 0)))) break;
                    var partyNow = string.Join(" ", members.Values.Where(m => m.MaxHp > 0).Select(m => $"{m.Job}:{(m.Dead ? "dead" : $"{m.Frac * 100:0}")}"));
                    real.Add((t, name, to, partyNow));
                    res.RealByAction[name] = res.RealByAction.GetValueOrDefault(name) + 1;
                    var ro = res.RealOverByAction.GetValueOrDefault(name);
                    res.RealOverByAction[name] = (ro.Healed + healed, ro.Over + over);
                    res.RealHealed += healed;
                    res.RealOver += over;
                    break;
                }
            }
        }
        res.Level = level;

        // Matching and coverage.
        res.Calls = calls.Count;
        res.RealHeals = real.Count;
        res.CallsMatched = calls.Count(c => real.Any(a => Math.Abs(a.T - c.T) <= MatchWindow));
        res.RealMatched = real.Count(a => calls.Any(c => Math.Abs(a.T - c.T) <= MatchWindow));
        foreach (var d in res.Dangers)
        {
            d.PlannerCovered = calls.Any(c => c.T >= d.T - CoverBefore && c.T <= d.T + 0.5 && c.Covers.Contains(d.Who));
            d.RealCovered = real.Any(a => a.T >= d.T - CoverBefore && a.T <= d.T + 0.5 && (a.To.Contains(d.Who) || a.To.Count == 0));
        }
        foreach (var c in calls) res.CallsByAction[c.D.Action] = res.CallsByAction.GetValueOrDefault(c.D.Action) + 1;
        // Big single hits: how soon a heal followed (or came before), planner vs the real healer.
        foreach (var (ht, _, hh) in log.EnemyHits)
            foreach (var (who, v) in hh)
            {
                if (log.MaxHp.GetValueOrDefault(who) <= 0 || v / log.MaxHp[who] < 0.25) continue;
                // Only hits that left them needing a heal: under 60% (barriers counted) within 2 s, alive.
                var after = fracLog.TryGetValue(who, out var fl2) ? fl2.Where(x => x.T >= ht && x.T <= ht + 2).Select(x => x.F).ToList() : new();
                if (after.Count == 0 || after.Min() >= 0.6 || after.Min() <= 0) continue;
                var p = calls.Where(c => c.Covers.Contains(who) && c.T + c.D.After >= ht - 2.5 && c.T + c.D.After <= ht + 6).Select(c => c.T + c.D.After - ht).DefaultIfEmpty(double.NaN).Min();
                var rr = real.Where(a => (a.To.Contains(who) || a.To.Count == 0) && a.T >= ht - 2.5 && a.T <= ht + 6).Select(a => a.T - ht).DefaultIfEmpty(double.NaN).Min();
                var job2 = members.GetValueOrDefault(who)?.Job ?? who;
                // One row per member per second (a double hit like two Ivy swings is one moment).
                if (res.BigHits.Any(b => b.Job == job2 && Math.Abs(b.T - ht) < 1)) continue;
                res.BigHits.Add((ht, job2, double.IsNaN(p) ? null : p, double.IsNaN(rr) ? null : rr));
            }

        res.Timeline = calls.Select(c => (c.T, $"P {(c.D.Via != null ? c.D.Via + " > " : "")}{c.D.Action}{(c.Job.Length > 0 ? $" on {c.Job}" : "")}: {c.D.Reason}{(c.D.After > 0.05 ? $" (hold {c.D.After:0.0}s)" : "")}"))
            .Concat(real.Select(a => (a.T, $"R {a.Name} -> {string.Join(",", a.To.Distinct().Select(k => members.GetValueOrDefault(k)?.Job ?? k))} [{a.Party}]")))
            .OrderBy(x => x.Item1).ToList();
        return res;
    }

    // ---------------------------------------------------------------- commands

    /// <summary>
    /// heal-live files or folders: scores the plugin's own shadow logs (fights/*.heal.tsv) from the game: calls vs real
    /// presses within 3 s, GCD and off-GCD heals apart. The number that counts: the replay can't see faults in
    /// how the plugin reads the game, and one hid there until 0.40.
    /// </summary>
    public static int Live(string[] args)
    {
        Console.WriteLine("| Log | Slot | Real presses | Matched | Planner calls | Precision |");
        Console.WriteLine("|---|---|---|---|---|---|");
        foreach (var f in args.SelectMany(a => Directory.Exists(a) ? Directory.GetFiles(a, "*.heal.tsv", SearchOption.AllDirectories) : new[] { a }).OrderBy(f => f))
        {
            var name = System.IO.Path.GetFileName(f);
            var job = name.Split('.')[0].Split('-').Last();
            if (!Healers.Contains(job) || Data.Job(job).Heals is not { } kit) continue;
            var data = Actions(job);
            var gcds = data.Where(a => a.Value.CdGroup == 58 || a.Value.CdGroup2 == 58).Select(a => a.Key).ToHashSet();
            var skip = new HashSet<string?> { kit.Lucid, kit.Raise?.Action, kit.Raise?.Swiftcast, kit.Pet?.Action, "Eukrasia", "Rhizomata", "Earthly Star", "Stellar Detonation" };
            var rows = File.ReadLines(f).Skip(2).Select(l => l.Split('\t')).Where(c => c.Length > 4)
                .Select(c => (T: TimeSpan.Parse(c[0], CultureInfo.InvariantCulture).TotalSeconds, Kind: c[2], Action: c[4].Split(" > ").Last()))
                .Where(x => !skip.Contains(x.Action)).Distinct().ToList();
            foreach (var gcd in new[] { true, false })
            {
                var real = rows.Where(x => x.Kind == "did" && gcds.Contains(x.Action) == gcd).ToList();
                var calls = rows.Where(x => x.Kind == "would" && gcds.Contains(x.Action) == gcd).ToList();
                var m = real.Count(a => calls.Any(c => Math.Abs(a.T - c.T) <= MatchWindow));
                var cm = calls.Count(c => real.Any(a => Math.Abs(a.T - c.T) <= MatchWindow));
                Console.WriteLine($"| {name.Split('.')[0]} | {(gcd ? "GCD" : "off-GCD")} | {real.Count} | {m} ({(real.Count > 0 ? 100.0 * m / real.Count : 0):0}%) | {calls.Count} | {(calls.Count > 0 ? 100.0 * cm / calls.Count : 0):0}% |");
            }
        }
        return 0;
    }

    public static int Run(string job, string path, string? healerSlot)
    {
        // HEAL_LOOKAHEAD=1: the planner sees the log's heavy hits coming, as a fight timeline would show them.
        var r = Replay(job, path, healerSlot, foresee: Environment.GetEnvironmentVariable("HEAL_LOOKAHEAD") == "1");
        Console.WriteLine($"Heal replay ({r.Job} kit, level {r.Level}) of {r.File}; real healer: {r.RealJob}");
        if (r.Skipped != null) { Console.WriteLine($"Skipped: {r.Skipped}"); return 0; }
        Console.WriteLine($"Real heal presses: {r.RealHeals}, {r.MatchPct:0}% with a planner call within 3 s. Planner calls: {r.Calls}, {r.PrecisionPct:0}% with a real heal within 3 s.");
        Console.WriteLine($"Overheal: real healer {r.RealOverPct:0}% of {r.RealHealed:0}; planner [Estimate] {r.EstOverPct:0}% of {r.EstHeal:0} (HP per potency {r.HpPerPotency:0.0}).");
        Console.WriteLine("Planner calls by action: " + string.Join(", ", r.CallsByAction.OrderByDescending(k => k.Value).Select(k => $"{k.Key} {k.Value}")));
        Console.WriteLine("Planner utility (not in the match): " + string.Join(", ", r.Utility.Select(k => $"{k.Key} {k.Value}")));
        Console.WriteLine("Real presses by action:  " + string.Join(", ", r.RealByAction.OrderByDescending(k => k.Value).Select(k =>
            $"{k.Key} {k.Value}" + (r.RealOverByAction[k.Key].Healed > 0 ? $" ({r.RealOverByAction[k.Key].Over / r.RealOverByAction[k.Key].Healed * 100:0}% over)" : ""))));
        Console.WriteLine($"Danger moments ({r.Dangers.Count}, planner missed {r.Missed}):");
        foreach (var d in r.Dangers.OrderBy(d => d.T)) Console.WriteLine("  " + d);
        Console.WriteLine($"Big hits (25%+ of max HP): {r.BigHits.Count}; first heal after, median: planner {Fmt(Result.Median(r.BigHits.Where(b => b.Planner != null).Select(b => b.Planner!.Value)))}, real {Fmt(Result.Median(r.BigHits.Where(b => b.Real != null).Select(b => b.Real!.Value)))}; late (none within 2.5 s): planner {r.PlannerLate}, real {r.RealLate}");
        foreach (var b in r.BigHits) Console.WriteLine($"  {b.T,7:0.0}s {b.Job}: planner {Fmt(b.Planner)}, real {Fmt(b.Real)}");
        Console.WriteLine("Timeline (P = planner, R = real healer):");
        foreach (var (t, text) in r.Timeline) Console.WriteLine($"  {t,7:0.0}s {text}");
        return 0;
    }

    private static string Fmt(double? s) => s is { } v ? $"{v:+0.0;-0.0}s" : "none";

    private static List<string> Files(IEnumerable<string> args) =>
        args.SelectMany(a => Directory.Exists(a) ? Directory.GetFiles(a, "*.jsonl.gz", SearchOption.AllDirectories) : new[] { a })
            .OrderBy(f => f).ToList();

    /// <summary>heal-table [--set JOB.Rule=value ...] logs...: one row per log, then one per job.</summary>
    public static int Table(string[] args)
    {
        var sets = new List<string>();
        var rest = new List<string>();
        for (var i = 0; i < args.Length; i++)
            if (args[i] == "--set" && i + 1 < args.Length) sets.Add(args[++i]); else rest.Add(args[i]);
        var results = new List<Result>();
        foreach (var f in Files(rest))
        {
            var job = Load(f).Job;
            var kit = Healers.Contains(job) ? Data.Job(job).Heals : null;
            if (kit != null) foreach (var s in sets.Where(s => s.StartsWith(job + "."))) SetRule(kit.Rules, s[(job.Length + 1)..]);
            var r = Replay("auto", f, null, kit);
            if (r.Skipped == null) r.MissedWithTimeline = Replay("auto", f, null, kit, foresee: true).Missed;
            results.Add(r);
        }
        PrintTable(results);
        return 0;
    }

    public static void PrintTable(List<Result> results)
    {
        Console.WriteLine("| Log | Job | Lv | Real presses | Match | Planner calls | Precision | Real overheal | Planner overheal [Est] | Danger | Planner missed | Missed with timeline | Big hits | First heal after, planner / real (median) | Late, planner / real |");
        Console.WriteLine("|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|");
        foreach (var r in results)
        {
            if (r.Skipped != null) { Console.WriteLine($"| {r.Zone} | {r.RealJob} | | skipped: {r.Skipped} | | | | | | | | | | | |"); continue; }
            Console.WriteLine($"| {r.Zone} | {r.Job} | {r.Level} | {r.RealHeals} | {r.MatchPct:0}% | {r.Calls} | {r.PrecisionPct:0}% | {r.RealOverPct:0}% | {r.EstOverPct:0}% | {r.Dangers.Count} | {r.Missed} | {r.MissedWithTimeline} | {BigCols(new[] { r })} |");
        }
        foreach (var g in results.Where(r => r.Skipped == null).GroupBy(r => r.Job))
        {
            var rh = g.Sum(r => r.RealHeals); var rm = g.Sum(r => r.RealMatched);
            var c = g.Sum(r => r.Calls); var cm = g.Sum(r => r.CallsMatched);
            Console.WriteLine($"| **all {g.Count()}** | {g.Key} | | {rh} | {(rh > 0 ? 100.0 * rm / rh : 0):0}% | {c} | {(c > 0 ? 100.0 * cm / c : 0):0}% | " +
                              $"{100 * g.Sum(r => r.RealOver) / Math.Max(1, g.Sum(r => r.RealHealed)):0}% | {100 * g.Sum(r => r.EstOver) / Math.Max(1, g.Sum(r => r.EstHeal)):0}% | {g.Sum(r => r.Dangers.Count)} | {g.Sum(r => r.Missed)} | {g.Sum(r => r.MissedWithTimeline)} | {BigCols(g)} |");
        }
    }

    private static string BigCols(IEnumerable<Result> rs)
    {
        var b = rs.SelectMany(r => r.BigHits).ToList();
        return $"{b.Count} | {Fmt(Result.Median(b.Where(x => x.Planner != null).Select(x => x.Planner!.Value)))} / {Fmt(Result.Median(b.Where(x => x.Real != null).Select(x => x.Real!.Value)))} | " +
               $"{b.Count(x => x.Planner is not { } p || p > 2.5)} / {b.Count(x => x.Real is not { } p || p > 2.5)}";
    }

    private static void SetRule(HealRules r, string kv)
    {
        var parts = kv.Split('=');
        var p = typeof(HealRules).GetProperty(parts[0]) ?? throw new ArgumentException($"no rule {parts[0]}");
        p.SetValue(r, p.PropertyType == typeof(bool) ? bool.Parse(parts[1]) : double.Parse(parts[1], CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// The score the tuning maximises: matched real presses and matched calls (both directions, so neither
    /// spamming nor sitting idle wins), minus half the planner's estimated overheal. A candidate that misses a
    /// danger moment the current thresholds cover is thrown out.
    /// </summary>
    public static double Score(List<Result> rs)
    {
        var rh = rs.Sum(r => r.RealHeals); var rm = rs.Sum(r => r.RealMatched);
        var c = rs.Sum(r => r.Calls); var cm = rs.Sum(r => r.CallsMatched);
        var recall = rh > 0 ? (double)rm / rh : 0;
        var precision = c > 0 ? (double)cm / c : 0;
        var over = rs.Sum(r => r.EstHeal) > 0 ? rs.Sum(r => r.EstOver) / rs.Sum(r => r.EstHeal) : 0;
        return (recall + precision) / 2 - 0.5 * over;
    }

    /// <summary>heal-tune JOB logs...: a coarse grid over the job's global thresholds; prints the best few.</summary>
    public static int Tune(string job, string[] paths)
    {
        var files = Files(paths).Where(f => Load(f).Job == job && Load(f).Skipped == null).ToList();
        if (files.Count == 0) { Console.Error.WriteLine($"no usable {job} logs"); return 2; }
        var baseKit = Data.Job(job).Heals!;
        var baseRes = files.Select(f => Replay(job, f, null, baseKit)).ToList();
        var baseMissed = baseRes.Sum(r => r.Missed);
        Console.WriteLine($"{job}: {files.Count} log(s). Current: score {Score(baseRes):0.000}, match {Pct(baseRes, true):0}%, precision {Pct(baseRes, false):0}%, planner overheal {Over(baseRes):0}%, missed {baseMissed}");
        var cands = new List<(double Og, double G, double Aog, double Ag, double Fit)>();
        foreach (var og in new[] { 0.6, 0.65, 0.7, 0.75, 0.8, 0.85 })
        foreach (var g in new[] { 0.5, 0.55, 0.6, 0.65, 0.7 })
        foreach (var aog in new[] { 0.65, 0.7, 0.75, 0.8, 0.85 })
        foreach (var ag in new[] { 0.55, 0.6, 0.65, 0.7 })
        foreach (var fit in new[] { 0.0, 0.8, 1.0 })
            if (g <= og + 0.05 && ag <= aog + 0.05) cands.Add((og, g, aog, ag, fit)); // GCD heals no earlier than oGCD heals (RSR's order)
        var best = new System.Collections.Concurrent.ConcurrentBag<(double Score, string Desc, List<Result> R)>();
        System.Threading.Tasks.Parallel.ForEach(cands, c =>
        {
            var kit = JsonConvert.DeserializeObject<HealKitDef>(JsonConvert.SerializeObject(baseKit))!;
            kit.Rules.SingleOgcd = c.Og; kit.Rules.SingleGcd = c.G; kit.Rules.AoeOgcd = c.Aog; kit.Rules.AoeGcd = c.Ag; kit.Rules.Fit = c.Fit;
            kit.Rules.SingleOgcdHot = Math.Min(baseKit.Rules.SingleOgcdHot, c.Og - 0.05); kit.Rules.SingleGcdHot = Math.Min(baseKit.Rules.SingleGcdHot, c.G - 0.1);
            kit.Rules.AoeHot = Math.Min(baseKit.Rules.AoeHot, c.Ag - 0.1);
            var rs = files.Select(f => Replay(job, f, null, kit)).ToList();
            if (rs.Sum(r => r.Missed) > baseMissed) return;
            best.Add((Score(rs), $"SingleOgcd {c.Og:0.00} SingleGcd {c.G:0.00} AoeOgcd {c.Aog:0.00} AoeGcd {c.Ag:0.00} Fit {c.Fit:0.0}", rs));
        });
        foreach (var b in best.OrderByDescending(b => b.Score).Take(8))
            Console.WriteLine($"  {b.Score:0.000}  {b.Desc}: match {Pct(b.R, true):0}%, precision {Pct(b.R, false):0}%, planner overheal {Over(b.R):0}%, missed {b.R.Sum(r => r.Missed)}");
        return 0;
    }

    private static double Pct(List<Result> rs, bool recall)
    {
        var n = recall ? rs.Sum(r => r.RealHeals) : rs.Sum(r => r.Calls);
        var m = recall ? rs.Sum(r => r.RealMatched) : rs.Sum(r => r.CallsMatched);
        return n > 0 ? 100.0 * m / n : 0;
    }

    private static double Over(List<Result> rs) => rs.Sum(r => r.EstHeal) > 0 ? 100 * rs.Sum(r => r.EstOver) / rs.Sum(r => r.EstHeal) : 0;
}
