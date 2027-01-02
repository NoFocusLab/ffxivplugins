using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CombatPilot.Jobs;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using Shared;

namespace CombatPilot.Engine.Healing;

/// <summary>
/// Healing: reads the party for the heal planner. Listening (or paused): every few frames, what it WOULD do,
/// written next to what actually went out (you, or RSR), nothing pressed. Live: the Pilot asks for each slot
/// (<see cref="Choose"/>, <see cref="Press"/>) and every press is written with its reason. One file per duty
/// (fights/&lt;time&gt;-&lt;JOB&gt;.heal.tsv), lined up later against Combat Recorder's log of the same run.
/// </summary>
public sealed unsafe class HealShadow
{
    private readonly string dir;
    private StreamWriter? file;
    private string fileJob = "";
    private uint fileTerritory;
    private DateTime startedAt, nextEval = DateTime.MinValue, lastFlush = DateTime.MinValue;
    private string lastKey = "";
    private DateTime lastKeyAt = DateTime.MinValue;
    private readonly Dictionary<uint, string> statusNames = new();
    private readonly Dictionary<string, int> levelOf = new();
    /// <summary>Enemy cast bars as coming hits, sized by how hard each action landed before.</summary>
    private readonly HitWatch hits = new();
    private readonly DateTime clock0 = DateTime.UtcNow;
    /// <summary>Hits a heal is already called for (one answer per hit): name, when it lands.</summary>
    private readonly List<(string Name, double At)> answered = new();
    /// <summary>Tank busters a mit or shield went out for: on whom, when they land.</summary>
    private readonly List<(string Key, double At)> guarded = new();
    private readonly Dictionary<string, DateTime> heldLogged = new();
    private DateTime earlySince = DateTime.MinValue, groundRefused = DateTime.MinValue;
    public string Status { get; private set; } = "";
    public int Would { get; private set; }
    public int Did { get; private set; }

    public HealShadow()
    {
        dir = Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "fights");
        Directory.CreateDirectory(dir);
    }

    public void Tick(JobBinding job, GameState? g, bool inCombat, MitBridge? mit = null, bool live = false, bool log = true)
    {
        if (job.Def.Heals is not { } kit) { Close(); return; }
        if (DateTime.UtcNow < nextEval) return;
        nextEval = DateTime.UtcNow.AddMilliseconds(200);
        var me = Plugin.ObjectTable.LocalPlayer;
        var am = ActionManager.Instance();
        if (me == null || am == null) return;
        var inDuty = Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.BoundByDuty56];
        if (!inCombat && !inDuty) { Close(); return; }
        if (file != null && (fileJob != job.Def.Job || fileTerritory != Plugin.ClientState.TerritoryType)) Close();

        logging = log;
        if (live)
        {
            // The Pilot plans and presses per slot; here only the casts to learn from, and the alarm.
            var now0 = (DateTime.UtcNow - clock0).TotalSeconds;
            var seen = Read(job, kit, g, me, am, inCombat, inDuty);
            WatchCasts(seen, me, kit);
            Alarm(job, kit, seen, now0);
            return;
        }
        ResetLive();
        if (!log) return;
        var s = Read(job, kit, g, me, am, inCombat, inDuty);
        if (mit != null && inCombat) s.Incoming = mit.UpcomingHits();
        WatchCasts(s, me, kit);
        var gcdDetail = am->GetRecastGroupDetail(57);
        var gcdLeft = gcdDetail != null && gcdDetail->IsActive ? gcdDetail->Total - gcdDetail->Elapsed : 0;
        var gcdSlot = gcdLeft <= 0.6;
        var now = (DateTime.UtcNow - clock0).TotalSeconds;
        MarkAnswered(s, now);
        // Cooldowns Mit Planner's plan needs before they'd be back stay out of it (CooldownReserve).
        var plan = HealGame.Planned(Plugin.PluginInterface);
        var free = s.Ready;
        double? Held(string name) => HeldBy(job, kit, plan, name);
        if (plan.Count > 0) HoldForPlan(job, kit, s, plan);
        // A weave slot with nothing to weave can still have a GCD heal due next: show that too.
        HealDecision? Next() => HealPlanner.Decide(s, kit, gcdSlot) ?? (gcdSlot ? null : HealPlanner.Decide(s, kit, true));
        var d = Next();
        if (plan.Count > 0)
        {
            // What it would have called without the plan, when that one is held: in the log, to judge the rule by.
            var rule = s.Ready;
            s.Ready = free;
            var want = Next();
            s.Ready = rule;
            if (want != null && want.Action != d?.Action && Held(want.Action) is { } due && !(heldLogged.TryGetValue(want.Action, out var at0) && (DateTime.UtcNow - at0).TotalSeconds < 10))
            {
                heldLogged[want.Action] = DateTime.UtcNow;
                Write("held", want.Gcd ? "gcd" : "ogcd", want.Action, want.Target?.ToString() ?? (want.Aoe ? "party" : ""),
                    $"Mit Planner's plan needs it in {due:0}s; instead: {d?.Action ?? "nothing"}", s);
            }
        }
        if (d?.ForHit is { } fh) answered.Add((fh.Name, fh.LandsAt));
        if (d is { Guards: { } hit, Target: { } tank }) guarded.Add((tank.Key, hit.LandsAt));
        Status = d == null ? "no heal needed" : $"would: {d.Action}{(d.Target != null ? $" on {d.Target}" : "")}{(d.Where is { } w ? $" at {w.X:0.0},{w.Z:0.0}" : "")}";
        if (d == null) return;
        var key = $"{d.Action}|{d.Target?.Key}";
        // The same call repeated is one line (again after 3 s, so a held heal shows as still wanted).
        if (key == lastKey && (DateTime.UtcNow - lastKeyAt).TotalSeconds < 3) return;
        lastKey = key;
        lastKeyAt = DateTime.UtcNow;
        Would++;
        Write("would", d.Gcd ? "gcd" : "ogcd", (d.Via != null ? d.Via + " > " : "") + d.Action,
            d.Where is { } at ? $"ground {at.X:0.0},{at.Z:0.0}" : d.Target?.ToString() ?? (d.Aoe ? "party" : ""),
            d.Reason + (d.After > 0.05 ? $" (hold {d.After:0.0}s)" : ""), s);
    }

    private void MarkAnswered(HealState s, double now)
    {
        answered.RemoveAll(a => a.At < now - 5);
        foreach (var h in s.Incoming)
        {
            h.LandsAt = now + h.In;
            h.Answered = answered.Any(a => a.Name == h.Name && Math.Abs(a.At - h.LandsAt) < 1);
        }
        guarded.RemoveAll(a => a.At < now - 5);
        foreach (var h in s.Aimed.Concat(s.Incoming))
        {
            h.LandsAt = now + h.In;
            h.Guarded = guarded.Any(a => Math.Abs(a.At - h.LandsAt) < 1.5 && (h.Targets.Count == 0 || h.Targets.Contains(a.Key)));
        }
    }

    private static double? HeldBy(JobBinding job, HealKitDef kit, List<PlannedUse> plan, string name) =>
        HealGame.HeldFor(name, kit, plan, n => job.ByName.TryGetValue(n, out var b) ? b.Id : null, Gauge);

    private static void HoldForPlan(JobBinding job, HealKitDef kit, HealState s, List<PlannedUse> plan)
    {
        HealPlanReservation.Apply(s,name => HeldBy(job, kit, plan, name)); // single-target saves may use ReadyUnheld
    }

    // ================================================================ Live

    private readonly HealCredits credits = new();
    private readonly HealCasts casts = new();
    /// <summary>Other people's heals on a cast bar now, counted as landed (log).</summary>
    private string othersCasting = "";
    /// <summary>The last heal was refused only because the GCD had a moment left: its slot stays its own.</summary>
    public bool TooEarly { get; private set; }
    /// <summary>Not tried again until then: the game refused it, or (Esuna) it just went out.</summary>
    private readonly Dictionary<string, DateTime> waitUntil = new();
    /// <summary>A heal answering a hit about to land: press it at that time.</summary>
    private (HealDecision D, DateTime At)? held;
    /// <summary>Eukrasia is out for this heal: the next GCD is this one, not damage.</summary>
    private (HealDecision D, DateTime Until, DateTime NotBefore)? afterVia;
    private DateTime busyUntil = DateTime.MinValue, gcdReadySince = DateTime.MinValue, raiseSwiftAt = DateTime.MinValue;
    private HealState? current;
    private readonly Dictionary<string, double> lowSince = new(), lastPressFor = new();
    private double lastAlarm = double.MinValue;
    private bool logging = true;
    /// <summary>Heals pressed since loading (settings window).</summary>
    public int Pressed { get; private set; }

    private void ResetLive()
    {
        if (current == null && held == null && afterVia == null) return;
        current = null; held = null; afterVia = null;
        busyUntil = DateTime.MinValue;
        waitUntil.Clear(); lowSince.Clear(); lastPressFor.Clear(); credits.Clear(); casts.Clear();
    }

    /// <summary>
    /// Live: what healing does with this slot. Null: nothing, it's the damage planner's. A result with nothing to press
    /// (<paramref name="hold"/>) keeps the slot: a heal is queued, a hit is about to land, or Eukrasia is on its way.
    /// </summary>
    public HealDecision? Choose(JobBinding job, GameState g, MitBridge mit, bool inCombat, bool forGcd, int weaves, bool cantCast, out bool hold)
    {
        hold = false;
        var me = Plugin.ObjectTable.LocalPlayer;
        var am = ActionManager.Instance();
        if (job.Def.Heals is not { } kit || me == null || am == null || me.IsDead) return null;
        var utc = DateTime.UtcNow;
        var now = (utc - clock0).TotalSeconds;
        gcdReadySince = g.GcdRemaining > 0.05 ? DateTime.MaxValue : gcdReadySince == DateTime.MaxValue || gcdReadySince == DateTime.MinValue ? utc : gcdReadySince;
        // Just pressed (or in the game's queue until the GCD ends): a damage press now would replace it.
        if (utc < busyUntil) { hold = true; return null; }

        var s = Read(job, kit, g, me, am, inCombat, Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.BoundByDuty56]);
        s.NativeViaUp=d=>ViaUp(job,d,am);
        s.PreventionLead = (n, via, gcd) => HealArbiter.PreventionLead(g.GcdRemaining, via, gcd,
            gcd && job.ByName.TryGetValue(n, out var a) ? CastOf(a.Id) : 0);
        s.Moving = cantCast;
        if (inCombat) s.Incoming = mit.UpcomingHits();
        WatchCasts(s, me, kit);
        MarkAnswered(s, now);
        var plan = HealGame.Planned(Plugin.PluginInterface);
        if (plan.Count > 0) HoldForPlan(job, kit, s, plan);
        var ready = s.Ready;
        // The Pilot's own pet upkeep summons the faerie.
        s.Ready = (n, w) => n != kit.Pet?.Action && !(waitUntil.TryGetValue(n, out var until) && utc < until) && ready(n, w);
        if (s.ReadyUnheld is { } unheld) s.ReadyUnheld = (n, w) => !(waitUntil.TryGetValue(n, out var until) && utc < until) && unheld(n, w);
        WatchHeals(s, now);
        othersCasting = casts.Apply(s, kit, now);
        credits.Apply(s, kit, now);
        current = s;
        var idle = gcdReadySince == DateTime.MaxValue ? 0 : (utc - gcdReadySince).TotalSeconds;
        var slot = HealArbiter.Choose(s, kit, forGcd, g.GcdRemaining, idle, weaves, n => job.ByName.TryGetValue(n, out var a) ? CastOf(a.Id) : 0);

        // Eukrasia is up (or coming) for a heal: that heal takes the GCD, on whoever needs it most by now.
        if (afterVia is { } v)
        {
            var target = v.D.Target == null ? null : s.Members.FirstOrDefault(m => m.Key == v.D.Target.Key);
            if (utc > v.Until || (v.D.Target != null && target is not { Dead: false })) afterVia = null;
            else if (forGcd)
            {
                if (slot is { Hold: false, Do.Gcd: false }) return slot.Do;
                if(!ViaUp(job,v.D,am)||(v.D.AfterHit&&utc<v.NotBefore)) {hold=true;return null;}
                return slot is { Hold: false, Do: { Via: not null } fresh } ? fresh : v.D with { Target = target };
            }
        }

        // Swiftcast went out for a raise the game hasn't taken yet: no other cast gets it.
        if (forGcd && (utc - raiseSwiftAt).TotalSeconds < HealArbiter.SwiftcastKept && (slot == null || (slot.Do.Gcd && slot.Do.Action != kit.Raise?.Action)) &&
            HealArbiter.KeepsSwiftcast(s, kit))
        {
            Status = "Swiftcast kept for the raise";
            hold = true;
            return null;
        }

        var decision=HealSlotGate.Resolve(slot,s,forGcd,utc,ref held,out hold);
        if(slot is {Hold:true})Status=$"holding {slot.Do.Action} {slot.Wait:0.0}s: {slot.Do.Reason}";
        else if(slot==null&&!hold&&decision==null)Status="no heal needed";
        return decision;
    }

    /// <summary>Press the heal <see cref="Choose"/> gave. False: the game refused it (left alone for a second, so damage goes on).</summary>
    public bool Press(JobBinding job, GameState g, HealDecision d, out string pressed, out uint id)
    {
        pressed = d.Action; id = 0; TooEarly = false;
        var me = Plugin.ObjectTable.LocalPlayer;
        var am = ActionManager.Instance();
        if (job.Def.Heals is not { } kit || current is not { } s || me == null || am == null) return false;
        var utc = DateTime.UtcNow;
        var via = d.Via != null && !ViaUp(job, d, am);
        if (via) pressed = d.Via!;
        // With Eukrasia up the plain spell's button is the Eukrasian one (Eukrasian Prognosis II from 96).
        var button = via ? d.Via! : d.Via != null ? PlainOf(d) : d.Action;
        if (!job.ByName.TryGetValue(button, out var a)) { waitUntil[d.Action] = utc.AddSeconds(5); return false; }
        id = ButtonOf(am, a);
        var cast = d.Gcd && !via && !(d.Action == kit.Raise?.Action && s.Me?.Has(kit.Raise.Swiftcast) == true) ? CastOf(id) : 0;
        var target = via ? me.GameObjectId : TargetFor(id, d.Target, me) ?? me.GameObjectId;
        bool ok;
        if (d.Where is { } w)
        {
            // [Assumption] the floor is level with you at the party's centre, as Earthly Star's placement takes it.
            var at = new System.Numerics.Vector3((float)w.X, me.Position.Y, (float)w.Z);
            ok = am->UseActionLocation(ActionType.Action, id, 0xE000_0000, &at);
        }
        else
        {
            if (target != me.GameObjectId && target != d.Target?.ObjectId) Facing.Face(Plugin.TargetManager.Target!); // Pneuma: at the enemy
            ok = am->UseAction(ActionType.Action, id, target);
        }

        var now = (utc - clock0).TotalSeconds;
        var on = d.Where is { } p ? $"ground {p.X:0.0},{p.Z:0.0}" : d.Target?.ToString() ?? (d.Aoe ? "party" : "");
        if (!ok)
        {
            var code = am->GetActionStatus(ActionType.Action, id, target);
            // "Not yet ready" with the GCD still rolling: pressed at the edge of the game's queue. Again in a moment, and
            // the slot isn't damage's (the owner's Dec 24 run: a refused Aspected Benefic gave its GCD to Malefic).
            // The same just after it ran out by our clock: the game's can be a frame behind (the owner's Dec 24 runs: a refused
            // Raise and two refused Adloquiums each gave their GCD to damage 0.02-0.07 s later).
            if (d.Gcd && code == 582 && (utc - earlySince).TotalSeconds > 2) earlySince = utc;
            TooEarly = d.Gcd && code == 582 && (g.GcdRemaining > 0.05 || (utc - earlySince).TotalSeconds < 0.3);
            if (TooEarly) return false;
            // A placed heal can't wait in the game's queue as others do: again in a moment, once.
            if (d.Where != null && code == 0 && (utc - groundRefused).TotalSeconds > 2)
            {
                groundRefused = utc;
                waitUntil[d.Action] = utc.AddSeconds(0.12);
                return false;
            }
            // A raise with Swiftcast up is tried again at once: Swiftcast runs out.
            waitUntil[d.Action] = utc.AddSeconds(d.Action == kit.Raise?.Action && s.Me?.Has(kit.Raise.Swiftcast) == true ? 0.25 : 1);
            Write("refused", d.Gcd ? "gcd" : "ogcd", pressed, on, $"code {code}; {d.Reason}", s);
            return false;
        }
        busyUntil = utc.AddSeconds((d.Gcd ? g.GcdRemaining : 0) + 0.3);
        if (d.Action == kit.Raise?.Swiftcast) raiseSwiftAt = utc;
        if(via)afterVia=(d,utc.AddSeconds(g.GcdRemaining+3),
            d.AfterHit?utc.AddSeconds(Math.Max(0,d.After+HealArbiter.AfterHit)):DateTime.MinValue);
        else
        {
            afterVia = null;
            credits.Pressed(d, kit, s, cast + (d.Gcd ? g.GcdRemaining : 0), now);
            own = (d.Action, utc);
            if (d.Action == kit.Cleanse) waitUntil[d.Action] = utc.AddSeconds(5); // a debuff that keeps coming back isn't worth every GCD
            if (d.ForHit is { } fh) answered.Add((fh.Name, fh.LandsAt));
            if (d is { Guards: { } hit, Target: { } tank }) guarded.Add((tank.Key, hit.LandsAt));
        }
        foreach (var m in s.Members) if (d.Target == null ? d.Aoe : d.Target.Key == m.Key) lastPressFor[m.Key] = now;
        Pressed++;
        Status = $"pressed {pressed}{(on.Length > 0 ? $" on {on}" : "")}";
        Write("pressed", d.Gcd ? "gcd" : "ogcd", via ? $"{d.Via} (for {d.Action})" : d.Action, on, d.Reason, s);
        return true;
    }

    /// <summary>A heal the damage planner spends (a Lily about to go to waste) goes on whoever is lowest.</summary>
    public ulong DumpTarget(BoundAction a)
    {
        if (current is not { } s || a.IsAoe || a.CurePotency <= 0 || !a.CanTargetParty) return 0;
        return s.Members.Where(m => !m.Dead && m.Distance <= 30 && s.Ready(a.Name, m)).OrderBy(m => m.Frac).FirstOrDefault() is { IsMe: false } low ? low.ObjectId : 0;
    }

    /// <summary>
    /// Damage-planner actions kept back for healing now. Only with others to heal: alone, the damage rotation keeps its own.
    /// </summary>
    public HashSet<string> Kept(JobBinding job, GameState g)
    {
        if (job.Def.Heals is not { } kit || current is not { } s || s.Members.Count < 2) return new();
        double ReadyIn(string n) => job.ByName.TryGetValue(n, out var a) && g.Cooldowns.TryGetValue(a.CooldownGroup, out var cd)
            ? cd.Charges > 0 ? 0 : cd.NextChargeIn : 999;
        var plan = HealGame.Planned(Plugin.PluginInterface);
        return HealArbiter.Kept(kit, Gauge, ReadyIn, s.Mp, k => HealGame.PlanNeedsGauge(kit, k, plan,
            n => job.ByName.TryGetValue(n, out var b) ? b.Id : null, Gauge, ReadyIn)).ToHashSet();
    }

    /// <summary>Someone under the danger line for 3 s with nothing pressed for them: say so, with the game's reasons.</summary>
    private void Alarm(JobBinding job, HealKitDef kit, HealState s, double now)
    {
        if (s.Me is not { Dead: false }) { lowSince.Clear(); return; }
        foreach (var m in s.Members)
        {
            if (!s.InCombat || m.Dead || m.MaxHp <= 0 || m.Frac >= kit.Rules.Emergency) { lowSince.Remove(m.Key); continue; }
            lowSince.TryAdd(m.Key, now);
            if (now - lowSince[m.Key] < 3 || now - lastPressFor.GetValueOrDefault(m.Key, double.MinValue) < 3 || now - lastAlarm < 15) continue;
            lastAlarm = now;
            var am = ActionManager.Instance();
            var why = m.Distance > kit.Rules.Range ? $"{m.Distance:0} y away" : string.Join(", ", kit.Entries.Where(e => e.Kind is "single" or "tank" && (e.Kind != "tank" || m.Role == HealRole.Tank))
                .Select(e => e.Via != null ? null : !job.ByName.TryGetValue(e.Action, out var a) ? null
                    : s.Ready(e.Action, m) ? $"{e.Action} ready" : $"{e.Action} code {am->GetActionStatus(ActionType.Action, am->GetAdjustedActionId(a.Id), m.ObjectId)}")
                .OfType<string>().Take(6));
            Plugin.ChatGui.PrintError($"[Combat Pilot] {(m.IsMe ? "You have" : $"{m.Job} has")} been under {kit.Rules.Emergency * 100:0}% for 3 s and no heal went out. The healing log has the reasons.");
            Write("alarm", "", "", m.ToString(), $"nothing pressed for 3 s; {why}; last: {Status}", s);
        }
    }

    private static string PlainOf(HealDecision d) => d.Action.StartsWith(d.Via + "n ", StringComparison.Ordinal) ? d.Action[(d.Via!.Length + 2)..] : d.Action;

    /// <summary>Eukrasia is up: the plain spell's button shows the Eukrasian one.</summary>
    private static bool ViaUp(JobBinding job, HealDecision d, ActionManager* am) =>
        job.ByName.TryGetValue(PlainOf(d), out var plain) && am->GetAdjustedActionId(plain.Id) != plain.Id;

    /// <summary>
    /// What an action's button does now. Asked twice: Succor's becomes Concitation (96), and that Accession under Seraphism
    /// ([Assumption] in case the game's lookup takes one step at a time).
    /// </summary>
    private static uint ButtonOf(ActionManager* am, BoundAction a) => am->GetAdjustedActionId(am->GetAdjustedActionId(a.PressId));

    private static double CastOf(uint id)
    {
        var am = ActionManager.Instance();
        if (am == null) return 0;
        return Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(am->GetAdjustedActionId(am->GetAdjustedActionId(id))) is { } row ? row.Cast100ms / 10.0 : 0;
    }

    // ================================================================ reading and logging

    /// <summary>
    /// Enemy casts (fighting us, within 50 y) into the hit watcher, and its coming hits into the planner's
    /// list, unless Mit Planner's timeline already has a hit within a second of it.
    /// </summary>
    private void WatchCasts(HealState s, IPlayerCharacter me, HealKitDef? kit)
    {
        var now = (DateTime.UtcNow - clock0).TotalSeconds;
        var keys = s.Members.GroupBy(m => m.ObjectId).ToDictionary(g => g.Key, g => g.First().Key);
        var tanks = s.Members.Where(m => m.Role == HealRole.Tank && !m.Dead).ToList();
        var covers = kit?.Guard?.Covered.Split('|') ?? Array.Empty<string>();
        foreach (var m in tanks)
        {
            var own = m.Statuses.Keys.Where(HealGuard.TankMits.Contains).ToList();
            hits.Mitigation(m.Key, own, own.Count > 0 || covers.Any(m.Has), now);
        }
        // [Assumption] an enemy with 8x the tank's max HP is a boss (Mit Planner's trash mode reads it the same way).
        var bossHp = 8.0 * (tanks.Count > 0 ? tanks.Max(m => m.MaxHp) : me.MaxHp);
        foreach (var o in Plugin.ObjectTable)
        {
            if (o is not IBattleNpc n || n.IsDead || !n.IsCastingSafe() || n.CastActionId == 0) continue;
            if ((n.StatusFlags & Dalamud.Game.ClientState.Objects.Enums.StatusFlags.Hostile) == 0) continue;
            if (System.Numerics.Vector3.Distance(n.Position, me.Position) > 50) continue;
            var left = Math.Max(0, n.TotalCastTime - n.CurrentCastTime);
            hits.Casting(n.GameObjectId, n.CastActionId, keys.TryGetValue(n.CastTargetObjectId, out var k) ? k : null, left, now, n.Name.TextValue, n.MaxHp >= bossHp);
        }
        hits.Tick(now, s.Members.Where(m => !m.Dead && m.MaxHp > 0).ToDictionary(m => m.Key, m => m.Frac), live: true);
        hits.Merge(s, now, tanks.Select(m => m.Key).ToList(), keys.Values.ToList());
    }

    /// <summary>
    /// Heals on the cast bars of other actors; same-job actors are distinct. Estimate only the direct cure
    /// from the caster's own level and max HP, conservatively (their gear/stat details are unknown).
    /// Barriers and regen are not predicted; observed party effects are handled by the normal status reader.
    /// </summary>
    private void WatchHeals(HealState s, double now)
    {
        var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        foreach (var m in s.Members)
        {
            if (m.IsMe) continue;
            if (m.Dead || Plugin.ObjectTable.SearchById(m.ObjectId) is not IBattleChara c || !c.IsCastingSafe() || c.CastActionId == 0)
            { casts.Absent(m.Key, now, m.Dead); continue; }
            if (sheet.GetRowOrDefault(c.CastActionId) is not { } row || OtherCureHp(c) is not (> 0 and var hp))
            { casts.Absent(m.Key, now); continue; }
            casts.Casting(m.Key, c.CastActionId, row.Name.ExtractText(), hp, Reached(s, row, m, c.CastTargetObjectId), Math.Max(0, c.TotalCastTime - c.CurrentCastTime), now, display: m.Job);
        }
    }

    /// <summary>A heal you clicked on the Heal Board, waiting for its slot: counted like a cast, so nothing doubles it.</summary>
    public void Clicked(uint id, ulong target, double gcdLeft)
    {
        if (current is not { } s || s.Me is not { } me || Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id) is not { } row) return;
        casts.Casting("your click", id, row.Name.ExtractText(), CureHp(id), Reached(s, row, me, target), gcdLeft + row.Cast100ms / 10.0, (DateTime.UtcNow - clock0).TotalSeconds);
    }

    private static double OtherCureHp(IBattleChara caster) => JobBinding.CureOf(caster.CastActionId, caster.Level) *
        HealPlanner.HpPerPotency(caster.Level, caster.MaxHp) * 0.8; // conservative estimate, not own gear or crit

    private double CureHp(uint id)
    {
        if (Plugin.ObjectTable.LocalPlayer is not { } me) return 0;
        return JobBinding.CureOf(id, me.Level) * HealPlanner.HpPerPotency(me.Level, me.MaxHp, HealGame.Stats(Plugin.DataManager, me.Level));
    }

    private static List<HealMember> Reached(HealState s, Lumina.Excel.Sheets.Action row, HealMember by, ulong target)
    {
        var at = s.Members.FirstOrDefault(m => m.ObjectId == target);
        if (row.EffectRange == 0) return at != null ? new() { at } : row.CanTargetParty ? new() : new() { by };
        var centre = row.CanTargetParty ? at : by;
        if (centre == null) return new(); // target unknown; don't forecast the wrong group
        return s.Members.Where(m => !m.Dead && Math.Sqrt(Math.Pow(m.X - centre.X, 2) + Math.Pow(m.Z - centre.Z, 2)) <= row.EffectRange).ToList();
    }

    /// <summary>Our last heal press, to tell it from the plan's or yours when the game shows it.</summary>
    private (string Action, DateTime At) own;

    /// <summary>The kit's name for an action seen under its upgraded one (Helios Conjunction: Aspected Helios).</summary>
    private static string KitName(JobBinding job, HealKitDef kit, string name)
    {
        if (kit.Entries.Any(e => e.Action == name) || !job.ByName.TryGetValue(name, out var used)) return name;
        var am = ActionManager.Instance();
        if (am == null) return name;
        return kit.Entries.FirstOrDefault(e => job.ByName.TryGetValue(e.Action, out var a) && am->GetAdjustedActionId(a.Id) == used.Id)?.Action ?? name;
    }

    /// <summary>An action went out (seen by the Pilot): logged if it's one of the kit's.</summary>
    public void Used(JobBinding job, string name)
    {
        if (job.Def.Heals is not { } kit) return;
        name = KitName(job, kit, name);
        // Not our press (Mit Planner's plan, or you): its regen or barrier counts from now.
        if (current is { } cur && kit.Entries.FirstOrDefault(e => e.Action == name) is { Kind: "aoe" } entry && !(own.Action == name && (DateTime.UtcNow - own.At).TotalSeconds < 5))
        {
            var at = (DateTime.UtcNow - clock0).TotalSeconds;
            credits.Other(entry, kit, cur, job.ByName.TryGetValue(name, out var ca) ? CastOf(ca.Id) : 0, at);
            // A pre-hit shield is not an answer to damage that hasn't landed. Credits prevent duplicate
            // presses while the effect is on its way; actual post-hit HP still decides recovery.
        }
        if (file == null) return;
        // Damage on the GCD with someone hurt: the party's HP then, so the log shows whether a heal should have gone.
        if (current is { } s && s.InCombat && job.ByName.TryGetValue(name, out var ua) && ua is { IsGcd: true, Def.Potency: > 0 } &&
            s.Members.Any(m => !m.Dead && m.Frac < 0.75 && m.Distance <= kit.Rules.Range) && !kit.Entries.Any(e => e.Action == name))
            Write("damage", "gcd", name, "", othersCasting.Length > 0 ? $"being cast: {othersCasting}" : s.Moving ? "no cast heals (moving or an AoE coming)" : "", s);
        // Only the heals themselves: Eukrasia also goes before Eukrasian Dosis (damage), so it says nothing.
        if (!kit.Entries.Any(e => e.Action == name) && !kit.Upkeep.Any(u => u.Action == name) &&
            name != kit.Raise?.Action && name != kit.Raise?.Swiftcast && name != kit.Raise?.Free && name != kit.Lucid && name != kit.Pet?.Action && name != kit.Cleanse &&
            name != kit.Link?.Action && name != kit.Link?.End &&
            name is not (EarthlyStar.Name or EarthlyStar.Detonate)) return;
        Did++;
        Write("did", "", name, "", "", null);
    }

    /// <summary>A call from outside the planner (Earthly Star) into the same log.</summary>
    public void Note(string action, string target, string reason)
    {
        Would++;
        Write("would", "ogcd", action, target, reason, null);
    }

    /// <summary>The heal size in use and what it came from, so the next log can be checked against real heals.</summary>
    private static string Sizes()
    {
        if (Plugin.ObjectTable.LocalPlayer is not { } me) return "";
        var st = HealGame.Stats(Plugin.DataManager, me.Level);
        var used = st != null && HealPlanner.FromStats(me.Level, st) != null;
        return FormattableString.Invariant($"HP per potency {HealPlanner.HpPerPotency(me.Level, me.MaxHp, st):0.00} from {(used ? "stats" : "max HP share")} (share alone: {HealPlanner.HpPerPotency(me.Level, me.MaxHp):0.00}); level {me.Level}, max HP {me.MaxHp}, ") +
               (st == null ? "weapon damage under this sync unknown" : FormattableString.Invariant($"Mind {st.Mind:0}, Determination {st.Determination:0}, weapon damage {st.WeaponDamage:0}"));
    }

    public void Close()
    {
        file?.Flush();
        file?.Dispose();
        file = null;
        lastKey = "";
    }

    private void Write(string kind, string slot, string action, string target, string reason, HealState? s)
    {
        if (!logging) return;
        if (file == null)
        {
            startedAt = DateTime.UtcNow;
            fileJob = Plugin.ObjectTable.LocalPlayer?.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "";
            fileTerritory = Plugin.ClientState.TerritoryType;
            var path = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{fileJob}.heal.tsv");
            file = new StreamWriter(path, append: false, Encoding.UTF8);
            file.WriteLine($"# Combat Pilot healing (would: not pressed; pressed: Combat Pilot, Live; did: seen going out). territory {fileTerritory}; local start {DateTime.Now:yyyy-MM-dd HH:mm:ss}; {Sizes()}");
            file.WriteLine("local\tt\tkind\tslot\taction\ttarget\treason\tparty");
        }
        var party = s == null ? "" : string.Join(" ", s.Members.Select(m =>
            $"{(m.IsMe ? "me" : m.Job)}:{(m.Dead ? "dead" : $"{m.Frac * 100:0}")}{(m.Distance > 30 ? "(far)" : "")}"));
        file.WriteLine($"{DateTime.Now:HH:mm:ss.fff}\t{(DateTime.UtcNow - startedAt).TotalSeconds:0.00}\t{kind}\t{slot}\t{action}\t{target}\t{reason}\t{party}");
        if ((DateTime.UtcNow - lastFlush).TotalSeconds > 5) { file.Flush(); lastFlush = DateTime.UtcNow; }
    }

    private HealState Read(JobBinding job, HealKitDef kit, GameState? g, IPlayerCharacter me, ActionManager* am, bool inCombat, bool inDuty)
    {
        var s = new HealState
        {
            InCombat = inCombat,
            InDuty = inDuty,
            Mp = me.CurrentMp,
            Moving = g?.PlayerMoving ?? false,
            PetOut = kit.Pet == null ? null : HasPet(me),
            // When the last enemy dies (one about to die doesn't end the pull for the others).
            FightEndsIn = g == null ? 999 : g.Enemies.Where(e => e.InCombat).Select(e => e.Ttk).DefaultIfEmpty(g.TargetTtk).Max(),
        };
        var chars = new List<IBattleChara>();
        if (Plugin.PartyList.Length > 0)
        {
            foreach (var p in Plugin.PartyList)
                if (p.GameObject is IBattleChara c) chars.Add(c);
        }
        if (!chars.Any(c => c.GameObjectId == me.GameObjectId)) chars.Insert(0, me);
        // Trust and Duty Support: the NPCs aren't in the party list (as Combat Recorder found).
        if (chars.Count == 1)
            foreach (var o in Plugin.ObjectTable)
                if (o is IBattleNpc n && (int)n.BattleNpcKind == NpcPartyMember && System.Numerics.Vector3.Distance(n.Position, me.Position) < 60) chars.Add(n);
        foreach (var c in chars)
        {
            var role = c.ClassJob.ValueNullable?.Role ?? 2;
            var m = new HealMember
            {
                Key = c.GameObjectId.ToString("X"),
                ObjectId = c.GameObjectId,
                Job = c.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "",
                Role = role == 1 ? HealRole.Tank : role == 4 ? HealRole.Healer : HealRole.Dps,
                IsMe = c.GameObjectId == me.GameObjectId,
                Hp = c.CurrentHp,
                MaxHp = c.MaxHp,
                Shield = c.MaxHp * c.ShieldPercentage / 100.0,
                Dead = c.IsDead || c.CurrentHp == 0,
                Distance = Math.Max(0, System.Numerics.Vector3.Distance(c.Position, me.Position) - c.HitboxRadius),
                X = c.Position.X,
                Z = c.Position.Z,
            };
            // How long they've been dead (a raise waits a few seconds for a co-healer's).
            if (m.Dead) { diedAt.TryAdd(c.GameObjectId, DateTime.UtcNow); m.DeadFor = (DateTime.UtcNow - diedAt[c.GameObjectId]).TotalSeconds; }
            else diedAt.Remove(c.GameObjectId);
            foreach (var st in c.StatusList)
            {
                if (st.StatusId == 0) continue;
                if (st.StatusId == FeyUnionGiver) continue; // same name as the one on who it heals
                m.Statuses[StatusName(st.StatusId)] = st.RemainingTime;
                if (st.RemainingTime is 0 or > 4 && Dispellable(st.StatusId)) m.Cleansable = true;
            }
            s.Members.Add(m);
        }
        // [Assumption] NPCs whose job doesn't name a tank: the one with the most HP is it.
        if (s.Members.Count > 1 && s.Members.All(m => m.Role != HealRole.Tank) && chars.Any(c => c is IBattleNpc))
            s.Members.Where(m => !m.IsMe).OrderByDescending(m => m.MaxHp).First().Role = HealRole.Tank;
        s.Gauge = Gauge;
        // While Fey Union runs, Aetherpact's button is Dissolve Union.
        if (kit.Link is { } link && job.ByName.TryGetValue(link.Action, out var pact)) s.Linked = am->GetAdjustedActionId(pact.Id) != pact.Id;
        s.ReadyIn = name => job.ByName.TryGetValue(name, out var ra) ? RecastLeft(am, ButtonOf(am, ra)) : 999;
        // Heal sizes [Estimate]: the tooltip's cure potency at your level x HP per potency (HealPlanner.HpPerPotency).
        // From your stats where the formula is known, without crits: a crit is a bonus, not something to plan on.
        var perPotency = HealPlanner.HpPerPotency(me.Level, me.MaxHp, HealGame.Stats(Plugin.DataManager, me.Level));
        s.HealHp = name => job.ByName.TryGetValue(name, out var ba) ? ba.CurePotency * perPotency : 0;
        // Aggro set: every enemy fighting us is targeting a tank.
        var tanks = s.Members.Where(m => m.Role == HealRole.Tank && !m.Dead).Select(m => m.ObjectId).ToHashSet();
        var fighting = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => !n.IsDead && n.IsTargetable &&
            (n.StatusFlags & Dalamud.Game.ClientState.Objects.Enums.StatusFlags.InCombat) != 0 &&
            (n.StatusFlags & Dalamud.Game.ClientState.Objects.Enums.StatusFlags.Hostile) != 0 &&
            System.Numerics.Vector3.Distance(n.Position, me.Position) < 50).ToList();
        // Not just targeting the tank (a body pull): the tank has hit every one of them, or the first heal
        // tick pulls them off (the owner). Without Combat Recorder there's no way to tell: held, the safe side.
        s.TankHoldsAggro = tanks.Count > 0 && fighting.Count > 0 && fighting.All(n =>
            tanks.Contains(n.TargetObjectId) && Plugin.ObjectTable.SearchById(n.TargetObjectId) is IBattleChara t &&
            TankHit(n.EntityId, t.EntityId));
        s.Ready = LiveHealReadiness.Bind(job,kit,s,me.Level,LevelOf,id => am->GetAdjustedActionId(id),a => ButtonOf(am,a),
            (id,who) => TargetFor(id,who,me), id => OwnRecastLeft(am,id),
            (id,target,recast)=>am->GetActionStatus(ActionType.Action,id,target,recast,false));
        return s;
    }

    /// <summary>In range and line of sight (the status check covers neither). Not facing them (565) doesn't stop a heal.</summary>
    private static bool Reaches(uint id, IPlayerCharacter me, ulong who)
    {
        if (Plugin.ObjectTable.SearchById(who) is not { } o) return false;
        var rc = ActionManager.GetActionInRangeOrLoS(id, (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)me.Address, (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)o.Address);
        return rc is 0 or 565;
    }

    /// <summary>
    /// Who the game wants this pressed on: the member when it can go on one, your enemy for a heal that is an attack
    /// (Pneuma), else yourself (Soteria works through Kardia, party heals are around you). Null: out of reach, or no enemy.
    /// </summary>
    private static ulong? TargetFor(uint id, HealMember? who, IPlayerCharacter me)
    {
        if (Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id) is not { } row) return me.GameObjectId;
        if (who is { IsMe: false } && (row.CanTargetParty || who.Dead)) return Reaches(id, me, who.ObjectId) ? who.ObjectId : null;
        if (row.CanTargetHostile && !row.CanTargetParty && !row.CanTargetSelf)
            return Plugin.TargetManager.Target is IBattleNpc { IsDead: false } n && Reaches(id, me, n.GameObjectId) ? n.GameObjectId : null;
        return me.GameObjectId;
    }

    private const uint FeyUnionGiver = 1222; // Status sheet: "Allowing regeneration of HP over time"; 1223 is on the one healed
    /// <summary>Seconds until it can be pressed (an action with charges: until the next charge, 0 with one left).</summary>
    private static double RecastLeft(ActionManager* am, uint id)
    {
        if (!am->IsRecastTimerActive(ActionType.Action, id)) return 0;
        var elapsed = am->GetRecastTimeElapsed(ActionType.Action, id);
        if (ActionManager.GetMaxCharges(id, 0) <= 1) return Math.Max(0, am->GetRecastTime(ActionType.Action, id) - elapsed);
        var each = ActionManager.GetAdjustedRecastTime(ActionType.Action, id) / 1000.0;
        return am->GetCurrentCharges(id) > 0 || each <= 0 ? 0 : each - elapsed % each;
    }
    private const int NpcPartyMember = 9; // BattleNpcSubKind.NpcPartyMember (Trust / Duty Support)
    private readonly Dictionary<uint, bool> dispellable = new();
    private bool Dispellable(uint id)
    {
        if (!dispellable.TryGetValue(id, out var can))
            dispellable[id] = can = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>().GetRowOrDefault(id)?.CanDispel ?? false;
        return can;
    }

    /// <summary>A GCD action's own recast besides the GCD (Pneuma), seconds left; 0 when it only has the GCD.</summary>
    private static double OwnRecastLeft(ActionManager* am, uint id)
    {
        var group = am->GetRecastGroup((int)ActionType.Action, id);
        if (group is < 0 or 57) return 0;
        var d = am->GetRecastGroupDetail(group);
        return d != null && d->IsActive ? Math.Max(0, d->Total - d->Elapsed) : 0;
    }

    private readonly Dictionary<ulong, DateTime> diedAt = new();

    /// <summary>Healing gauges from the job gauge (Addersgall, Lily, Aetherflow); anything else: 99 (the game checks).</summary>
    private static double Gauge(string name)
    {
        try
        {
            return name switch
            {
                "Addersgall" => Plugin.JobGauges.Get<Dalamud.Game.ClientState.JobGauge.Types.SGEGauge>().Addersgall,
                "Lily" => Plugin.JobGauges.Get<Dalamud.Game.ClientState.JobGauge.Types.WHMGauge>().Lily,
                "Faerie" => Plugin.JobGauges.Get<Dalamud.Game.ClientState.JobGauge.Types.SCHGauge>().FairyGauge,
                "Aetherflow" => Plugin.JobGauges.Get<Dalamud.Game.ClientState.JobGauge.Types.SCHGauge>().Aetherflow,
                _ => 99,
            };
        }
        catch (Exception) { return 99; }
    }

    private static bool HasPet(IPlayerCharacter me)
    {
        foreach (var o in Plugin.ObjectTable)
            if (o is IBattleNpc n && n.OwnerId == me.EntityId && n.BattleNpcKind == Dalamud.Game.ClientState.Objects.Enums.BattleNpcSubKind.Pet) return true;
        return false;
    }

    private readonly Dalamud.Plugin.Ipc.ICallGateSubscriber<uint, uint, double> lastHit =
        Plugin.PluginInterface.GetIpcSubscriber<uint, uint, double>("CombatRecorder.LastHit");

    private bool TankHit(uint enemy, uint tank)
    {
        try { var ago = lastHit.InvokeFunc(enemy, tank); return ago >= 0 && ago < 60; }
        catch (Exception) { return false; }
    }

    private string StatusName(uint id)
    {
        if (statusNames.TryGetValue(id, out var n)) return n;
        n = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>().GetRowOrDefault(id)?.Name.ExtractText() ?? $"#{id}";
        statusNames[id] = n;
        return n;
    }

    private int LevelOf(uint id)
    {
        var k = id.ToString();
        if (levelOf.TryGetValue(k, out var l)) return l;
        l = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(id)?.ClassJobLevel ?? 1;
        levelOf[k] = l;
        return l;
    }
}
