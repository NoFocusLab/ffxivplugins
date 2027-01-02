using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Shared;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;

namespace MitPlanner;

/// <summary>A cooldown that should be pressed soon, for the callout window.</summary>
public sealed record Prompt(
    PlanEntry Entry,
    TimelineEvent Event,
    CatalogEntry? Ability,
    float SecondsToPress,   // negative = press time has passed
    float SecondsToHit,
    bool Done,
    bool NotReady,          // still on cooldown, so it can't be pressed yet
    int AutoPresses,        // how many times auto-use has pressed it this pull
    bool Skipped,           // condition says this one isn't for you (e.g. buster on the other tank)
    TargetCheck? Target,    // who the mechanic targets, when the entry has a condition
    string? SendTo,         // OT Sent Mits: name of the player it'll be cast on; healers: "on Tank", "at arena center"
    bool Placed = false,    // Earthly Star placed; SecondsToPress now counts to the detonation
    bool CostsGcd = false, // goes in a GCD slot, not between two GCDs
    PendingMitigation? Pending = null);

/// <summary>
/// Watches the plan against the running timeline: which cooldowns are coming due, whether you
/// pressed them, and (only when allowed) presses them for you.
/// </summary>
public sealed class PlanTracker : IDisposable
{
    /// <summary>Re-press an auto-use cooldown if it hasn't gone off within this long.</summary>
    public const double AutoRetrySeconds = 0.25;

    private readonly Configuration config;
    private readonly TimelineRunner runner;
    private readonly Targeting targeting;
    private readonly ArenaCenter arena;
    private readonly Dictionary<Guid, PlanPressState> states = new();
    private readonly List<Prompt> active = new();
    private readonly List<(PlanEntry Entry, TimelineEvent Event, PendingMitigation Pending)> pendingAssessments = new();
    private DateTime assessedAt = DateTime.MinValue;

    /// <summary>A planned GCD keeps the slots at most this long (s): a refused spell mustn't stop everything else.</summary>
    private const double ClaimSeconds = 6;

    /// <summary>
    /// A planned GCD (Eukrasian Prognosis, Afflatus Rapture...) is being pressed now: Combat Pilot leaves the next GCD
    /// slot to it (IPC "MitPlanner.GcdClaimed").
    /// </summary>
    public bool GcdClaimed { get; private set; }

    public IReadOnlyList<Prompt> Active => active;

    public PlanTracker(Configuration config, TimelineRunner runner, Targeting targeting, ArenaCenter arena)
    {
        this.arena = arena;
        this.config = config;
        this.runner = runner;
        this.targeting = targeting;
        runner.PullStarted += states.Clear;
        runner.JumpedBack += OnJumpedBack;
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        runner.PullStarted -= states.Clear;
        runner.JumpedBack -= OnJumpedBack;
        Plugin.Framework.Update -= OnUpdate;
    }

    /// <summary>The fight looped back: re-arm every planned cooldown for mechanics that will repeat.</summary>
    private void OnJumpedBack(float newTime)
    {
        var plan = CurrentPlan();
        if (plan == null) return;
        foreach (var entry in plan)
            if (runner.FindByKey(entry.EventKey) is { } ev && ev.Time >= newTime)
                states.Remove(entry.Id);
    }

    public List<PlanEntry>? CurrentPlan()
    {
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null || runner.Fight == null) return null;
        return config.PlanFor(runner.Fight.TerritoryId, player.ClassJob.RowId);
    }

    /// <summary>
    /// Every plan entry still to press within the horizon: its action and seconds until its press time (0 when due
    /// now). Whether or not auto-use is on: a cooldown you press yourself needs to be up too.
    /// </summary>
    public IEnumerable<(uint ActionId, float In)> StillToPress(float horizon) =>
        PlanProjection.StillToPress(horizon, runner.Running, runner.Preview, config.PlanEnabled, CurrentPlan(), runner.Now,
            runner.FindByKey, id => states.TryGetValue(id,out var st) && (st.Done || st.Placed),
            id=>active.Any(p=>p.Entry.Id==id&&p.Skipped),ActionState.Get,Timing.PressBefore,
            e=>runner.Fight is { } f?config.TagFor(f,e.Label):MechanicType.Other,
            e=>states.TryGetValue(e.Id,out var st)?NativeProgress(e,st):default,
            id=>states.TryGetValue(id,out var st)&&st.Interrupted,e=>Timing.Deadline(e).GcdRoom);

    /// <summary>Only a completed mitigation with its effect observed on the appropriate living targets counts.
    /// A pending/disabled/missed press, an expired or consumed shield, or unknown recipients is not coverage.</summary>
    public bool ConfirmedCoverage(TimelineEvent ev, MechanicType type) => ConfirmedEffects(ev, type).Count > 0;

    /// <summary>Exact anonymized live actor keys and effect names; each is revalidated by Combat Pilot.
    /// Only a completed plan press with protection on all recipients counts. Empty means unknown.</summary>
    public Dictionary<string, string> ConfirmedEffects(TimelineEvent ev, MechanicType type)
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (runner.Fight is not { } fight) return new();

        return PlanProjection.Confirmed(ev,type,runner.Now,config.PlanEnabled,runner.Running,runner.Preview,CurrentPlan(),
            me == null ? null : NativeActor(me), id => states.TryGetValue(id,out var st) && st.Done,
            () => targeting.Check(fight,ev),
            id => Plugin.ObjectTable.SearchById(id) is IBattleChara c ? NativeActor(c) : null,
            () => Plugin.PartyList.Select(p => new ProjectionParty(p.EntityId,p.CurrentHP,p.GameObject is IBattleChara c ? c.GameObjectId : 0)),
            Placement.IsTank,NativeStatuses);
    }

    private void OnUpdate(IFramework framework)
    {
        assessedAt = DateTime.UtcNow;
        active.Clear();
        pendingAssessments.Clear();
        GcdClaimed = false;
        WatchMoving();
        if (!runner.Running || runner.Fight == null || !config.PlanEnabled) return;

        var plan = CurrentPlan();
        if (plan == null || plan.Count == 0) return;

        var now = runner.Now;
        foreach (var entry in plan)
        {
            var ev = runner.FindByKey(entry.EventKey);
            if (ev == null) continue;

            var ability = ActionCatalog.Find(entry.ActionId);
            var isGcd = ability?.IsGcd ?? Timing.IsGcd(entry.ActionId);
            var costsGcd = isGcd || HealerKits.AlsoRollsGcd(entry.ActionId);
            var matures = HealerKits.MatureSeconds(entry.ActionId) > 0;
            // Press early enough to finish LeadSeconds before the hit (cast time, Eukrasia first,
            // GCD room and Earthly Star's maturing included: see Timing).
            var pressAt = ev.Time - Timing.PressBefore(entry);
            var finishAt = ev.Time - entry.LeadSeconds;
            var showFrom = pressAt - config.CalloutHeadsUp;
            if (now > ev.Time + 1f + entry.OpenAfterHit() && states.TryGetValue(entry.Id, out var over)) LogOutcome(entry, ability, over, null);
            if (!PendingMitigation.AssessWindow(pressAt - now, ev.Time - now, config.CalloutHeadsUp, entry.OpenAfterHit())) continue;

            var show = PendingMitigation.DisplayWindow(pressAt - now, config.CalloutHeadsUp);
            if (!states.TryGetValue(entry.Id, out var st)) { st = new PlanPressState(); if (show) states[entry.Id] = st; }
            var status = ActionState.Get(entry.ActionId);
            var resource = MissingTankResource(entry.ActionId);

            // Targeting condition: decided live, so it follows tank swaps and late markers.
            TargetCheck? target = null;
            var applies = true;
            if (entry.Condition != TargetCondition.Always || entry.Placement == EntryPlacement.OnTank)
            {
                var t = targeting.Check(runner.Fight!, ev);
                target = t;
                if (entry.Condition != TargetCondition.Always)
                    applies = PlanProjection.Applies(entry, t, Placement.IsTank);
            }
            var targetUnknown = entry.Condition != TargetCondition.Always && target is { Source: TargetSource.Unknown };

            // OT Sent Mits: cast on whoever the mechanic targets; fall back to the co-tank.
            ulong sendTarget = 0;
            string? sendName = null;
            if (entry.SendToTarget && ability?.CanTargetAlly == true)
            {
                var me = Plugin.ObjectTable.LocalPlayer;
                sendTarget = target is { Source: not TargetSource.Unknown, TargetObjectId: not 0 } t2 && !t2.IsMe
                    ? t2.TargetObjectId
                    : Targeting.CoTankObjectId();
                sendName = sendTarget != 0 ? Plugin.ObjectTable.SearchById(sendTarget)?.Name.TextValue : null;
                if (sendTarget == 0 || sendTarget == me?.GameObjectId) applies = false; // nobody to send it to
            }

            // Placement (healers): on the tank / on you / on the boss / at the arena center.
            var place = entry.SendToTarget ? PressTarget.Default : Placement.Resolve(entry, ability, target, runner, arena);
            if (place.Label != null) sendName = place.Label;

            // Eligibility is visible to the healer even before the user's callout appears.
            // Do not start, announce, press or mutate a plan entry before its existing display window.
            if (!show)
            {
                if (BuildPending(entry, ev, ability, status, st, target, sendTarget, place, applies && !targetUnknown,
                    costsGcd, matures, entry.LeadSeconds >= 0 && resource == null, pressAt - now, ev.Time - now) is { } early)
                    pendingAssessments.Add((entry, ev, early));
                continue;
            }

            if (!st.Started)
            {
                PlanProjection.StartObservation(st,status,DateTime.UtcNow);
                if (config.ChatCallouts)
                    Plugin.ChatGui.Print($"[MitPlanner] {ability?.Name ?? "Cooldown"} for {ev.Label} in {pressAt - now:0}s");
            }

            PlanProjection.ObserveDue(st, pressAt - now, DateTime.UtcNow, !CombatPilotLive());
            if (!st.Done) CheckDone(entry, st, status, isGcd, matures);
            if (st.Done) LogOutcome(entry, ability, st, ev.Time - now);
            // A heal for after the hit waits until someone is hurt; one for the tank, until that tank is.
            var needed = entry.LeadSeconds >= 0 || matures && !st.Placed ||
                         (entry.Placement == EntryPlacement.OnTank && place.ObjectId != 0 ? Hurt(place.ObjectId) : PartyHurt());
            if (!st.Done && now >= pressAt && now <= ev.Time + entry.OpenAfterHit())
                st.Waiting = !config.AllowAutoUse || !entry.AutoUse ? "auto-use is off"
                    : targetUnknown ? "target unknown"
                    : !applies ? "not for this target"
                    : costsGcd && !entry.AllowGcdAutoUse && !CombatPilotLive() ? "a GCD, and Combat Pilot isn't Live"
                    : place.Unresolved ? "no spot or tank known"
                    : !needed ? "nobody hurt"
                    : resource ?? (status.OnCooldown && !isGcd && !st.Placed ? $"on cooldown, {status.Remaining:0.0}s left"
                    : moving && Timing.CastSeconds(entry.ActionId) > 0 ? "moving"
                    : "the game didn't take it");


            // Auto-use: only with both switches on, from the press time until the mechanic lands, never in preview.
            // Press, then press again every 0.25s until it actually goes off. The game queues
            // off-GCD abilities during animation lock (and a GCD in the last part of the GCD),
            // so a repeat press while queued is harmless.
            // GCD spells: only when allowed on the entry, or while Combat Pilot is Live, which then leaves them the slot
            // (the owner, Dec 25 2026: healer plans may press GCD shields when healing Live).
            // Never auto-press when the condition says it isn't for you, or we can't tell yet.
            if (!st.Done && applies && config.AllowAutoUse && entry.AutoUse && !runner.Preview &&
                (!costsGcd || entry.AllowGcdAutoUse || CombatPilotLive()) && !place.Unresolved &&
                PlanProjection.AutoPressWindow(entry,ev,now,pressAt,config.TagFor(runner.Fight!,ev.Label),st,NativeProgress(entry,st),
                    Timing.Deadline(entry) with { Ready = status.OnCooldown ? status.Remaining : 0 }) &&
                needed && resource == null &&
                !(moving && Timing.CastSeconds(entry.ActionId) > 0))
            {
                if(costsGcd&&!(status.OnCooldown&&!isGcd)&&(ActionState.Castable(HealerKits.PressId(entry.ActionId),place.ObjectId)||
                    PlanProjection.FreshPrerequisite(entry,NativeProgress(entry,st),HealerKits.PressId(entry.ActionId))))
                {
                    st.ClaimedAt ??= DateTime.UtcNow;
                    GcdClaimed |= (DateTime.UtcNow - st.ClaimedAt.Value).TotalSeconds < ClaimSeconds;
                }
                if ((DateTime.UtcNow - st.LastAutoPress).TotalSeconds >= AutoRetrySeconds)
                {
                    st.LastAutoPress = DateTime.UtcNow; // throttles retries even when the game refuses a press
                    if (Press(entry, st, status, isGcd, matures, now >= finishAt, sendTarget, place))
                    {
                        st.AutoPresses++;
                        if (st.AutoPresses > 1)
                            Plugin.Log.Debug($"[MitPlanner] Auto-use retry #{st.AutoPresses - 1} for {entry.EventKey} / action {entry.ActionId}");
                    }
                }
            }

            // Completed exact-hit obligations survive briefly hidden UI prompts until impact or actual effect loss.
            var pending = BuildPending(entry, ev, ability, status, st, target, sendTarget, place, applies && !targetUnknown,
                costsGcd, matures, needed && resource == null, pressAt - now, ev.Time - now);
            if (pending != null) pendingAssessments.Add((entry, ev, pending));
            // Keep a finished prompt on screen briefly as confirmation, independently of scheduled ownership.
            if (st.Done && (DateTime.UtcNow-st.DoneAt).TotalSeconds>1.5) continue;
            var notReady = status.OnCooldown && !st.Done && !isGcd && !st.Placed;
            active.Add(new Prompt(entry, ev, ability,
                (st.Placed ? finishAt : pressAt) - now, ev.Time - now, st.Done, notReady, st.AutoPresses,
                !applies && !targetUnknown && !st.Done, target, sendName, st.Placed, costsGcd, pending));
        }

        active.Sort((a, b) => a.SecondsToPress.CompareTo(b.SecondsToPress));
    }

    // Exact event-scoped eligibility, derived from the same resolved condition, placement, resources
    // and cooldown used by OnUpdate to actually press the action. No clamped StillToPress timestamp.
    private PendingMitigation? BuildPending(PlanEntry entry, TimelineEvent ev, CatalogEntry? ability, AbilityStatus status, PlanPressState st,
        TargetCheck? target, ulong sendTarget, PressTarget place, bool applies, bool costsGcd, bool matures, bool needed,
        float due, float hitIn)
    {
        if (runner.Fight is not { } fight) return null;
        var me = Plugin.ObjectTable.LocalPlayer;
        ProjectionActor? Actor(ulong id) => Plugin.ObjectTable.SearchById(id) is IBattleChara c ? NativeActor(c) : null;
        ProjectionAction Action(uint pressId, ulong resolved)
        {
            var adjusted = ActionState.Adjusted(pressId);
            var prereq = HealerKits.Prereq(entry.ActionId);
            var row = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(adjusted);
            return new(adjusted, ActionState.Castable(pressId, resolved),
                prereq == 0 || adjusted != pressId || (me != null && ActionState.Castable(prereq, me.GameObjectId)),
                status.OnCooldown,status.Remaining,Timing.CastSeconds(entry.ActionId),row?.EffectRange,row?.Range??0,
                prereq!=0?Timing.RecastSeconds(prereq):0,Timing.Deadline(entry).GcdRoom);
        }
        var probe = new PlanProbe(runner.Running, runner.Preview, config.PlanEnabled, config.AllowAutoUse,
            CombatPilotLive, moving,
            st.Done, st.Placed, !needed, needed, target, sendTarget, place, ability, me != null ? NativeActor(me) : null,
            () => targeting.Check(fight, ev), Actor,
            () => Plugin.PartyList.Select(p => new ProjectionParty(p.EntityId, p.CurrentHP, p.GameObject is IBattleChara c ? c.GameObjectId : 0)),
            Action,Placement.IsTank,NativeProgress(entry,st),st,DateTime.UtcNow,NativeStatuses);
        return PlanProjection.Assess(entry, ev, config.TagFor(fight, ev.Label), probe, due, hitIn);
    }

    internal static ProjectionActor NativeActor(IBattleChara c) => new(c.GameObjectId, c.EntityId, c is IPlayerCharacter pc ? pc.ClassJob.RowId : 0,
        c.CurrentHp,c.IsDead,c.Position,c.Name.TextValue,c is IPlayerCharacter player?player.Level:100);

    private static NativePlanProgress NativeProgress(PlanEntry entry,PlanPressState st)
    {
        var me=Plugin.ObjectTable.LocalPlayer;
        var casting=me!=null&&Shared.CastBar.IsCastingSafe(me);
        return new(casting?me!.CastActionId:0,casting?Math.Max(0,me!.TotalCastTime-me.CurrentCastTime):0,
            ActionState.Adjusted(HealerKits.PressId(entry.ActionId)),ActionState.CurrentGcd(),st.MainPressedAt,st.PrereqUp,
            casting?me!.CastTargetObjectId:0,st.LateStart);
    }

    private static IEnumerable<ProjectionStatus> NativeStatuses(ulong id)
    {
        if(Plugin.ObjectTable.SearchById(id) is not IBattleChara c)return Array.Empty<ProjectionStatus>();
        var sheet=Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>();
        return c.StatusList.Where(s=>s.StatusId!=0).Select(s=>new ProjectionStatus(sheet.GetRowOrDefault(s.StatusId)?.Name.ExtractText()??"",s.RemainingTime,s.SourceId));
    }

    /// <summary>On-demand fresh signed deadline for eligible observations from the same running event.</summary>
    public PendingMitigation[] PendingFor(TimelineEvent ev)
    {
        return PlanProjection.Fresh(pendingAssessments, ev, runner.Running, runner.Preview, config.PlanEnabled,
            (DateTime.UtcNow - assessedAt).TotalSeconds, CurrentPlan(), id => states.TryGetValue(id, out var st) && st.Done, runner.Now, Timing.PressBefore);
    }

    private static string? MissingTankResource(uint actionId)
    {
        if (Plugin.ObjectTable.LocalPlayer is not { } me) return null;
        if (actionId == 7393 && me.ClassJob.RowId == 32 && me.CurrentMp < TankMits.TbnMp)
            return "not enough MP for The Blackest Night";
        if (TankMits.SpendsOath(actionId) && me.ClassJob.RowId == 19 &&
            Plugin.JobGauges.Get<Dalamud.Game.ClientState.JobGauge.Types.PLDGauge>().OathGauge < TankMits.OathCost)
            return "not enough Oath";
        return null;
    }

    private Dalamud.Plugin.Ipc.ICallGateSubscriber<bool>? pilotLive;
    private bool pilotLiveSeen;
    private DateTime pilotLiveAt = DateTime.MinValue;

    /// <summary>Combat Pilot is Live: it's healing for you, and leaves a planned GCD its slot.</summary>
    private bool CombatPilotLive()
    {
        if ((DateTime.UtcNow - pilotLiveAt).TotalSeconds < 0.5) return pilotLiveSeen;
        pilotLiveAt = DateTime.UtcNow;
        try { pilotLiveSeen = (pilotLive ??= Plugin.PluginInterface.GetIpcSubscriber<bool>("CombatPilot.Live")).InvokeFunc(); }
        catch (Exception) { pilotLiveSeen = false; } // not loaded
        return pilotLiveSeen;
    }

    /// <summary>Someone in the party is under 90%. True when there's no party list to read (Duty Support).</summary>
    private static bool PartyHurt()
    {
        if (Plugin.PartyList.Length < 2) return true;
        foreach (var m in Plugin.PartyList)
            if (m.CurrentHP > 0 && m.MaxHP > 0 && m.CurrentHP < m.MaxHP * 0.9f) return true;
        return false;
    }

    /// <summary>This member is under 90%. True when their HP can't be read.</summary>
    private static bool Hurt(ulong objectId) =>
        Plugin.ObjectTable.SearchById(objectId) is not Dalamud.Game.ClientState.Objects.Types.ICharacter c || c.MaxHp == 0 || c.CurrentHp < c.MaxHp * 0.9f;

    /// <summary>One line per planned press in dalamud.log: when it went out, or why it didn't (no names).</summary>
    private void LogOutcome(PlanEntry entry, CatalogEntry? ability, PlanPressState st, float? toHit)
    {
        if (st.Logged) return;
        st.Logged = true;
        if (runner.Preview) return;
        var what = $"{ability?.Name ?? $"#{entry.ActionId}"} for {entry.EventKey} (planned {entry.LeadSeconds:0.0}s before)";
        Plugin.Log.Information(st.Done && toHit is { } t
            ? $"[MitPlanner] plan: {what}: went out {(t >= 0 ? $"{t:0.0}s before" : $"{-t:0.0}s after")} the hit{(st.AutoPresses == 0 ? ", not by auto-use" : "")}"
            : $"[MitPlanner] plan: {what}: missed, {(st.Waiting.Length > 0 ? st.Waiting : "never due")}");
    }

    private System.Numerics.Vector3 lastPos;
    private DateTime lastPosAt = DateTime.MinValue;
    private bool moving;

    /// <summary>Walking breaks a cast, so a cast spell waits until you stand still.</summary>
    private void WatchMoving()
    {
        if (Plugin.ObjectTable.LocalPlayer is not { } me) return;
        var since = (DateTime.UtcNow - lastPosAt).TotalSeconds;
        if (since < 0.1) return;
        moving = since < 0.6 && System.Numerics.Vector3.Distance(me.Position, lastPos) / since > 0.5;
        lastPos = me.Position;
        lastPosAt = DateTime.UtcNow;
    }

    /// <summary>Did it go off? Off-GCDs: went on cooldown (or spent a charge) after the callout began.
    /// GCDs: the GCD was last started by it. Earthly Star: placed, then detonated (or expired).</summary>
    private static void CheckDone(PlanEntry entry, PlanPressState st, AbilityStatus status, bool isGcd, bool matures) =>
        PlanProjection.CheckDone(entry,st,status,isGcd,matures,()=>DateTime.UtcNow,ActionState.Adjusted,ActionState.GcdUsedWithin,ActionState.GcdStartedWithin,NativeProgress(entry,st));

    /// <summary>One auto-press. Returns false when there was nothing to press yet.</summary>
    private static bool Press(PlanEntry entry, PlanPressState st, AbilityStatus status, bool isGcd, bool matures, bool finishTime,
        ulong sendTarget, PressTarget place)
    {
        // Earthly Star: place it (at the press time), then press it again at the finish time to detonate.
        if (matures)
        {
            if (st.Placed) return finishTime && ActionState.Use(entry.ActionId);
            if (status.OnCooldown) return false;
            return place.Location is { } at ? ActionState.UseAt(entry.ActionId, at) : ActionState.Use(entry.ActionId);
        }

        if (!isGcd && status.OnCooldown) return false;
        if (ActionState.TurnedInto(entry.ActionId)) return false;

        // Sage: Eukrasia first; once it's up, Diagnosis/Prognosis is the Eukrasian version.
        var pressId = HealerKits.PressId(entry.ActionId);
        if (HealerKits.Prereq(entry.ActionId) is var prereq and not 0 && ActionState.Adjusted(pressId) == pressId)
            return ActionState.Use(prereq);

        var ok = place.Location is { } loc ? ActionState.UseAt(pressId, loc)
               : place.ObjectId != 0 ? ActionState.Use(pressId, place.ObjectId)
               : sendTarget != 0 ? ActionState.Use(pressId, sendTarget)
               : ActionState.Use(pressId);
        PlanProjection.RecordAccepted(st,ok,isGcd,DateTime.UtcNow,entry.ActionId,
            place.Location==null?(place.ObjectId!=0?place.ObjectId:sendTarget):0); // exact explicit native main press, never prep
        return ok;
    }
}
