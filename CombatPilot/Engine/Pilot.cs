using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using CombatPilot.Jobs;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace CombatPilot.Engine;

/// <summary>
/// The main loop. Every frame: keep the job binding current, watch what gets used (for the logs),
/// and when a GCD or a weave window comes up, plan. Live: press the plan's first move. Listen:
/// only record how it compares with what the other pilot pressed.
/// Safety: if the planner fails, or something was usable but nothing was pressed for two GCDs,
/// a fixed safe priority takes over; if that also stalls for two more GCDs, the pilot pauses and
/// tells you.
/// </summary>
public sealed unsafe partial class Pilot : IDisposable
{
    private readonly Configuration config;
    private readonly MitBridge mit = new();
    private readonly DangerBridge danger = new();
    public Mover Mover { get; } = new();
    /// <summary>Is the pull still being gathered (2-minute burst and potions wait)?</summary>
    public PullWatch Pull { get; } = new();
    private readonly RsrBridge rsr = new();
    public FightLog Log { get; }
    public DancePartner Partner { get; }
    public PartyBuffTracker Party { get; } = new();
    public OpenerRunner Opener { get; } = new();
    public MitBridge Mit => mit;

    public JobBinding? Job { get; private set; }
    public PilotMode Mode { get; private set; }
    /// <summary>Kill switch: Live acts as Off until resumed.</summary>
    public bool Paused { get; private set; }
    public Decision? LastGcd { get; private set; }
    public Decision? LastWeave { get; private set; }
    /// <summary>The game state of the last plan (for the Pilot tab's AoE line).</summary>
    public GameState? LastState { get; private set; }
    /// <summary>Healers: the heal planner. Live it takes the slots it needs from damage; listening it only logs what it would do.</summary>
    public readonly Healing.HealShadow Heal = new();
    /// <summary>Astrologian's Earthly Star (ground-placed; burst on trash, pre-heal before raidwides).</summary>
    public readonly Healing.EarthlyStar Star = new();
    private DateTime starNext = DateTime.MinValue;
    private string starLastLogged = "";
    private DateTime starLoggedAt = DateTime.MinValue;
    public string Status
    {
        get => status;
        private set { status = value; StatusLog(value); }
    }
    private string status = "";
    private string lastLoggedStatus = "";

    /// <summary>
    /// Every change of what the pilot is doing (numbers ignored), with job and mode, to status.log next
    /// to the fight logs: why a fight didn't start when no fight log was written. Kept under 256 KB.
    /// </summary>
    private void StatusLog(string s)
    {
        var key = System.Text.RegularExpressions.Regex.Replace(s, @"[0-9.]+", "#");
        var job = Job?.Def.Job ?? "-";
        key = $"{job} {Mode} {(Paused ? "paused" : "")} {key}";
        if (key == lastLoggedStatus) return;
        lastLoggedStatus = key;
        try
        {
            var path = System.IO.Path.Combine(Plugin.PluginInterface.GetPluginConfigDirectory(), "status.log");
            var fi = new System.IO.FileInfo(path);
            if (fi.Exists && fi.Length > 256 * 1024) System.IO.File.Move(path, path + ".old", true);
            System.IO.File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.f}\t{job}\t{Mode}{(Paused ? " (paused)" : "")}\t{s}\n");
        }
        catch { /* best effort */ }
    }
    public bool SafeMode { get; private set; }

    private uint jobId;
    private int level;
    private DateTime nextPlan = DateTime.MinValue;
    private DateTime lastPress = DateTime.MinValue;
    private uint lastPressId;
    private uint lastAnnouncedJob;
    private bool wasInFight;
    private bool killHeld;

    // Stall detection.
    private DateTime? stallSince;
    private DateTime lastStallWarn = DateTime.MinValue, lastSafeRetry = DateTime.MinValue;
    private DateTime? safeSince;

    // What actually got used (observed from the recast timers).
    private uint lastGcdAction;
    private float lastGcdElapsed;
    private readonly Dictionary<int, (int Charges, float Elapsed)> lastCd = new();
    private Decision? pendingGcd;
    private Decision? pendingWeave;
    private bool weaveUsedThisWindow;

    public Pilot(Configuration config)
    {
        this.config = config;
        Log = new FightLog(config.KeepFights);
        Partner = new DancePartner(config);
        Sequence.onPress = StopWalking;
        Sequence.note = s => Log.Note("sequence " + s);
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        Heal.Close();
        rsr.Reload(); // never leave RSR unloaded behind us (it comes back off)
        Mover.Halt(""); // a walk under way would carry on without us
        Mover.Bmr.Restore(); // BossMod's own positional/margin settings back
        Mover.RestoreCamera();
        Log.End();
    }

    public void SetPaused(bool paused, string why)
    {
        if (Paused == paused) return;
        Paused = paused;
        Plugin.ChatGui.Print($"[Combat Pilot] {(paused ? "Paused" : "Resumed")}{(why.Length > 0 ? $": {why}" : "")}.");
        if (paused) { SafeMode = false; stallSince = safeSince = null; Mover.Halt("paused"); }
    }

    private void OnUpdate(IFramework fw)
    {
        try { Tick(); }
        catch (Exception ex) { Plugin.Log.Error(ex, "Combat Pilot tick failed"); }
    }

    /// <summary>Follow has your movement this frame: Live, in a duty, on your feet and free to walk.</summary>
    private bool Following(Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter me, bool inCombat)
    {
        var may = config.Follow && Mode == PilotMode.Live && !Paused && !Opener.Active && !Sequence.Running && !me.IsDead &&
                  (Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.BoundByDuty56]);
        foreach (var f in new[] { ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.OccupiedInCutSceneEvent,
                     ConditionFlag.WatchingCutscene, ConditionFlag.Occupied, ConditionFlag.OccupiedInEvent, ConditionFlag.Jumping })
            may &= !Plugin.Condition[f];
        if (!may) { Mover.StopFollow(); return false; }
        return Mover.Follow(me, inCombat, danger, config.FollowName, config.FollowRange);
    }

    private DateTime healErrorAt = DateTime.MinValue;

    /// <summary>Healing's look at the fight. An error in it must never stop the rest: the damage and heals still go out.</summary>
    private void WatchHealing(bool inCombat, bool flying)
    {
        try { Heal.Tick(Job!, LastState, inCombat, mit, flying, config.HealShadow); }
        catch (Exception ex)
        {
            if ((DateTime.UtcNow - healErrorAt).TotalSeconds < 10) return; // it can fail every frame: one log line is enough
            healErrorAt = DateTime.UtcNow;
            Plugin.Log.Error(ex, "Healing watch failed; the rotation carries on");
            Log.Note($"healing watch failed: {ex.GetType().Name}");
        }
    }

    private void Tick()
    {
        rsr.Tick();
        KillSwitch();
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null) { Job = null; Mover.Bmr.Restore(); return; }

        // Job / level changes: rebind, and turn RSR off or hand it back.
        var cj = me.ClassJob.RowId;
        if (cj != jobId || me.Level != level || Job == null)
        {
            // Manual pause persists across jobs; a diagnostic stall no longer changes pause state.
            SafeMode = false; stallSince = safeSince = null;
            if (cj != jobId) Opener.Reset();
            jobId = cj;
            level = me.Level;
            var abbr = me.ClassJob.ValueNullable?.Abbreviation.ExtractText() ?? "";
            var def = JobLibrary.For(abbr);
            Job = def == null ? null : new JobBinding(def, abbr, level);
            if (Job != null && cj != lastAnnouncedJob)
            {
                lastAnnouncedJob = cj;
                var m = config.ModeFor(Job.Def.Job);
                Plugin.ChatGui.Print($"[Combat Pilot] {Job.Def.Job}: {m}{(m == PilotMode.Off ? " (set Listen or Live for this job in /pilot)" : "")}.");
            }
            nextPotionCheck = DateTime.MinValue;
            var mode = Job == null ? PilotMode.Off : config.ModeFor(Job.Def.Job);
            if (mode == PilotMode.Live && config.UnloadRsr) rsr.KeepUnloaded();
            else if (mode == PilotMode.Live && config.TurnOffRsr && !Paused) rsr.TurnOff();
            else if (mode != PilotMode.Live) HandBackRsr();
        }
        Mode = Job == null ? PilotMode.Off : config.ModeFor(Job.Def.Job);
        if (Job == null || Mode == PilotMode.Off) { Mover.StopFollow(); Status = Job == null ? "No job file for this job" : "Off"; EndFight(); Mover.Bmr.Restore(); return; }
        // Two pilots fight over the controls: while Live, RSR is unloaded (or kept off) even if its own
        // settings turn it on (start on countdown, auto-on). Paused counts as Live: you take over, not RSR.
        if (Mode == PilotMode.Live && config.UnloadRsr) rsr.KeepUnloaded();
        else if (Mode == PilotMode.Live && !Paused && config.TurnOffRsr) rsr.KeepOff();

        Opener.WatchCountdown(Plugin.Condition[ConditionFlag.InCombat]);

        PlayerFrameGate.Dispatch<(bool InCombat, bool Following)>(GameState.PlayerAvailable(), () => PrepareFrame(me), Observe, context => AfterObserve(me, context), () =>
        {
            ResetStallTimers(); if (!Plugin.Condition[ConditionFlag.InCombat]) EndFight(); Mover.Halt("player cannot act");
        });
    }

    private (bool InCombat, bool Following)? PrepareFrame(Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter me)
    {

        // Countdown: the opener's first action goes out at its prepull time (Live only).
        if (Mode == PilotMode.Live && !Paused && OpenerRunner.Countdown() != null)
        {
            var g0 = GameState.Read(Job!);
            if (Opener.CheckCountdown(Job!, config.TogglesFor(Job!.Def.Job), g0) is { } first) Press(first, g0);
            if (!Opener.Active) { Status = Opener.Status; return null; }
        }

        var inCombat = Plugin.Condition[ConditionFlag.InCombat];
        // Follow (bar toggle, apart from auto-move). Up here: between packs nothing below runs.
        var following = Following(me, inCombat);
        // Pet jobs: Carbuncle out at all times (resummoned after a death, a raise or a zone change).
        if (Mode == PilotMode.Live && !Paused && config.KeepPetOut && !Opener.Active && PetUpkeep(me, inCombat)) return null;
        if (Mode == PilotMode.Live && !Paused && config.FightBack && !Opener.Active) FightBack(me);
        if (Mode == PilotMode.Live && !Paused && (Plugin.TargetManager.Target is not Dalamud.Game.ClientState.Objects.Types.IBattleChara target || !GameState.IsDamageable(target)))
            ClearDowntimeStall();
        if (Mode == PilotMode.Live && !Paused && !Opener.Active && DowntimeUpkeep(me)) return null;
        if (Mode == PilotMode.Live && !Paused && !Opener.Active && !Sequence.Running && Job!.Def.Job == "DNC" &&
            Partner.Update(me, inCombat, GameState.Read(Job!).GcdRemaining, Log.Note)) return null;
        var flying = Mode == PilotMode.Live && !Paused;
        if (config.HealShadow || flying) WatchHealing(inCombat, flying);
        if (flying && !inCombat && !Opener.Active && HealBetweenPulls(me)) return null;
        if (flying && !inCombat && !Opener.Active && RaiseBetweenPulls(me)) return null;
        if (Job!.Def.Job == "AST" && (Mode != PilotMode.Live || Paused)) StarShadow(inCombat);
        if (!inCombat && !Opener.Active && !MayEngage())
        {
            // Nothing below runs: end auto-move's walk here, or it carries on with a friendly targeted.
            if (!following) Mover.Halt("");
            EndFight(); moverStatus = Mover.Status; return null;
        }
        if (!wasInFight)
        {
            wasInFight = true;
            var place = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()
                .GetRowOrDefault(Plugin.ClientState.TerritoryType)?.PlaceName.ValueNullable?.Name.ExtractText() ?? "";
            Log.Start(Job!.Def.Job, Paused && Mode == PilotMode.Live ? "Paused" : Mode.ToString(), place);
            Party.StartFight();
        }
        Party.Update(mit);

        return (inCombat, following);
    }

    private void AfterObserve(Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter me, (bool InCombat, bool Following) context)
    {
        var (inCombat, following) = context;


        // Auto-move (Live, not paused, bar toggle on): mechanics (BossMod) first, then positionals and your rules.
        var rules = config.TogglesFor(Job!.Def.Job).Move;
        if (!rules.Initialized) { Mover.Defaults(rules, me.ClassJob.ValueNullable?.Role ?? 0); config.Save(); }
        // During the opener nothing is planned: give auto-move the opener's next GCDs and a fresh view.
        var movePlan = LastGcd;
        if (Opener.Active)
        {
            movePlan = Opener.Upcoming();
            if ((DateTime.UtcNow - openerStateAt).TotalSeconds > 0.25)
            {
                LastState = GameState.Read(Job!, Party, mit, danger, config.AutoMove);
                openerStateAt = DateTime.UtcNow;
                if (Opener.TargetAvailability(inCombat, LastState, openerStateAt) == OpenerTargetAction.Stop)
                {
                    movePlan = null;
                    if (!inCombat) { EndFight(); return; }
                }
            }
        }
        // (Moving during mudras and Ten Chi Jin is fine: since patch 7.1 movement doesn't cancel Ten Chi Jin.)
        Pull.Update(Plugin.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat]);
        followed = following;
        if (Facing.Watch(me, Plugin.TargetManager.Target) && Mode == PilotMode.Live && !Paused)
            Log.Note($"{Log.FightTime:0.0}s turned away from the target by something else (a gaze?): attacks held {TurnHold.HoldSeconds:0.0} s");
        dashBack.Track(Environment.TickCount64 / 1000.0, me.Position);
        if (!following) Mover.Update(me, Job!, LastState, movePlan, rules, danger, Mode == PilotMode.Live && !Paused && config.AutoMove);
        moverStatus = Mover.Status;
        FeedBossMod(movePlan);
        SprintOut(me, inCombat);

        var am = ActionManager.Instance();
        if (me.IsCasting) lastCastSeen = DateTime.UtcNow;
        PlayerFrameGate.DispatchSlots(am != null, me.IsCasting, () => TickSlots(me, inCombat));
    }

    private void TickSlots(Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter me, bool inCombat)
    {

        // Live, in combat, standing still: keep facing the target (auto-attacks, the next action).
        if (Mode == PilotMode.Live && !Paused && inCombat && !Mover.Moving) Facing.Keep(Plugin.TargetManager.Target);

        // A multi-button action in progress (mudras): finish it before anything else.
        if (!Sequence.Running && Mode == PilotMode.Live && !Paused && inCombat && Job!.IsDancing())
        {
            var gs = GameState.Read(Job!);
            var dance = gs.Statuses.ContainsKey("Technical Step") ? "Technical Step" : "Standard Step";
            if (Job!.ByName.TryGetValue(dance, out var da) && da.Def.Sequence != null)
            {
                Sequence.Resume(da, 1);
                Log.Note($"took over a {dance} under way");
            }
        }
        GameState g = null!;
        bool forGcd = false;
        HashSet<string> kept = null!;
        PlayerFrameGate.DispatchActions(SequenceRoute, PendingPlanRoute, PrepareSlot, ManualRoute,
            RaiseRoute, HealRoute, OpenerRoute, ScheduleDamage);
        bool SequenceRoute()
        {
            if (Sequence.Running)
            {
                if (!PlayerFrameGate.Live(Mode == PilotMode.Live, Paused)) Sequence.Abort("paused");
                else { planning = null; Sequence.Tick(Job!, GameState.Read(Job!)); return true; }
            }

            return false;
        }
        bool PendingPlanRoute()
        {
            // Planning runs off the game thread; its result is used on a later frame if still current.
            if (planning != null)
            {
                if (!planning.IsCompleted) return true;
                var (d, forGcdPlanned, at) = planning.Result;
                planning = null;
                Act(d, forGcdPlanned, at);
                return true;
            }
            return false;
        }
        bool PrepareSlot()
        {
            if (DateTime.UtcNow < nextPlan) return false;
            nextPlan = DateTime.UtcNow.AddMilliseconds(80);

            g = GameState.Read(Job!, Party, mit, danger, config.AutoMove);
            if (g.AnimationLock > 0.05) { if (g.GcdRemaining <= 0.05) ResetStallTimers(); return false; }
            if (KnockbackGuard(g, me)) return false;
            if (LimitBreakPending(g)) return false;

            forGcd = g.GcdRemaining <= config.QueueWindow;
            if (!forGcd && g.GcdRemaining < Sim.OgcdLock + 0.05) return false; // too late to weave, too early to queue
            if (!forGcd && weaveUsedThisWindow && Planner.WeavesBetween(0, g.GcdRemaining) == 0) return false;

            // A heal you clicked on the Heal Board waits for this kind of slot: Cooldown Grid presses it, nothing else goes in.
            if (Mode == PilotMode.Live && !Paused && BoardHeal(g, forGcd)) return false;
            if (Mode == PilotMode.Live && !Paused && PlannedGcd(forGcd)) return false;

            return true;
        }
        bool ManualRoute()
        {
            // You clicked something on the bar: it goes in this slot if it fits, before any planning.
            if (Queued is { } q && PlayerFrameGate.Live(Mode == PilotMode.Live, Paused))
            {
                if (DateTime.UtcNow > queuedUntil) { Queued = null; }
                else if (q.IsGcd == forGcd)
                {
                    if (forGcd) ResetStallTimers(); // explicit user queue owns this slot
                    if (Press(q, g, queued: true)) { Plugin.Log.Debug($"[Pilot] queued {q.Name} pressed"); Log.Note($"you queued {q.Name}"); Queued = null; }
                    return true;
                }
            }

            return false;
        }
        bool RaiseRoute()
        {
            // Red Mage: a dead party member comes before damage and the opener.
            if (RaiseSlot(g, me, forGcd)) { if (forGcd) ResetStallTimers(); return true; }

            return false;
        }
        bool HealRoute()
        {
            // Healers: a heal the party needs takes the slot; what's left goes to damage (and the opener).
            if (HealSlot(g, forGcd)) return true;
            return false;
        }
        bool OpenerRoute()
        {
            kept = Mode == PilotMode.Live && !Paused ? Heal.Kept(Job!, g) : new HashSet<string>();

            // A brief target clear/friendly target is not a phase change: the current opener GCD/weave
            // index and its timeout are frozen during a bounded grace period. Long absence hands back.
            var targetGate = Opener.TargetAvailability(inCombat, g, DateTime.UtcNow);
            if (targetGate == OpenerTargetAction.Stop && !inCombat) { EndFight(); return true; }
            if (targetGate == OpenerTargetAction.Hold) return true;
            // Opener: its steps instead of the planner, until it's done or off script.
            if (Opener.Active)
            {
                var potionsOn = config.TogglesFor(Job!.Def.Job).Potions && Job!.ByName.ContainsKey(JobBinding.PotionName);
                if (Opener.Next(Job!, g, forGcd, potionsOn) is { } oa)
                {
                    if (!forGcd && (kept.Contains(oa.Name) || !TankMpAllows(oa, g))) { Opener.WeavePressed(); return true; } // healing or mitigation needs what it spends
                    if (g.UnsafeDash.Contains(oa.Id))
                    {
                        Log.Note($"opener: held {oa.Name} ({g.UnsafeWhy.GetValueOrDefault(oa.Id, "unsafe")})");
                        if (forGcd) Opener.SkipGcd(); else Opener.WeavePressed(); // skip it; the planner can use it later
                        return true;
                    }
                    if (Press(oa, g) && !forGcd) Opener.WeavePressed();
                    return true;
                }
                if (Opener.Active) return true;
                Log.Note($"opener {Opener.Status}");
            }

            return false;
        }
        void ScheduleDamage()
        {
            if (!forGcd && StarLive(g)) return;
            if (!forGcd && RaidwideShield(g)) return;
            if (!forGcd && DashBack(g)) return;
            RefreshPotion();
            var t = config.TogglesFor(Job!.Def.Job);
            var set = new PlannerSettings
            {
                HorizonGcds = Math.Clamp(Math.Max(config.HorizonGcds, Job!.Def.MinHorizonGcds), 2, 12),
                BeamWidth = Math.Clamp(config.BeamWidth, 8, 256),
                CritDhFactor = config.CritDhFromStats && StatsNow()?.CritDhFactor is { } f ? f : config.CritDhFactor,
                CritFactor = config.CritDhFromStats && StatsNow()?.CritFactor is { } cf ? cf : 1.35,
                ReservedWeaves = !forGcd && mit.PressDueIn() <= g.GcdRemaining + 0.3f ? 1 : 0,
                Held = t.HoldBurst || Pull.Gathering ? Job!.Def.Burst.ToHashSet() : new HashSet<string>(),
                Aoe = t.Aoe,
                CommittedFinisher = forGcd ? committedFinisher : null,
                ReserveAction = t.KeepTravel ? Job!.Def.Travel?.Action : null,
                ReserveKeep = Job!.Def.Travel?.Keep ?? 0,
                NoPull = config.NoPullWithAoe,
                WalkWithin = g.GcdLength,
                MpFloor = Math.Max(t.KeepRaiseMp && Job!.RaiseMpCost > 0 ? Job!.RaiseMpCost : 0, TankMpFloor()),
                NoPartner = Job!.Actions.Where(a => a.Def.AllyTarget && PartnerFor(a) == null).Select(a => a.Name).ToHashSet(),
                SpreadDots = t.SpreadDots,
            };
            set.Held.UnionWith(kept);
            // While the pack is gathered the potion waits too (the owner: no 2-minute burst or potions while walking).
            if (Pull.Gathering) { set.Held.Add(JobBinding.PotionName); pullNote = Pull.Why; } else pullNote = "";
            // Your own raid buffs wait where parties hold theirs (Arkveld, M10 savage, Enuo, Zelenia).
            var raid = Job!.Actions.Where(a => a.Def.Grants.Any(gr => gr.Status != null && PartyBuffTracker.ByName.ContainsKey(gr.Status))).ToList();
            set.RaidBuffs = raid.Select(a => a.Name).Concat(BurstHolds.Along).ToHashSet();
            set.PartyHold = Party.Hold(raid.SelectMany(a => a.Def.Grants).Select(gr => gr.Status).OfType<string>().Where(PartyBuffTracker.ByName.ContainsKey).ToHashSet(),
                raid.Any(a => g.Cooldowns.TryGetValue(a.CooldownGroup, out var cd) && cd.Charges > 0));
            // And they go out on time: a second late is damage the others lose.
            set.LateCosts = RaidBuffs.LateCosts(Job!, Party.OthersWeight);
            var job = Job!;
            LastState = g;
            var started = DateTime.UtcNow;
            var seen = Snapshot(g, job);
            planning = Task.Run(() =>
            {
                var dec = Planner.Decide(g, job, set, forGcd);
                dec.State = seen;
                dec.MadeAt = started;
                return (dec, forGcd, started);
            });

        }
    }

    private Task<(Decision, bool, DateTime)>? planning;

    /// <summary>Use a finished plan, if the moment it was made for hasn't passed.</summary>
    private void Act(Decision d, bool forGcd, DateTime plannedAt)
    {
        if (Job == null) return;
        if (forGcd) { LastGcd = d; pendingGcd = d; } else { LastWeave = d; pendingWeave = d; }

        var live = PlayerFrameGate.Live(Mode == PilotMode.Live, Paused);
        var g = GameState.Read(Job, Party, mit, danger, config.AutoMove);
        Status = (live ? (SafeMode ? "LIVE (safe mode)" : "LIVE") : Mode == PilotMode.Live ? "Paused" : "Listening") +
                 (g.HasTarget ? "" : $" - {g.TargetNote}") + (Opener.Active ? $" - {Opener.Status}" : "");
        if (!live) return;

        if (g.AnimationLock > 0.05) { if (g.GcdRemaining <= 0.05) ResetStallTimers(); return; }
        // Stale: the slot it was planned for is gone (a weave plan after the window closed, etc.).
        if ((DateTime.UtcNow - plannedAt).TotalMilliseconds > 400) { if (forGcd) CheckStall(g); return; }
        if (forGcd && g.GcdRemaining > config.QueueWindow) return;
        if (!forGcd && (g.GcdRemaining <= config.QueueWindow || g.GcdRemaining < Sim.OgcdLock + 0.05)) return;
        if (BoardHeal(g, forGcd)) return; // clicked while this was being planned
        if (PlannedGcd(forGcd)) return;
        if (Plugin.ObjectTable.LocalPlayer is { } self && RaiseSlot(g, self, forGcd)) { if (forGcd) ResetStallTimers(); return; } // died while this was planned

        Plugin.Log.Debug($"[Pilot] {(forGcd ? "GCD" : "weave")}: {d.Label}  plan {string.Join(" > ", d.Path.Take(6))}");
        if (d.Error != null)
        {
            Log.Note($"planner error: {d.Error}");
            Plugin.Log.Warning($"[Pilot] planner error: {d.Error}");
            if (forGcd && g.GcdRemaining <= 0.05) SafePress(g);
            return;
        }
        // Out of reach with the GCD ready: the dash home first, unless something good goes out from here.
        if (forGcd && ReturnDash.BeforeGcd(d.Action, g) && DashBack(g)) return;
        // A heal the damage plan spends (Afflatus Solace at 3 Lilies) goes on whoever is lowest, not always on you.
        if (d.Action != null && Job.Def.Heals != null && Heal.DumpTarget(d.Action) is > 0 and var lowest)
        {
            var accepted = Press(d.Action, g, onto: lowest);
            if (forGcd) { if (accepted) pressedGcd = d; CheckStall(g, accepted); }
            return;
        }
        if (d.Action != null)
        {
            // Log the decision that actually pressed the GCD, not a later re-plan of the same slot
            // (Death Blossom was pressed by one plan, then logged against the next one).
            var accepted = Press(d.Action, g, onto: d.Onto);
            if (accepted && forGcd)
            {
                pressedGcd = d;
                // Pick the positional finisher now, while the walk is free (a whole GCD to get there),
                // and keep it: switching at the last moment left no time to move (5 misses in 11 min).
                // Ninjutsu and other combo-keeping GCDs in between keep the choice.
                if (!d.Action.Def.KeepsCombo && d.Action.Def.Sequence == null)
                {
                    committedFinisher = null;
                    var next = d.Path.Skip(1).Select(n => Job.ByName.GetValueOrDefault(n))
                        .FirstOrDefault(x => x is { IsGcd: true } && !x.Def.KeepsCombo && x.Def.Sequence == null);
                    if (next?.Def.Positional != null && next.Def.Follows(d.Action.Name))
                        committedFinisher = next.Name;
                }
            }
            // Every attempted automatic damage GCD reaches the watchdog, including an early
            // resource/safety/target veto in Press. Don't double-press an accepted queued action.
            if (forGcd) CheckStall(g, accepted);
            return;
        }
        if (forGcd) CheckStall(g);
    }

    /// <summary>The Heal Board's waiting click (Cooldown Grid 0.12+): true when this slot is its.</summary>
    private bool BoardHeal(GameState g, bool forGcd)
    {
        if (Job?.Def.Heals == null) return false;
        ulong[] q;
        try { q = (boardIpc ??= Plugin.PluginInterface.GetIpcSubscriber<ulong[]>("CooldownGrid.HealBoardQueued")).InvokeFunc(); }
        catch (Exception) { return false; } // not loaded, or older
        if (q.Length < 3) { boardNoted = 0; return false; }
        Heal.Clicked((uint)q[0], q[1], g.GcdRemaining);
        if (boardNoted != q[0]) { boardNoted = q[0]; Log.Note($"Heal Board: waiting for a slot for #{q[0]}"); }
        if (q[2] == 1 != forGcd) return false;
        planning = null;
        ResetStallTimers();
        Status = "LIVE - your Heal Board click goes next";
        return true;
    }

    /// <summary>Mit Planner's healer plan is pressing a GCD shield or heal: true when this slot is its.</summary>
    private bool PlannedGcd(bool forGcd)
    {
        if(!Healing.HealArbiter.PlanClaimsGcd(forGcd,Job?.Def.Heals!=null,mit.GcdClaimed))return false;
        planning = null;
        ResetStallTimers();
        Status = "LIVE - Mit Planner's planned GCD goes next";
        return true;
    }

    private Dalamud.Plugin.Ipc.ICallGateSubscriber<ulong[]>? boardIpc;
    private ulong boardNoted;

    /// <summary>
    /// Live healer: the heal planner's call for this slot, before damage. True: the slot is taken (pressed, or held
    /// for a hit about to land).
    /// </summary>
    private bool HealSlot(GameState g, bool forGcd)
    {
        if (Job == null || !PlayerFrameGate.Heal(Job.Def.Heals != null, Mode == PilotMode.Live, Paused)) return false;
        LastState = g;
        // A cast heal (1.5-2 s) breaks when you're walking or have to leave an AoE before it ends.
        var cantCast = g.PlayerMoving || Mover.Moving || Planner.CastRoom(g) is < 1.5;
        var weaves = Planner.WeavesBetween(0, g.GcdRemaining) - (mit.PressDueIn() <= g.GcdRemaining + 0.3f ? 1 : 0);
        if (Heal.Choose(Job, g, mit, g.InCombat, forGcd, weaves, cantCast, out var hold) is not { } d)
        { if (forGcd && hold) ResetStallTimers(); return hold; }
        if (d.Gcd) Mover.PauseForAction(d.Action);
        if (!Heal.Press(Job, g, d, out var name, out var id)) { if (forGcd && Heal.TooEarly) ResetStallTimers(); return Heal.TooEarly; }
        if (d.Gcd) lastGcdPress = (name, id, DateTime.UtcNow);
        ResetStallTimers();
        Status = $"LIVE - {Heal.Status}";
        Plugin.Log.Debug($"[Pilot] heal {name} (#{id}): {d.Reason}");
        return true;
    }

    /// <summary>Between pulls in a duty: Kardia on the tank, Sage's barrier for the next pull (the kit's upkeep).</summary>
    private bool HealBetweenPulls(Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter me)
    {
        if (Job?.Def.Heals == null || me.IsCasting || me.IsDead || DateTime.UtcNow < nextBetween) return false;
        nextBetween = DateTime.UtcNow.AddMilliseconds(200);
        if (!Plugin.Condition[ConditionFlag.BoundByDuty] && !Plugin.Condition[ConditionFlag.BoundByDuty56]) return false;
        foreach (var f in new[] { ConditionFlag.Mounted, ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.OccupiedInCutSceneEvent,
                     ConditionFlag.WatchingCutscene, ConditionFlag.Occupied, ConditionFlag.OccupiedInEvent, ConditionFlag.Jumping })
            if (Plugin.Condition[f]) return false;
        var g = GameState.Read(Job);
        if (g.AnimationLock > 0.05) return false;
        var forGcd = g.GcdRemaining <= config.QueueWindow;
        return (forGcd || g.GcdRemaining >= Sim.OgcdLock + 0.05) && (BoardHeal(g, forGcd) || HealSlot(g, forGcd));
    }
    private DateTime nextBetween = DateTime.MinValue;

    /// <summary>Out of combat: may it start the fight on your target? Sets Status when not.</summary>
    private DateTime lastPetPress = DateTime.MinValue;

    /// <summary>
    /// Summon Carbuncle when no pet of yours is out. Out of combat: as soon as you're free (not mounted,
    /// moving, in a cutscene or between areas). In combat: only between GCDs, standing still, and not
    /// while a demi is out (it replaces Carbuncle). [Assumption] primal summons need Carbuncle out.
    /// </summary>
    private bool PetUpkeep(Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter me, bool inCombat)
    {
        // Summoner's Carbuncle, Scholar's Eos (Dissipation needs her out), Beastmaster's first familiar (out
        // of combat only: in combat the planner summons, since Parting Blow sends the familiar off on purpose).
        if (Job == null || !(Job.ByName.TryGetValue("Summon Carbuncle", out var sc) || Job.ByName.TryGetValue("Summon Eos", out sc) ||
                             Job.ByName.TryGetValue("First Battlehorn", out sc))) return false;
        if (sc.Name == "First Battlehorn" && inCombat) return false;
        if ((DateTime.UtcNow - lastPetPress).TotalSeconds < 4 || me.IsCasting || me.IsDead) return false;
        foreach (var f in new[] { ConditionFlag.Mounted, ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.OccupiedInCutSceneEvent,
                     ConditionFlag.WatchingCutscene, ConditionFlag.Occupied, ConditionFlag.OccupiedInEvent, ConditionFlag.Crafting, ConditionFlag.Gathering, ConditionFlag.Jumping })
            if (Plugin.Condition[f]) return false;
        if (HasPet(me)) return false;
        var g = GameState.Read(Job);
        // Beastmaster: the gauge's active Battlehorn also counts ([Assumption] a familiar may not show as a pet).
        if (g.Statuses.ContainsKey("Familiar Out")) return false;
        // The Crucible: Beastmaster Helper picks the familiar (the one whose kinship the fight wants). 2026-12-17
        // this First Battlehorn put Coblyn out before the Gargoyle, and the helper spent 18 s and two swaps
        // getting Diremite out for Vile Kinship.
        if (sc.Name == "First Battlehorn" && g.Statuses.ContainsKey("In Crucible")) return false;
        if (g.PlayerMoving || g.AnimationLock > 0.05) return false;
        // Away on purpose: Scholar's Dissipation sends Eos off for 30 s and she comes back by herself (seen
        // live: Summon Eos at every Dissipation, a GCD lost each time).
        if (g.Statuses.ContainsKey("Dissipation")) return false;
        if (inCombat && (g.Statuses.ContainsKey("Demi Summoned") || g.GcdRemaining > config.QueueWindow)) return false;
        lastPetPress = DateTime.UtcNow;
        if (!Press(sc, g)) return false;
        var pet = sc.Name == "First Battlehorn" ? "familiar (First Battlehorn)" : sc.Name.Replace("Summon ", "");
        Log.Note(inCombat ? $"pet missing in combat: resummoned {pet}" : $"pet: summoned {pet}");
        Plugin.Log.Debug($"[Pilot] {sc.Name}");
        return true;
    }

    private DateTime lastDowntimePress = DateTime.MinValue;

    /// <summary>
    /// With no enemy to hit (no live hostile target, in or out of combat), use the job file's downtime
    /// actions: Monk builds chakra to 5, Pictomancer paints its motifs. Standing still, GCD ready.
    /// </summary>
    private bool DowntimeUpkeep(Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter me)
    {
        if (Job == null || Job.Def.Downtime.Count == 0) return false;
        if ((DateTime.UtcNow - lastDowntimePress).TotalSeconds < 0.8 || me.IsCasting || me.IsDead) return false;
        if (Plugin.TargetManager.Target is Dalamud.Game.ClientState.Objects.Types.IBattleNpc t && GameState.IsDamageable(t) &&
            (t.StatusFlags & Dalamud.Game.ClientState.Objects.Enums.StatusFlags.Hostile) != 0) return false;
        foreach (var f in new[] { ConditionFlag.Mounted, ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51, ConditionFlag.OccupiedInCutSceneEvent,
                     ConditionFlag.WatchingCutscene, ConditionFlag.Occupied, ConditionFlag.OccupiedInEvent, ConditionFlag.Crafting, ConditionFlag.Gathering,
                     ConditionFlag.Jumping })
            if (Plugin.Condition[f]) return false;
        var g = GameState.Read(Job);
        if (g.HasTarget || g.AnimationLock > 0.05 || g.GcdRemaining > 0.05) return false;
        var sim = Sim.From(g);
        var inCombat = Plugin.Condition[ConditionFlag.InCombat];
        foreach (var d in Job.Def.Downtime)
        {
            if (!Job.ByName.TryGetValue(d.Action, out var a)) continue;
            if (d.Requires.Any(c => !sim.Meets(c, Job)) || !sim.Allowed(a, Job)) continue;
            // Out of combat Pictomancer's motifs are instant, so moving is fine; in combat they're casts.
            if (g.PlayerMoving && inCombat && sim.CastFor(a) > 0) continue;
            lastDowntimePress = DateTime.UtcNow;
            if (!Press(a, g)) return false;
            Log.Note($"downtime: {d.Action}");
            return true;
        }
        return false;
    }

    // ================================================================ Limit Break

    /// <summary>The Limit Break button (GeneralAction 3), as Cooldown Grid sends it.</summary>
    public const uint LimitBreakId = 0x8000_0000 | 3;
    private DateTime lbUntil = DateTime.MinValue, lbLastTry = DateTime.MinValue;
    public bool LimitBreakQueued => DateTime.UtcNow < lbUntil;

    /// <summary>
    /// Clicked in Cooldown Grid. While Live the Pilot keeps the game's action queue busy, so a direct press
    /// was refused every time (the owner, Alexandria: clicked several times, never went out). It now holds its
    /// own presses until the Limit Break goes out, or the queue time runs out.
    /// </summary>
    public void QueueLimitBreak()
    {
        lbUntil = DateTime.UtcNow.AddSeconds(Math.Clamp(config.QueueSeconds, 1, 30));
        Log.Note("you queued Limit Break");
    }

    private bool LimitBreakPending(GameState g)
    {
        if (!LimitBreakQueued) return false;
        var am = ActionManager.Instance();
        var me = Plugin.ObjectTable.LocalPlayer;
        if (am == null || me == null) return false;
        if (me.IsCasting) { lbUntil = DateTime.MinValue; return false; } // it's going out (or something else is)
        // Melee and ranged Limit Breaks go at your target; the game resolves the rest.
        var target = g.HasTarget ? g.TargetId : 0xE000_0000UL;
        var status = am->GetActionStatus(ActionType.GeneralAction, 3, target);
        // No bars, or not allowed here: give up quietly rather than freeze the rotation.
        if (status != 0 && status != 582) { Log.Note($"Limit Break refused (code {status})"); lbUntil = DateTime.MinValue; return false; }
        if ((DateTime.UtcNow - lbLastTry).TotalSeconds < 0.2) return true;
        lbLastTry = DateTime.UtcNow;
        if (am->UseAction(ActionType.GeneralAction, 3, target)) { Log.Note("Limit Break pressed"); lbUntil = DateTime.MinValue; }
        return true;
    }

    /// <summary>Live: Earthly Star in a weave slot that doesn't clip the GCD.</summary>
    private bool StarLive(GameState g)
    {
        if (Job?.Def.Job != "AST" || DateTime.UtcNow < starNext) return false;
        if (g.GcdRemaining < 0.7 || g.AnimationLock > 0.05) return false;
        var p = Star.Decide(Job, Pull, mit, g.InCombat);
        if (p.What == Healing.EarthlyStar.Kind.None) return false;
        starNext = DateTime.UtcNow.AddSeconds(1);
        if (!Star.Press(Job, p)) return false;
        Log.Note($"{(p.What == Healing.EarthlyStar.Kind.Place ? "Earthly Star placed" : "Stellar Detonation")}: {p.Why}");
        return true;
    }

    /// <summary>Not Live (healers in a party): what it would do, in the healing shadow log.</summary>
    private void StarShadow(bool inCombat)
    {
        if (!config.HealShadow || DateTime.UtcNow < starNext || Job == null) return;
        starNext = DateTime.UtcNow.AddSeconds(0.5);
        var p = Star.Decide(Job, Pull, mit, inCombat);
        if (p.What == Healing.EarthlyStar.Kind.None) return;
        // One line per kind of call (the reason carries a countdown), again after 15 s if still wanted.
        var key = $"{p.What}|{p.Why.Split(':')[0]}";
        if (key == starLastLogged && (DateTime.UtcNow - starLoggedAt).TotalSeconds < 15) return;
        starLastLogged = key;
        starLoggedAt = DateTime.UtcNow;
        Star.Pretend(p);
        Heal.Note(p.What == Healing.EarthlyStar.Kind.Place ? "Earthly Star" : "Stellar Detonation",
                  p.What == Healing.EarthlyStar.Kind.Place ? $"at {p.Where.X:0.0},{p.Where.Z:0.0}" : "", p.Why);
    }

    private readonly KnockGuard knock = new();
    private readonly KnockWatch knockWatch = new();
    private DateTime knockPressed = DateTime.MinValue;
    private string knockNoted = "";

    /// <summary>
    /// Surecast or Arm's Length for a knockback on its way (<see cref="KnockGuard"/>): in a weave slot ahead of heals and
    /// damage, or at once when it lands before the next one.
    /// </summary>
    private bool KnockbackGuard(GameState g, Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter me)
    {
        if (Mode != PilotMode.Live || Paused || !g.InCombat || Job == null) { knock.Clear(); return false; }
        if (!Job.ByName.TryGetValue("Surecast", out var a) && !Job.ByName.TryGetValue("Arm's Length", out a)) return false;
        var am = ActionManager.Instance();
        if (am == null) return false;
        var (coming, names) = knockWatch.Coming(me);
        var now = Environment.TickCount64 / 1000.0;
        var ready = am->GetActionStatus(ActionType.Action, am->GetAdjustedActionId(a.Id), me.GameObjectId) == 0;
        var press = knock.Press(coming.Select(c => now + c), now, ready);
        if (coming.Count == 0) { knockNoted = ""; return false; }
        if (!press)
        {
            // Why it isn't pressed, once per cast ("knockback in x s" is only waiting).
            if (knock.Why.Length > 0 && !knock.Why.StartsWith("knockback in") && knockNoted != knock.Why && KnockWatch.ImmuneFor(me) <= 0)
            {
                knockNoted = knock.Why;
                Log.Note($"{a.Name} not pressed: {knock.Why} ({names})");
            }
            return false;
        }
        if ((DateTime.UtcNow - knockPressed).TotalSeconds < 3 || KnockWatch.ImmuneFor(me) > coming.Max()) return false;
        // The next weave slot is in time, unless the next GCD may be a cast: it could run until after the push.
        if (a.Name != "Surecast" && g.GcdRemaining < Sim.OgcdLock + 0.05 && coming.Min() > 1.6) return false;
        if (!Press(a, g)) return false;
        knockPressed = DateTime.UtcNow;
        planning = null;
        Log.Note($"{a.Name}: {knock.Why} ({names})");
        Status = $"LIVE - {a.Name}: {knock.Why}";
        return true;
    }

    private DateTime sprintThink = DateTime.MinValue;
    private Vector3 sprintPos;
    private string sprintNoted = "";
    /// <summary>What Sprint out of AoEs last worked out (the bar's tooltip).</summary>
    public string SprintWhy { get; private set; } = "";

    /// <summary>
    /// Sprint out (bar toggle): standing in an AoE, from the moment BossMod shows it, work out whether walking
    /// gets you out and press Sprint when only Sprint does (<see cref="SprintEscape"/>). Whoever is moving you.
    /// </summary>
    private void SprintOut(Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter me, bool inCombat)
    {
        var now = DateTime.UtcNow;
        if (now < sprintThink) return;
        sprintThink = now.AddMilliseconds(100);
        var moving = Vector3.Distance(me.Position, sprintPos) > 0.2f;
        sprintPos = me.Position;
        var am = ActionManager.Instance();
        // Pyretic and the like: any action or step may be what kills.
        if (!config.SprintOut || Mode != PilotMode.Live || Paused || !inCombat || am == null || me.CurrentHp == 0 ||
            Mover.Bmr.Safe(me.Position) || Mover.Bmr.SpecialIn() < 3) { sprintNoted = ""; return; }
        if (WayOut(me.Position) is not { } distance) return;
        var (verdict, math) = SprintEscape.Decide(distance, danger.RunSpeed(), danger.HitIn(me.Position), moving,
            am->GetActionStatus(ActionType.Action, SprintEscape.ActionId, me.GameObjectId) == 0, mit.PlannedIn(SprintEscape.ActionId));
        if (verdict is SprintEscape.Verdict.Walk or SprintEscape.Verdict.Unknown) return;
        var why = verdict switch
        {
            SprintEscape.Verdict.Sprint => "Sprint",
            SprintEscape.Verdict.TooLate => "no Sprint, too late even with it",
            SprintEscape.Verdict.Held => "Sprint held for the plan",
            _ => "Sprint on cooldown",
        };
        SprintWhy = $"{why}: {math}";
        if (verdict == SprintEscape.Verdict.Sprint && !am->UseAction(ActionType.Action, SprintEscape.ActionId, me.GameObjectId)) return;
        if (sprintNoted == why) return;
        sprintNoted = why;
        Log.Note(SprintWhy);
    }

    /// <summary>Yalms to the nearest spot with floor that's out of the AoEs, half a yalm past the edge (null: none within 25 y).</summary>
    private double? WayOut(Vector3 from)
    {
        for (var r = 1; r <= 25; r++)
            for (var i = 0; i < 16; i++)
            {
                var a = i * Math.PI / 8;
                var p = new Vector3(from.X + (float)(r * Math.Sin(a)), from.Y, from.Z + (float)(r * Math.Cos(a)));
                if (Mover.Bmr.Safe(p) && GameState.FloorAt(p, from.Y)) return r + 0.5;
            }
        return null;
    }

    private readonly ReturnDash dashBack = new();
    private bool followed;
    private DateTime dashTried = DateTime.MinValue, dashPressed = DateTime.MinValue;
    private string dashNoted = "";
    /// <summary>What dash back last did, or why it's waiting (the bar's tooltip).</summary>
    public string DashBackWhy { get; private set; } = "";

    /// <summary>
    /// Dash back (bar toggle): the job's dash to get back to the target after a mechanic, kept charge included.
    /// The rules are <see cref="ReturnDash"/>'s; danger zones that can't be read count as danger here.
    /// </summary>
    private bool DashBack(GameState g)
    {
        if (!config.DashBack || Mode != PilotMode.Live || Paused || Job == null || followed || Pull.Gathering) return false;
        if (g.TargetRing < ReturnDash.MinRing) { DashBackWhy = dashNoted = ""; return false; }
        if (ReturnDash.Ready(Job, g) is not { } a) return false;
        var now = DateTime.UtcNow;
        if ((now - dashTried).TotalSeconds < 0.5 || (now - dashPressed).TotalSeconds < 3) return false;
        var me = Plugin.ObjectTable.LocalPlayer;
        var target = Plugin.TargetManager.Target;
        var am = ActionManager.Instance();
        if (me == null || am == null || target == null || target.GameObjectId != g.TargetId) return false;
        // Bound, or anything else the game won't allow it for.
        if (am->GetActionStatus(ActionType.Action, am->GetAdjustedActionId(a.Id), target.GameObjectId) != 0) return false;

        var land = GameState.DashLanding(me, target);
        var path = danger.DashSafe(me.Position, land, out var answered);
        var known = answered && danger.Zones() >= 0;
        var spot = Mover.Bmr.MechanicSpot();
        var away = Mover.Bmr.SpecialIn() < 3 ||
                   (spot is { } m && Vector2.Distance(new(m.X, m.Z), new(target.Position.X, target.Position.Z)) - target.HitboxRadius > 4);
        var (coming, _) = knockWatch.Coming(me);
        var why = ReturnDash.Hold(Job, g, new ReturnCheck(
            Melee: me.ClassJob.ValueNullable?.Role is 1 or 2,
            Toward: dashBack.Toward(target.Position),
            DangerKnown: known,
            PathSafe: path && GameState.FloorAt(land, me.Position.Y) && Mover.SafeWithMargin(land, 1),
            MechanicAway: away,
            KnockIn: coming.Count > 0 && KnockWatch.ImmuneFor(me) <= coming.Min() ? coming.Min() : null));
        if (why != null)
        {
            DashBackWhy = $"waiting: {why}";
            if (dashNoted != why) { dashNoted = why; Log.Note($"dash back: {a.Name} held, {why} ({g.TargetRing:0.0} y out)"); }
            return false;
        }
        dashTried = now;
        if (!Press(a, g)) return false;
        dashPressed = now;
        planning = null;
        DashBackWhy = $"{a.Name} from {g.TargetRing:0.0} y out";
        Log.Note($"dash back: {DashBackWhy}");
        Status = $"LIVE - dash back: {a.Name}";
        return true;
    }

    private DateTime lastShieldTry = DateTime.MinValue;
    public string RaidwideWhy { get; private set; } = "";

    /// <summary>
    /// The job's raidwide shield (Reaper's Arcane Crest: 10% max HP for 5 s, a party regen if it's used
    /// up) pressed in the weave slot just before a raidwide lands. The owner asked for it after a Reaper
    /// dungeon: it was never used. No damage either way, so the planner never weighs it.
    /// </summary>
    private bool RaidwideShield(GameState g)
    {
        if (!config.RaidwideShields || Job?.Def.RaidwideShield is not { } rs || !g.InCombat) return false;
        if (!Job.ByName.TryGetValue(rs.Action, out var a)) return false;
        if ((DateTime.UtcNow - lastShieldTry).TotalSeconds < 1) return false;
        if (g.GcdRemaining < 0.7 || g.AnimationLock > 0.05) return false; // a weave that clips the GCD isn't worth it
        if (RaidwideDueIn() is not { } due || due > rs.Before || due < rs.After) return false;
        var am = ActionManager.Instance();
        var me = Plugin.ObjectTable.LocalPlayer;
        if (am == null || me == null) return false;
        if (am->GetActionStatus(ActionType.Action, am->GetAdjustedActionId(a.Id), me.GameObjectId) != 0) return false;
        lastShieldTry = DateTime.UtcNow;
        if (!Press(a, g)) return false;
        Log.Note($"{a.Name}: raidwide in {due:0.0}s ({RaidwideWhy})");
        return true;
    }

    /// <summary>
    /// Seconds until the next raidwide: Mit Planner's running timeline first, else an enemy casting a
    /// circle centred on itself that covers the room. [Assumption] cast type 2 (circle), range 0
    /// (around the caster) and a radius of 30 y or more is a raidwide; most are 40-100 y.
    /// </summary>
    private double? RaidwideDueIn()
    {
        if (mit.NextRaidwideIn() is { } t) { RaidwideWhy = "Mit Planner timeline"; return t; }
        var sheet = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        double? best = null;
        foreach (var o in Plugin.ObjectTable)
        {
            if (o is not Dalamud.Game.ClientState.Objects.Types.IBattleNpc n || n.IsDead || !Shared.CastBar.IsCastingSafe(n)) continue;
            // Hidden casters (sub-kind 11: invisible copies of the boss that cast most area attacks) count too.
            if ((n.StatusFlags & Dalamud.Game.ClientState.Objects.Enums.StatusFlags.Hostile) == 0 && (byte)n.BattleNpcKind != 11) continue;
            if (sheet.GetRowOrDefault(n.CastActionId) is not { } row) continue;
            if (row.CastType != 2 || row.Range != 0 || row.EffectRange < 30) continue;
            var left = Math.Max(0, n.TotalCastTime - n.CurrentCastTime);
            if (best == null || left < best) { best = left; RaidwideWhy = $"{n.Name} casting {row.Name.ExtractText()}"; }
        }
        return best;
    }

    private DateTime lastFightBack = DateTime.MinValue;

    /// <summary>The enemy Combat Pilot targeted last: any other target is your own pick and stays until it's gone.</summary>
    private ulong pickedTarget;
    private DateTime pickedAt = DateTime.MinValue;

    /// <summary>
    /// Once a pull has started, keep an enemy targeted: the one your next GCDs do the most damage from (TargetPick). Only
    /// enemies already fighting: in a duty any of them (an alliance raid's boss is often on another party's tank), elsewhere
    /// only those on you, your pet or your party. Never starts a fight.
    /// </summary>
    private unsafe void FightBack(Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter me)
    {
        if ((DateTime.UtcNow - lastFightBack).TotalSeconds < 0.3) return;
        lastFightBack = DateTime.UtcNow;
        if (me.IsDead || me.IsCasting || Sequence.Running) return;
        foreach (var f in new[] { ConditionFlag.Mounted, ConditionFlag.BetweenAreas, ConditionFlag.OccupiedInCutSceneEvent, ConditionFlag.WatchingCutscene, ConditionFlag.OccupiedInEvent })
            if (Plugin.Condition[f]) return;
        var g = GameState.Read(Job!);
        var inDuty = Plugin.Condition[ConditionFlag.BoundByDuty] || Plugin.Condition[ConditionFlag.BoundByDuty56];
        var enemies = g.Enemies.Where(e => e.InCombat && (e.OnUs || (inDuty && g.InCombat))).ToList();
        if (enemies.Count == 0) return;
        // Your target counts while it can be hurt: dead, untargetable or invulnerable, the next one is picked.
        var current = g.HasTarget ? g.TargetId : 0;
        if (current != 0 && (current != pickedTarget || (DateTime.UtcNow - pickedAt).TotalSeconds < 3)) return;

        var tank = Plugin.PartyList.Select(m => m.GameObject).OfType<Dalamud.Game.ClientState.Objects.Types.IBattleChara>()
            .Where(c => c.CurrentHp > 0 && c.ClassJob.ValueNullable?.Role == 1).Select(c => c.TargetObjectId).Where(id => id != 0).ToHashSet();
        // Plain GCDs only: what each target is worth against the others, not the exact rotation.
        var plain = Job!.Actions.Where(a => a.IsGcd && a.Potency > 0 && a.Level <= me.Level && a.Def.Requires.Count == 0 && a.Def.GaugeCost == 0 && a.Def.Sequence == null &&
            a.CooldownGroup < 0).ToList();
        double Worth(BoundAction a) => Math.Max(a.Potency, a.ComboPotency);
        var single = plain.Where(a => !a.IsAoe).Select(Worth).DefaultIfEmpty(100).Max();
        var aoes = config.TogglesFor(Job.Def.Job).Aoe == AoeMode.SingleTarget ? new() : plain.Where(a => a.IsAoe && a.Shape != Shape.CircleSelf).ToList();
        var starter = plain.FirstOrDefault(a => !a.IsAoe) ?? Job.Actions.FirstOrDefault(a => a.IsGcd);
        var ranged = me.ClassJob.ValueNullable?.Role is 3 or 4;
        var list = enemies.Select(e =>
        {
            var ring = System.Numerics.Vector2.Distance(new(me.Position.X, me.Position.Z), new(e.Position.X, e.Position.Z)) - e.Hitbox - me.HitboxRadius;
            var hidden = starter != null && Plugin.ObjectTable.SearchById(e.Id) is { } o &&
                ActionManager.GetActionInRangeOrLoS(starter.Id, (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)me.Address, (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)o.Address) == 562;
            return new TargetCandidate(e.Id, ring, e.Ttk, tank.Contains(e.Id), hidden,
                aoes.Select(a => new TargetAoe(Worth(a), a.Falloff, GameState.HitFrom(a, me.Position, e, enemies))).ToList());
        }).ToList();
        if (TargetPick.Choose(list, current, false, single, ranged ? 25 : 3, g.GcdLength) is not { } pick ||
            Plugin.ObjectTable.SearchById(pick.Id) is not { } next) return;
        Plugin.TargetManager.Target = next;
        pickedTarget = pick.Id;
        pickedAt = DateTime.UtcNow;
        planning = null; // it was for the old target
        var why = $"{(current == 0 ? "no target" : "worth more than the last one")}, {enemies.Count} fighting{(pick.OnTank ? ", on the tank" : "")}";
        Plugin.Log.Info($"[Pilot] target: {next.Name} ({pick.Ring:0.0} y): {why}");
        Log.Note($"{Log.FightTime:0.0}s target: {next.Name} ({pick.Ring:0.0} y): {why}");
    }

    private static bool HasPet(Dalamud.Game.ClientState.Objects.Types.IGameObject me)
    {
        foreach (var o in Plugin.ObjectTable)
            if (o is Dalamud.Game.ClientState.Objects.Types.IBattleNpc n && n.OwnerId == me.EntityId &&
                n.BattleNpcKind == Dalamud.Game.ClientState.Objects.Enums.BattleNpcSubKind.Pet) return true;
        return false;
    }

    private bool MayEngage()
    {
        if (config.Engage == EngageMode.WaitForCombat) { Status = "Waiting for combat (engage: wait)"; return false; }
        if (Opener.CancelHold) { Status = "Countdown cancelled: waiting (combat or a new countdown)"; return false; }
        var g = GameState.Read(Job!);
        if (!g.HasTarget) { Status = $"Out of combat: {g.TargetNote}"; return false; }
        if (config.Engage == EngageMode.EngagedOnly && !g.TargetEngaged)
        { Status = "Target isn't fighting yet (engage: engaged only)"; return false; }
        return true;
    }

    // ================================================================ pressing

    private int TankMpFloor() => Job is { Def.Job: "DRK", Level: >= 70 } job
        ? TankResourceReserve.MpFloor(job.Def.Job, job.Level, mit.PlannedIn(TankResourceReserve.Tbn)) : 0;

    private bool TankMpAllows(BoundAction a, GameState g)
    {
        var floor = TankMpFloor();
        return floor == 0 || TankResourceReserve.CanSpend(g.Mp, Sim.From(g).MpCostOf(a), floor);
    }

    private bool Press(BoundAction a, GameState g, bool queued = false, ulong onto = 0)
    {
        // The plan may have changed while the background beam was computing. Explicit manual queues
        // remain the user's choice, but automated presses (including opener/safe mode) keep TBN MP.
        if (!PlayerFrameGate.Press(g.PlayerCanAct, GameState.PlayerAvailable)) return false;
        if (!queued && (!TankMpAllows(a, g) || g.UnsafeDash.Contains(a.Id) ||
            (config.NoPullWithAoe && a.IsAoe && g.WouldPull.Contains(a.Id)) ||
            (onto == 0 && (a.Potency > 0 || a.TargetsEnemy) && !g.HasTarget))) return false;
        var am = ActionManager.Instance();
        var now = DateTime.UtcNow;
        bool ok;
        if (a.IsItem)
        {
            if (a.Id == lastPressId && (now - lastPress).TotalSeconds < 0.5) return false;
            lastPressId = a.Id;
            lastPress = now;
            ok = am->UseAction(ActionType.Item, a.Id, 0xE000_0000, 65535);
            Plugin.Log.Debug($"[Pilot] potion #{a.Id} -> {(ok ? "ok" : "refused")}");
            if (ok) nextPotionCheck = DateTime.MinValue;
            return ok;
        }
        if (a.Def.Sequence != null)
        {
            if (Sequence.Running) return false;
            Sequence.Start(a);
            Sequence.Tick(Job!, g);
            return true;
        }
        var id = am->GetAdjustedActionId(a.PressId);
        // The action may be showing on another button right now (Drakesbane after Fang and Claw is on
        // Wheeling Thrust's): use whichever button shows it (seen live: Fang and Claw went out twice).
        if (id != a.Id)
            foreach (var alt in a.PressAlsoIds)
                if (am->GetAdjustedActionId(alt) == a.Id) { id = a.Id; break; }
        if (id == lastPressId && (now - lastPress).TotalSeconds < 0.25) return false;
        lastPressId = id;
        lastPress = now;
        // At the enemy when it deals damage or the game aims it at one: 0.17.0-0.17.1 sent Summon Solar
        // Bahamut (no potency of its own) at yourself and the game refused it every time.
        var target = (a.Def.Potency > 0 || a.TargetsEnemy) && g.HasTarget ? g.TargetId : 0xE000_0000UL;
        // A DoT spread: on that enemy, your own target stays as it is. Gone or dead since the plan: skip.
        if (onto != 0)
        {
            if (Plugin.ObjectTable.SearchById(onto) is not Dalamud.Game.ClientState.Objects.Types.IBattleChara other || other.CurrentHp == 0 || !other.IsTargetable ||
                ((a.Potency > 0 || a.TargetsEnemy) && !GameState.IsDamageable(other)))
                return false;
            target = onto;
            Plugin.Log.Debug($"[Pilot] {a.Name} spread onto {other.Name} (target unchanged)");
        }
        if (a.Def.AllyTarget)
        {
            if (PartnerFor(a) is not { } partner) return false;
            target = partner.GameObjectId;
        }
        // A dash you queued that can go to a party member: to the nearest safe non-tank ally.
        var allyDash = queued && a.Def.MovesToTarget && a.CanTargetParty && !a.Def.AllyTarget;
        if (allyDash)
        {
            if (AllyDash.Pick(a, Mover.Bmr, danger, config.AllyDashTankFallback, out var why) is not { } ally)
            {
                Log.Note($"{a.Name}: held ({why})");
                return false;
            }
            target = ally.GameObjectId;
            AllyDashWhy = why;
        }
        // Auto-move walks facing the way it goes, and vnavmesh keeps turning you that way while it
        // walks: stop it, then turn to the target, then press (it picks the walk up again next think).
        if (target != 0xE000_0000UL && Plugin.ObjectTable.SearchById(target) is { } tgo && !a.Def.AllyTarget && !allyDash)
        {
            if (Facing.Held) { lastPressId = 0; return false; } // an attack would turn you back into a gaze
            Mover.PauseForAction(a.Name);
            lastOffBy = Facing.Face(tgo);
        }
        ok = am->UseAction(ActionType.Action, id, target);
        if (ok && a.Def.AllyTarget) Log.Note($"{a.Name} on {PartnerWhy.GetValueOrDefault(a.Name, "?")}");
        if (!ok) NoteRefusal(a, id, target);
        else if (a.IsGcd) lastGcdPress = (a.Name, id, now);
        Plugin.Log.Debug($"[Pilot] press {a.Name} (#{id}) -> {(ok ? "ok" : "refused")}; gcd {g.GcdRemaining:0.00}s");
        // Act owns the watchdog for automatic damage GCDs, including every early refusal above.
        // Safe-mode and manual/utility callers must not recursively start another fallback press.
        return ok;
    }

    /// <summary>Multi-button actions (ninjutsu) in progress.</summary>
    public SequenceRunner Sequence { get; } = new();
    private void StopWalking() => Mover.PauseForAction("a ninjutsu");

    private DateTime nextFeed = DateTime.MinValue;

    /// <summary>
    /// BossMod's AI (AutoDuty's movement) gets the positional of the next positional GCD within two
    /// GCDs ("Any" otherwise, and on packs: the pack's centre matters, not a side), and a 0.5 y margin
    /// from danger zones (the owner). Only while Live; your own BossMod settings come back otherwise.
    /// </summary>
    private void FeedBossMod(Decision? plan)
    {
        if (Job == null || Mode != PilotMode.Live || Paused) { Mover.Bmr.Restore(); return; }
        var now = DateTime.UtcNow;
        if (now < nextFeed) return;
        nextFeed = now.AddSeconds(0.2);
        Mover.Bmr.FeedMargin(0.5f);
        var want = "Any";
        if (plan != null && LastState is { } g && g.Position is { Omni: false } && g.Enemies.Count < 2)
        {
            var gcds = 0;
            foreach (var name in plan.Path)
            {
                if (!Job.ByName.TryGetValue(name, out var a) || !a.IsGcd) continue;
                if (a.Def.Positional is { } p) { want = p == "rear" ? "Rear" : "Flank"; break; }
                if (++gcds >= 2) break;
            }
        }
        // Beastmaster in the Crucible: the familiar tanks (no Parting Blow there), so stand at the rear: out of
        // frontal cleaves and parries (the owner, 2026-12-10: the First Board's boss parries hits from the front).
        if (Job.Def.Job == "BST" && LastState is { } bs && bs.Statuses.ContainsKey("In Crucible") && bs.Statuses.ContainsKey("Familiar Out"))
            want = "Rear";
        Mover.Bmr.FeedPositional(want);
    }

    /// <summary>Last partner pick per action, for the bar tooltip and Pilot tab.</summary>
    public Dictionary<string, string> PartnerWhy { get; } = new();

    private Dalamud.Game.ClientState.Objects.Types.IBattleChara? PartnerFor(BoundAction a)
    {
        var who = Partners.Pick(a, config.PartnerFor(a.Name), out var why);
        PartnerWhy[a.Name] = why;
        return who;
    }

    private float lastOffBy;
    private DateTime openerStateAt = DateTime.MinValue;
    private readonly Dictionary<string, DateTime> refusedNoted = new();

    /// <summary>The game said no: log its own reason (LogMessage text) and how far off-facing you were.</summary>
    private void NoteRefusal(BoundAction a, uint id, ulong target)
    {
        if (refusedNoted.TryGetValue(a.Name, out var t) && (DateTime.UtcNow - t).TotalSeconds < 2) return;
        refusedNoted[a.Name] = DateTime.UtcNow;
        var am = ActionManager.Instance();
        var code = am != null ? am->GetActionStatus(ActionType.Action, id, target) : 0;
        var why = code == 0 ? "no reason given (queued or locked)"
            : Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.LogMessage>().GetRowOrDefault(code)?.Text.ExtractText() ?? $"code {code}";
        var me = Plugin.ObjectTable.LocalPlayer;
        var pet = me != null && Job?.ByName.ContainsKey("Summon Carbuncle") == true ? (HasPet(me) ? "; pet out" : "; NO PET") : "";
        Log.Note($"{a.Name} refused: {why} (code {code}, #{id} at {(target == 0xE000_0000UL ? "self" : "target")}{pet}; was {lastOffBy:0}° off facing; moving: {Mover.Moving}; in combat: {Plugin.Condition[ConditionFlag.InCombat]})");
    }

    // ================================================================ bar: queue, potions

    /// <summary>Clicked on the bar. Live: goes into the next slot it fits. Otherwise: used now.</summary>
    public BoundAction? Queued { get; private set; }
    private DateTime queuedUntil;

    public void Queue(BoundAction a)
    {
        if (Mode == PilotMode.Live && !Paused)
        {
            Queued = a;
            queuedUntil = DateTime.UtcNow.AddSeconds(Math.Clamp(config.QueueSeconds, 1, 30));
            return;
        }
        if (Job != null) Press(a, GameState.Read(Job), queued: true);
    }

    /// <summary>Who the last queued "move to ally" dash went to, and why.</summary>
    public string AllyDashWhy { get; private set; } = "";

    public void ClearQueue() => Queued = null;

    private DateTime nextPotionCheck = DateTime.MinValue;
    public string PotionStatus { get; private set; } = "";

    /// <summary>Keep the potion action in step with the toggle and your inventory (every 10 s).</summary>
    private void RefreshPotion()
    {
        if (Job == null || DateTime.UtcNow < nextPotionCheck) return;
        nextPotionCheck = DateTime.UtcNow.AddSeconds(10);
        if (!config.TogglesFor(Job.Def.Job).Potions) { Job.SetPotion(0, ""); PotionStatus = "off"; return; }
        var pick = Potions.Pick(config, Job.Def.MainStat);
        Job.SetPotion(pick?.UseId ?? 0, pick?.Name ?? "");
        PotionStatus = pick == null ? (config.Potion == PotionChoice.Specific ? "chosen potion not in your bags" : $"no {Job.Def.MainStat} potion in your bags") : pick.Label;
    }

    public void PotionSettingsChanged() => nextPotionCheck = DateTime.MinValue;

    /// <summary>A damageable target with no GCD progress for two GCD lengths enters safe mode;
    /// four more without confirmed progress issues a throttled diagnostic; manual pause remains independent.</summary>
    private void CheckStall(GameState g, bool accepted = false)
    {
        if (!g.HasTarget) { ClearDowntimeStall(); return; }
        if (g.GcdRemaining > 0.05) { stallSince = null; return; }
        var candidates = SafeCandidates(g);
        var am = ActionManager.Instance();
        var step = RotationStallGate.CheckReadyStall(ref stallSince, g, Job!, StallSettings(), candidates.Count > 0,
            Facing.Held, Mover.Moving, SafeMode, DateTime.UtcNow,
            am == null ? null : id => am->GetAdjustedActionId(id),
            am == null ? null : (id, target) => am->GetActionStatus(ActionType.Action, id, target));
        if (step == StallDecision.ResetAll) { ResetStallTimers(); return; }
        if (step == StallDecision.TrySafeMode) SafePress(g, candidates, allowPress: !accepted);
    }

    private PlannerSettings StallSettings()
    {
        var t = config.TogglesFor(Job!.Def.Job);
        return new PlannerSettings { NoPull = config.NoPullWithAoe, Aoe = t.Aoe,
            MpFloor = Math.Max(t.KeepRaiseMp ? Job.RaiseMpCost : 0, TankMpFloor()),
            Held = t.HoldBurst || Pull.Gathering ? Job.Def.Burst.ToHashSet() : new() };
    }

    private void ResetStallTimers()
    {
        stallSince = safeSince = null;
        lastStallWarn = lastSafeRetry = DateTime.MinValue;
        SafeMode = false;
    }

    private void ClearDowntimeStall()
    {
        // An intentional hold is not a stalled rotation: no stale timeout or positional
        // commitment should survive a boss disappearing. User pause state is not changed.
        ResetStallTimers();
        committedFinisher = null;
    }

    private void SafePress(GameState g, List<BoundAction>? candidates = null, bool allowPress = true)
    {
        if (!g.HasTarget) { ClearDowntimeStall(); return; }
        candidates ??= SafeCandidates(g);
        var am = ActionManager.Instance();
        if (RotationStallGate.IntentionalHold(g, Job!, StallSettings(), candidates.Count > 0, Facing.Held, Mover.Moving,
            am == null ? null : id => am->GetAdjustedActionId(id),
            am == null ? null : (id, target) => am->GetActionStatus(ActionType.Action, id, target)))
        { ResetStallTimers(); return; }
        var now = DateTime.UtcNow;
        if (!SafeMode)
        {
            SafeMode = true;
            safeSince = now;
            Log.Note(candidates.Count == 0 ? "safe mode: no legal fallback GCD" : "safe mode");
            Plugin.ChatGui.PrintError(candidates.Count == 0 ? "[Combat Pilot] Planner stalled: no legal fallback GCD; watching for recovery." : "[Combat Pilot] Planner stalled: safe mode (fixed priority).");
        }
        if (RotationStallGate.ShouldWarn(safeSince, g, now, lastStallWarn))
        {
            lastStallWarn = now;
            Log.Note("persistent stall: waiting/retrying without overriding safety or user pause");
            Plugin.ChatGui.PrintError("[Combat Pilot] Rotation still stalled; monitoring for recovery.");
        }
        if (RotationStallGate.ShouldRetry(allowPress, now, lastSafeRetry) && candidates.FirstOrDefault() is { } pick)
        { lastSafeRetry = now; Log.SafeModePress(); Press(pick, g); }
    }

    private List<BoundAction> SafeCandidates(GameState g)
    {
        var am = ActionManager.Instance();
        if (am == null || !g.HasTarget) return new();
        var toggles = config.TogglesFor(Job!.Def.Job);
        var set = new PlannerSettings { NoPull = config.NoPullWithAoe, Aoe = toggles.Aoe };
        return RotationStallGate.SafeCandidates(g, Job, set, toggles.HoldBurst || Pull.Gathering,
            Math.Max(toggles.KeepRaiseMp ? Job.RaiseMpCost : 0, TankMpFloor()), Mover.Moving,
            pressId => am->GetAdjustedActionId(pressId),
            (id, target) => am->GetActionStatus(ActionType.Action, id, target));
    }

    // ================================================================ watching what got used

    /// <summary>
    /// Detect new GCDs (recast group 58 restarts) and oGCDs (their recast group loses a charge or
    /// restarts), and log each against the last decision made for that slot.
    /// </summary>
    private void Observe()
    {
        var am = ActionManager.Instance();
        if (am == null || Job == null) return;

        var gcd = am->GetRecastGroupDetail(57);
        if (gcd != null && gcd->IsActive)
        {
            var restarted = gcd->ActionId != lastGcdAction ? gcd->Elapsed < 0.5f : gcd->Elapsed + 0.05f < lastGcdElapsed;
            // The same GCD seen twice: the timer's action changes from Ninjutsu to the ninjutsu it became
            // right after it starts (seen live: Hyosho Ranryu counted twice in the report).
            if (restarted && (DateTime.UtcNow - lastGcdSeenAt).TotalSeconds < 0.6) restarted = false;
            if (restarted) lastGcdSeenAt = DateTime.UtcNow;
            if (restarted)
            {
                if (Sequence.Running)
                {
                    lastGcdAction = gcd->ActionId;
                    lastGcdElapsed = gcd->Elapsed;
                    goto ogcds;
                }
                // The GCD timer shows no action (#0) for GCDs whose main cooldown is another group (Summoner's
                // demis: their 60 s group, the GCD second): use what the Pilot just pressed.
                var used = Sequence.TakeFinished() ?? (gcd->ActionId == 0 && lastGcdPress.Name.Length > 0 && (DateTime.UtcNow - lastGcdPress.At).TotalSeconds < 1.5
                    ? lastGcdPress.Name : NameOf(gcd->ActionId));
                // A GCD we didn't ask for (seen live: Death Blossom 6x in 6 min on a single dummy):
                // say what the Pilot last pressed, so the next log shows whether it was us or something else.
                if ((pressedGcd ?? pendingGcd)?.Label is { } want && want != used && Job.ByName.TryGetValue(used, out var ua0) && ua0.Def.Sequence == null)
                {
                    var (pn, pid, pat) = lastGcdPress;
                    Log.Note($"{Log.FightTime:0.0}s: {used} (#{gcd->ActionId}) went out; wanted {want}; Pilot last pressed " +
                             (pn.Length == 0 ? "nothing" : $"{pn} (#{pid}) {(DateTime.UtcNow - pat).TotalSeconds:0.00}s before"));
                }
                Opener.OnGcdUsed(used);
                // A sequence is logged when the GCD after it starts, so its own time is not a gap: mudras
                // 0.5 s each plus the ninjutsu's 1.5 s (its gcdTime). Checked against the game log: Suiton
                // 5.1 s after the GCD before it is perfect play, not 1 s lost.
                var gl = LastState?.GcdLength ?? 2.5;
                var allow = gl + (Job.ByName.TryGetValue(used, out var sq) && sq.Def.Sequence is { } steps
                    ? (sq.Def.GcdTime > 0 ? sq.Def.GcdTime : 0.5 * (steps.Count - 1) + 1.5) + 0.1
                    // Otherwise the gap is the previous GCD's own length (Slipstream 3.3 s, Emerald Rite 1.4 s).
                    : Job.ByName.TryGetValue(Log.LastGcdName, out var prev) && prev.Def.Sequence == null ? prev.GcdTimeAt(gl) - gl : 0);
                Log.Used(used, true, allow);
                Heal.Used(Job, used);
                // Positional: judged where you stand as it goes out (the report's landed/missed).
                if (Job.ByName.TryGetValue(used, out var ua) && ua.Def.Positional is { } need &&
                    Plugin.TargetManager.Target is { } pt && Plugin.ObjectTable.LocalPlayer is { } pme && LastState?.Position is { Omni: false })
                {
                    var tn = pme.StatusList.Any(st => st.StatusId != 0 && StatusNames.Of(st.StatusId) == Job.Def.TrueNorthStatus);
                    Log.Positional(used, need, Positionals.AngleOf(pme.Position, pt), tn);
                }
                Record(pressedGcd ?? pendingGcd, used, true);
                pendingGcd = pressedGcd = null;
                // The weave window before this GCD is over.
                if (pendingWeave != null && !weaveUsedThisWindow) Record(pendingWeave, "(nothing)", false);
                pendingWeave = null;
                weaveUsedThisWindow = false;
                stallSince = null;
                if (SafeMode && safeSince is { } s && (DateTime.UtcNow - s).TotalSeconds > 1 && LastGcd?.Error == null && LastGcd?.Action != null)
                {
                    SafeMode = false;
                    safeSince = null;
                }
                else if (SafeMode) safeSince = DateTime.UtcNow; // real progress restarts the bounded timeout
            }
            lastGcdAction = gcd->ActionId;
            lastGcdElapsed = gcd->Elapsed;
        }

        ogcds:
        var seenIds = new HashSet<uint>();
        var seenGroups = new HashSet<int>();
        foreach (var a in Job.Actions)
        {
            if (a.IsGcd || a.IsItem || a.CooldownGroup < 0) continue;
            var id = am->GetAdjustedActionId(a.Id);
            // Keyed by the timer of the action the button is NOW (High Jump -> Mirage Dive, Geirskogul ->
            // Nastrond): keyed by the base button's group, two different timers were compared and phantom
            // uses were logged (Dragoon M4: 36 Mirage Dives reported, 12 in the game's log).
            var group = am->GetRecastGroup((int)ActionType.Action, id);
            // Two entries on one button (Imperator and Blade of Honor) or one timer are one use, not two.
            if (!seenIds.Add(id) || !seenGroups.Add(group)) continue;
            var charges = (int)am->GetCurrentCharges(id);
            var elapsed = am->GetRecastTimeElapsed(ActionType.Action, id);
            if (lastCd.TryGetValue(group, out var prev))
            {
                var used = charges < prev.Charges || (am->IsRecastTimerActive(ActionType.Action, id) && elapsed + 0.05f < prev.Elapsed && elapsed < 1f);
                if (used)
                {
                    var det = am->GetRecastGroupDetail(am->GetRecastGroup((int)ActionType.Action, id));
                    var name = NameOf(det != null && det->ActionId != 0 ? det->ActionId : id);
                    // Mudras and ninjutsu belong to their sequence (logged once, as the GCD it makes).
                    if (Sequence.Running || a.Def.PlanNever || (Job.ByName.TryGetValue(name, out var na) && (na.IsGcd || na.Def.PlanNever)))
                    {
                        if (!Sequence.Running) Heal.Used(Job, name);
                        lastCd[group] = (charges, elapsed);
                        continue;
                    }
                    Record(pendingWeave, name, false);
                    Log.Used(name, false, 0);
                    pendingWeave = null;
                    weaveUsedThisWindow = true;
                }
            }
            lastCd[group] = (charges, elapsed);
        }
    }

    private string heldWanted = "";
    private Decision? pressedGcd;
    private string? committedFinisher;
    private DateTime lastGcdSeenAt = DateTime.MinValue;
    private (string Name, uint Id, DateTime At) lastGcdPress = ("", 0, DateTime.MinValue);

    private void Record(Decision? d, string actual, bool gcd)
    {
        if (d == null) return;
        var wanted = d.Label;
        double? lost = null;
        if (d.RootScores.TryGetValue(actual, out var got) && d.RootScores.Count > 0)
            lost = Math.Max(0, d.RootScores.Values.Max() - got);
        else if (actual == "(nothing)" && d.RootScores.TryGetValue("(skip)", out var skipped))
            lost = Math.Max(0, d.RootScores.Values.Max() - skipped);
        if (actual == "(nothing)" && wanted == "(skip)") return;
        // An oGCD left unpressed is counted once per stretch, not again in every weave window.
        if (!gcd && actual == "(nothing)")
        {
            if (wanted == heldWanted) return;
            heldWanted = wanted;
        }
        else if (!gcd || actual == heldWanted) heldWanted = "";
        // A decision made well before the slot it's logged against may be about the slot before
        // (Listen: RSR pressed before this plan was ready).
        var age = (DateTime.UtcNow - d.MadeAt).TotalSeconds;
        // The closest alternatives the planner weighed (score relative to its pick).
        var alts = d.RootScores.Count > 1
            ? "alts: " + string.Join(", ", d.RootScores.OrderByDescending(r => r.Value).Take(4).Select(r => $"{r.Key} {r.Value - d.RootScores.Values.Max():+0;-0}"))
            : "";
        var outs = d.Excluded.Count > 0 ? "out: " + string.Join(", ", d.Excluded.Take(5)) : "";
        if (d.ForGcd && committedFinisher != null) outs = (outs.Length > 0 ? outs + "; " : "") + $"committed to {committedFinisher}";
        var note = string.Join(" | ", new[] { d.Error ?? "", age > 1.5 ? $"stale {age:0.0}s" : "", d.State, alts, outs }.Where(x => x.Length > 0));
        Log.Add(new DecisionRecord(Log.FightTime, gcd, wanted, actual, lost, string.Join(" > ", d.Path.Take(8)), note));
    }

    /// <summary>Compact view of the state a decision was made from (the log's note column).</summary>
    /// <summary>Auto-move's status as of the last tick, for the fight log (Snapshot is static).</summary>
    private static string moverStatus = "";
    /// <summary>Why burst is held (gathering), for the fight log.</summary>
    private static string pullNote = "";

    private static string Snapshot(GameState g, JobBinding job)
    {
        var parts = new List<string>
        {
            g.Combo != null ? $"combo {g.Combo} {g.ComboRemaining:0.0}s"
            : g.ComboRaw != 0 ? $"combo UNKNOWN #{g.ComboRaw} {Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(g.ComboRaw)?.Name.ExtractText()}"
            : "no combo",
        };
        foreach (var (name, v) in g.Statuses)
            if (job.Def.Statuses.ContainsKey(name) || job.Actions.Any(a => a.Def.Dot?.Status == name) || name == job.Def.TrueNorthStatus)
                parts.Add(v.Stacks > 1 ? $"{name} x{v.Stacks} {v.Left:0}s" : $"{name} {v.Left:0}s");
        if (job.Def.Gauge != null) parts.Add($"gauge {g.Gauge}");
        if (g.TargetTtk < 999) parts.Add($"ttk {g.TargetTtk:0}s");
        if (g.RangeNote.Length > 0) parts.Add(g.RangeNote);
        // Test logging: where you were and which way you faced when this was decided.
        if (Plugin.ObjectTable.LocalPlayer is { } me && Plugin.TargetManager.Target is { } tg)
        {
            var ring = System.Numerics.Vector2.Distance(new(me.Position.X, me.Position.Z), new(tg.Position.X, tg.Position.Z)) - tg.HitboxRadius - me.HitboxRadius;
            parts.Add($"facing {Facing.OffBy(me, tg):0}° off; {(g.PlayerMoving ? "moving" : "still")}; {ring:0.0} y from ring");
            if (g.Enemies.Count > 1) parts.Add($"{g.Enemies.Count} enemies near");
            // AoE reach per decision (0.27.1: one-target AoE presses weren't diagnosable from the log).
            var reach = job.Actions.Where(a => a.IsAoe && a.IsGcd && g.HitTtks.TryGetValue(a.Id, out var h) && h.Length > 0)
                .Select(a => (a.Name, N: g.HitTtks[a.Id].Length)).OrderByDescending(x => x.N).FirstOrDefault();
            parts.Add(reach.Name == null ? "AoE reach 0" : $"AoE reach {reach.N} ({reach.Name})");
            // Who's moving you (0.27.3): Combat Pilot's auto-move status, so its moves can be told apart
            // from AutoDuty's/BossMod's when reviewing a dungeon run.
            if (moverStatus.Length > 0) parts.Add($"auto-move: {moverStatus}");
            if (pullNote.Length > 0) parts.Add($"held: {pullNote}");
        }
        if (g.DangerIn != null || g.CastLeeway != null)
            parts.Add($"BossMod: next AoE {(g.DangerIn is { } di ? di.ToString("0.0") + "s" : "none")}, here {(g.SafeHere == true ? "safe" : g.SafeHere == false ? $"unsafe (run ~{g.RunFor:0.0}s)" : "?")}" +
                      (g.CastLeeway is { } cl ? $", cast leeway {cl:0.0}s" : ""));
        if (job.Def.MpValue > 0) parts.Add($"MP {g.Mp}");
        if (g.Position is { Omni: false } pos) parts.Add($"at {pos.Side}");
        return string.Join("; ", parts);
    }

    private string NameOf(uint actionId)
    {
        var a = Job?.Actions.FirstOrDefault(x => x.Id == actionId);
        if (a != null) return a.Name;
        var n = Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(actionId)?.Name.ExtractText();
        return string.IsNullOrEmpty(n) ? $"#{actionId}" : n; // unnamed rows by id (0.17.2's demi summons logged as "")
    }

    private void EndFight()
    {
        if (!wasInFight) return;
        wasInFight = false;
        pendingGcd = pendingWeave = pressedGcd = null;
        SafeMode = false;
        stallSince = safeSince = null;
        Party.EndFight();
        Opener.Stop("ended (fight over)");
        Mover.Halt("");
        // DPS for the report, from Combat Recorder (if it's loaded).
        try
        {
            if (Plugin.ObjectTable.LocalPlayer is { } meNow &&
                Plugin.PluginInterface.GetIpcSubscriber<uint, double[]>("CombatRecorder.Damage").InvokeFunc(meNow.EntityId) is { Length: 2 } dmg)
                Log.SetDamage(dmg[0], dmg[1]);
        }
        catch (Exception) { }
        Log.End();
    }

    // ================================================================ kill switch

    private void KillSwitch()
    {
        var ks = Plugin.KeyState;
        var down = ks[config.KillKey] &&
                   (!config.KillCtrl || ks[Dalamud.Game.ClientState.Keys.VirtualKey.CONTROL]) &&
                   (!config.KillShift || ks[Dalamud.Game.ClientState.Keys.VirtualKey.SHIFT]) &&
                   (!config.KillAlt || ks[Dalamud.Game.ClientState.Keys.VirtualKey.MENU]);
        if (down && !killHeld) SetPaused(!Paused, "kill-switch key");
        killHeld = down;
    }

    /// <summary>Mode change from the UI or a command: also turns RSR off / hands it back.</summary>
    public void ModeChanged()
    {
        if (Job == null) return;
        var mode = config.ModeFor(Job.Def.Job);
        if (mode == PilotMode.Live && config.UnloadRsr) rsr.KeepUnloaded();
        else if (mode == PilotMode.Live && config.TurnOffRsr) rsr.TurnOff();
        else if (mode != PilotMode.Live) HandBackRsr();
    }

    public void Rebind() => Job = null;

    /// <summary>Leaving Live: load RSR again if we unloaded it (and start it if we'd stopped it).</summary>
    private void HandBackRsr()
    {
        // RSR comes back loaded and OFF: Combat Pilot never starts its rotation.
        if (rsr.WeUnloaded) { if (config.HandBackToRsr) rsr.Reload(); return; }
        rsr.HandBack();
    }

    public int RsrUnloads => rsr.TimesUnloaded;

    /// <summary>How many times RSR turned itself back on while Live (Pilot tab).</summary>
    public int RsrForcedOff => rsr.TimesForcedOff;

    private Stats.Snapshot? stats;
    private DateTime statsAt = DateTime.MinValue;

    /// <summary>Your substats, re-read every 5 s (gear swaps, level sync).</summary>
    public Stats.Snapshot? StatsNow()
    {
        if (DateTime.UtcNow - statsAt > TimeSpan.FromSeconds(5))
        {
            stats = Stats.Read(level);
            statsAt = DateTime.UtcNow;
        }
        return stats;
    }

    /// <summary>Bar button: run the opener from the next GCD.</summary>
    public void StartOpenerNow()
    {
        if (Job == null || OpenerRunner.Pick(Job, config.TogglesFor(Job.Def.Job)) is not { } def) return;
        Opener.Start(def);
    }
}
