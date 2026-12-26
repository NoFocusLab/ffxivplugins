using System;
using System.Collections.Generic;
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
    bool CostsGcd = false); // goes in a GCD slot, not between two GCDs

/// <summary>
/// Watches the plan against the running timeline: which cooldowns are coming due, whether you
/// pressed them, and (only when allowed) presses them for you.
/// </summary>
public sealed class PlanTracker : IDisposable
{
    private sealed class State
    {
        public bool Started;
        public DateTime StartedAt;
        public bool Placed;          // Earthly Star is on the field
        public bool PrereqUp;        // Eukrasia was seen up (its spell then uses it up)
        public DateTime? MainPressedAt; // a GCD spell's auto-press was accepted at
        public bool CooldownAtStart;
        public int ChargesAtStart;
        public bool Done;
        public DateTime DoneAt;
        public DateTime LastAutoPress = DateTime.MinValue;
        public int AutoPresses;
        public DateTime? ClaimedAt;     // since when it has kept GCD slots for itself
        public bool Logged;             // its outcome is in the log
        public string Waiting = "";     // why it wasn't pressed, last time it was due
    }

    /// <summary>Re-press an auto-use cooldown if it hasn't gone off within this long.</summary>
    public const double AutoRetrySeconds = 0.25;

    private readonly Configuration config;
    private readonly TimelineRunner runner;
    private readonly Targeting targeting;
    private readonly ArenaCenter arena;
    private readonly Dictionary<Guid, State> states = new();
    private readonly List<Prompt> active = new();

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
    public IEnumerable<(uint ActionId, float In)> StillToPress(float horizon)
    {
        if (!runner.Running || runner.Preview || !config.PlanEnabled || CurrentPlan() is not { } plan) yield break;
        var now = runner.Now;
        foreach (var entry in plan)
        {
            if (runner.FindByKey(entry.EventKey) is not { } ev || ev.Time + entry.OpenAfterHit() < now) continue;
            if (states.TryGetValue(entry.Id, out var st) && (st.Done || st.Placed)) continue;
            var due = Math.Max(0, ev.Time - Timing.PressBefore(entry) - now);
            if (due <= horizon) yield return (entry.ActionId, due);
        }
    }

    private void OnUpdate(IFramework framework)
    {
        active.Clear();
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
            if (now < showFrom || now > ev.Time + 1f + entry.OpenAfterHit()) continue;

            if (!states.TryGetValue(entry.Id, out var st)) { st = new State(); states[entry.Id] = st; }
            var status = ActionState.Get(entry.ActionId);

            // Targeting condition: decided live, so it follows tank swaps and late markers.
            TargetCheck? target = null;
            var applies = true;
            if (entry.Condition != TargetCondition.Always || entry.Placement == EntryPlacement.OnTank)
            {
                var t = targeting.Check(runner.Fight!, ev);
                target = t;
                if (entry.Condition != TargetCondition.Always)
                    applies = t.Source != TargetSource.Unknown && entry.Condition switch
                    {
                        TargetCondition.IfTargeted => t.IsMe,
                        TargetCondition.IfNotTargeted => !t.IsMe,
                        TargetCondition.IfTankTargeted => Placement.IsTank(t.TargetObjectId),
                        _ => true,
                    };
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

            if (!st.Started)
            {
                st.Started = true;
                st.StartedAt = DateTime.UtcNow;
                st.CooldownAtStart = status.OnCooldown;
                st.ChargesAtStart = status.Charges;
                if (config.ChatCallouts)
                    Plugin.ChatGui.Print($"[MitPlanner] {ability?.Name ?? "Cooldown"} for {ev.Label} in {pressAt - now:0}s");
            }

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
                    : status.OnCooldown && !isGcd && !st.Placed ? $"on cooldown, {status.Remaining:0.0}s left"
                    : moving && Timing.CastSeconds(entry.ActionId) > 0 ? "moving"
                    : "the game didn't take it";

            // Auto-use: only with both switches on, from the press time until the mechanic lands, never in preview.
            // Press, then press again every 0.25s until it actually goes off. The game queues
            // off-GCD abilities during animation lock (and a GCD in the last part of the GCD),
            // so a repeat press while queued is harmless.
            // GCD spells: only when allowed on the entry, or while Combat Pilot is Live, which then leaves them the slot
            // (the owner, Dec 25 2026: healer plans may press GCD shields when healing Live).
            // Never auto-press when the condition says it isn't for you, or we can't tell yet.
            if (!st.Done && applies && config.AllowAutoUse && entry.AutoUse && !runner.Preview &&
                (!costsGcd || entry.AllowGcdAutoUse || CombatPilotLive()) && !place.Unresolved &&
                now >= pressAt && now <= ev.Time + entry.OpenAfterHit() &&
                needed &&
                !(moving && Timing.CastSeconds(entry.ActionId) > 0))
            {
                if (costsGcd && !(status.OnCooldown && !isGcd) && ActionState.Castable(HealerKits.PressId(entry.ActionId), place.ObjectId))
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

            // Keep a finished prompt on screen briefly as confirmation.
            if (st.Done && (DateTime.UtcNow - st.DoneAt).TotalSeconds > 1.5) continue;

            // A GCD "on cooldown" is just the GCD rolling; a placed Earthly Star is waiting to detonate.
            var notReady = status.OnCooldown && !st.Done && !isGcd && !st.Placed;
            active.Add(new Prompt(entry, ev, ability,
                (st.Placed ? finishAt : pressAt) - now, ev.Time - now, st.Done, notReady, st.AutoPresses,
                !applies && !targetUnknown && !st.Done, target, sendName, st.Placed, costsGcd));
        }

        active.Sort((a, b) => a.SecondsToPress.CompareTo(b.SecondsToPress));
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
    private void LogOutcome(PlanEntry entry, CatalogEntry? ability, State st, float? toHit)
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
    private static void CheckDone(PlanEntry entry, State st, AbilityStatus status, bool isGcd, bool matures)
    {
        var done = false;
        if (matures)
        {
            // Star on the field: the button has turned into Stellar Detonation.
            var starOut = ActionState.Adjusted(entry.ActionId) != entry.ActionId;
            if (starOut) st.Placed = true;
            else if (st.Placed) done = true; // detonated (or it went off by itself)
        }
        else if (isGcd)
        {
            // [Assumption] the GCD's recast records the spell that went off (Eukrasian Diagnosis, not
            // the Diagnosis button). Two more ways to tell, so it's never cast twice if that's wrong:
            // Eukrasia was up and is now used up; or the GCD started after our accepted press.
            done = ActionState.GcdUsedWithin(entry.ActionId, (float)(DateTime.UtcNow - st.StartedAt).TotalSeconds);
            var pressId = HealerKits.PressId(entry.ActionId);
            if (HealerKits.Prereq(entry.ActionId) != 0)
            {
                var up = ActionState.Adjusted(pressId) != pressId;
                if (up) st.PrereqUp = true;
                else if (st.PrereqUp) done = true;
            }
            if (st.MainPressedAt is { } at && (DateTime.UtcNow - at).TotalSeconds > 0.3 &&
                ActionState.GcdStartedWithin((float)(DateTime.UtcNow - at).TotalSeconds + 0.1f))
                done = true;
        }
        else
        {
            // Once it's been seen ready, any later cooldown start counts as "pressed".
            if (st.CooldownAtStart && !status.OnCooldown)
            {
                st.CooldownAtStart = false;
                st.ChargesAtStart = status.Charges;
            }
            done = (!st.CooldownAtStart && status.OnCooldown) ||
                   (status.MaxCharges > 1 && status.Charges < st.ChargesAtStart);
        }
        if (!done) return;
        st.Done = true;
        st.DoneAt = DateTime.UtcNow;
    }

    /// <summary>One auto-press. Returns false when there was nothing to press yet.</summary>
    private static bool Press(PlanEntry entry, State st, AbilityStatus status, bool isGcd, bool matures, bool finishTime,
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
        if (ok && isGcd) st.MainPressedAt ??= DateTime.UtcNow;
        return ok;
    }
}
