using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;

namespace BeastmasterHelper;

public enum RunState { Idle, Picking, Travelling, Searching, Approaching, Weakening, Finishing, Verifying, Grinding, Defending, Done }

/// <summary>
/// The capture loop. For each beast on the route that isn't in your Bestiary yet and is at or below your
/// level: travel there, find one nobody else is fighting, weaken it with Smash Axe (weakest hit, no combo),
/// Capture it once it's low (or the next hit would kill it), then finish it; the capture is decided when it
/// dies. Combat Pilot is paused for that fight (its familiar loop and combos would kill the beast first) and
/// fights everything else when it's Live: mobs that attack you, and EXP grinding when the next beast is
/// above your level.
/// </summary>
public sealed unsafe class CaptureRunner : IDisposable
{
    public const uint BeastmasterJob = 43;
    private const uint SmashAxe = 44879, AxebladeBite = 44883, Shieldsplitter = 44885, CaptureAction = 44880;
    private const uint InterestCaptured = 4626;
    private const float MeleeReach = 2.6f;
    private const float CaptureReach = 9.5f; // Capture: 10 y

    private readonly Configuration config;
    private readonly VNavIpc vnav;
    private readonly Travel travel;
    private readonly PilotIpc pilot;
    private readonly Random rng = new();

    public List<RouteStop> Stops { get; } = Route.Load();
    private readonly List<RouteStop> grindSpots = Route.LoadGrindSpots();
    private RouteStop? grindSpot;          // the levelling spot it last got to (or failed to)
    private RouteStop? toGrindSpot;        // the levelling spot it's travelling to
    public RunState State { get; private set; } = RunState.Idle;
    public string Status { get; private set; } = "Idle";
    public RouteStop? Current { get; private set; }
    public List<string> Log { get; } = new();
    /// <summary>Beasts given up on this run (not found, or failed every try).</summary>
    public HashSet<string> GaveUp { get; } = new();
    public int Captured { get; private set; }

    private RouteStop? only;               // "capture just this one"
    private ulong targetId;
    private uint prevHp;
    private uint lastDrop;
    private uint lowestHp;
    private bool resting;
    private DateTime lastProgress;
    private DateTime captureRefusedSince = DateTime.MinValue;
    private int countBefore;
    private int tries;
    private int wanderRounds;
    private int goalLevel;
    private DateTime phaseStarted, lastTick, lastPress, lastMove;
    private RunState afterDefending;
    /// <summary>Mobs it couldn't reach while levelling: left alone for the rest of the run.</summary>
    private readonly HashSet<ulong> ignored = new();
    private DateTime targetSince;
    private DateTime lastGcd;
    private const int GcdGroup = 57;

    public CaptureRunner(Configuration config, VNavIpc vnav, Travel travel, PilotIpc pilot)
    {
        this.config = config;
        this.vnav = vnav;
        this.travel = travel;
        this.pilot = pilot;
        if (!config.AvoidSeeded)
        {
            // The two stronger monsters that killed you before the avoid list existed.
            config.AvoidMobs.Add("Rockskin Peiste");
            config.AvoidMobs.Add("Scarred Antelope");
            config.AvoidSeeded = true;
            config.Save();
        }
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        Plugin.Framework.Update -= OnUpdate;
        pilot.Resume();
    }

    public bool Running => State is not (RunState.Idle or RunState.Done);

    /// <summary>Start the route (or capture just one beast).</summary>
    public void Start(RouteStop? just)
    {
        only = just;
        GaveUp.Clear();
        grindSpot = toGrindSpot = null;
        ignored.Clear();
        Captured = 0;
        Note(just == null ? "Started the capture route." : $"Capturing {just.Name}.");
        Enter(RunState.Picking);
    }

    public void Stop(string why)
    {
        travel.Stop();
        vnav.Stop();
        pilot.Resume();
        if (Running) Note($"Stopped: {why}.");
        State = RunState.Idle;
        Status = why;
    }

    /// <summary>Next beast to capture now: route order, not caught, not skipped, at or below your level.</summary>
    public RouteStop? NextStop(int level) =>
        (only != null ? new List<RouteStop> { only } : Stops)
        .FirstOrDefault(s => Bestiary.IsCaught(s.Pet) != true && !config.Skip.Contains(s.Name) && !GaveUp.Contains(s.Name) && s.Level <= level);

    private RouteStop? NextAboveLevel(int level) =>
        (only != null ? new List<RouteStop> { only } : Stops)
        .Where(s => Bestiary.IsCaught(s.Pet) != true && !config.Skip.Contains(s.Name) && !GaveUp.Contains(s.Name) && s.Level > level)
        .OrderBy(s => s.Level).FirstOrDefault();

    // ================================================================ loop

    private void OnUpdate(IFramework framework)
    {
        if (!Running) return;
        var now = DateTime.UtcNow;
        if ((now - lastTick).TotalSeconds < 0.15) return;
        lastTick = now;
        try { Tick(); }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Beastmaster Helper tick failed");
            Stop("error (see /xllog)");
        }
    }

    private void Tick()
    {
        var me = Plugin.ObjectTable.LocalPlayer;
        if (me == null || Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51]) return;
        if (me.IsDead)
        {
            // Whatever killed you goes on the avoid list (Settings shows it; remove a name there to allow it again).
            var killer = Target() ?? Attacker(me, 0);
            if (killer != null && config.AvoidMobs.Add(killer.Name.TextValue))
            {
                config.Save();
                Note($"{killer.Name} (level {killer.Level}, rank {Rank(killer)}, {killer.MaxHp} HP) killed you: avoiding it from now on.");
            }
            Stop("you died");
            return;
        }
        if (me.ClassJob.RowId != BeastmasterJob) { Stop("switch to Beastmaster first"); return; }
        if (!Bestiary.Ready) { Status = "Waiting for the Bestiary list"; return; }
        if (Crucible.Active) { travel.Stop(); Status = "Paused: in the Crucible"; return; }

        // Something attacked you outside a capture fight: deal with it first.
        if (Plugin.Condition[ConditionFlag.InCombat] && State is RunState.Picking or RunState.Travelling or RunState.Searching or RunState.Grinding)
        {
            afterDefending = State == RunState.Grinding ? RunState.Grinding : RunState.Picking;
            travel.Stop();
            Enter(RunState.Defending);
        }
        // Something other than the beast attacked you during a capture: fight it off, then look for the beast again.
        else if (State is RunState.Approaching or RunState.Weakening && Attacker(me, targetId) is { } add)
        {
            Note($"{add.Name} is attacking you: fighting it off first.");
            travel.Stop();
            pilot.Resume();
            targetId = add.GameObjectId;
            Plugin.TargetManager.Target = add;
            afterDefending = RunState.Searching;
            Enter(RunState.Defending);
        }

        // Low on HP between fights: stand still until it's back up before pulling anything else.
        if (!Plugin.Condition[ConditionFlag.InCombat] && State is RunState.Searching or RunState.Grinding)
        {
            var hp = me.MaxHp == 0 ? 100 : me.CurrentHp * 100.0 / me.MaxHp;
            if (!resting && hp < config.RestBelowPercent) { resting = true; travel.Stop(); targetId = 0; }
            if (resting && hp >= 95) resting = false;
            if (resting) { Status = $"Resting ({hp:0}% HP)"; return; }
        }
        else resting = false;

        switch (State)
        {
            case RunState.Picking: Pick(me); break;
            case RunState.Travelling: TickTravel(); break;
            case RunState.Searching: Search(me); break;
            case RunState.Approaching: Approach(me); break;
            case RunState.Weakening: Weaken(me); break;
            case RunState.Finishing: Finish(me); break;
            case RunState.Verifying: Verify(); break;
            case RunState.Grinding: Grind(me); break;
            case RunState.Defending: Defend(me); break;
        }
    }

    private void Pick(IBattleChara me)
    {
        toGrindSpot = null;
        pilot.Resume();
        var level = (int)me.Level;
        Current = NextStop(level);
        if (Current != null)
        {
            goalLevel = 0;
            tries = 0;
            wanderRounds = 0;
            if (Current.Territory == Plugin.ClientState.TerritoryType && FlatDistance(me.Position, Spot(Current)) < 60)
            {
                Enter(RunState.Searching);
                return;
            }
            Note($"Next: {Current.Name} ({Current.Zone}, level {Current.Level}).");
            travel.Go(Current.Territory, Current.WorldX, Current.WorldZ);
            Enter(RunState.Travelling);
            return;
        }
        var above = NextAboveLevel(level);
        if (above != null && config.GrindWhenUnderLevel)
        {
            Current = above;
            goalLevel = above.Level;
            Note($"Next beast is {above.Name} at level {above.Level}: levelling to {above.Level} first.");
            Enter(RunState.Grinding);
            return;
        }
        State = RunState.Done;
        Status = above != null ? $"Done for now: next beast ({above.Name}) needs level {above.Level}" :
                 GaveUp.Count > 0 ? $"Done; gave up on {string.Join(", ", GaveUp)}" :
                 only != null ? $"Done: {only.Name} is caught" : "Done: every beast on the route is caught";
        Note(Status);
    }

    private void TickTravel()
    {
        Status = toGrindSpot != null ? $"Levelling spot: {travel.Status}" : $"{Current?.Name}: {travel.Status}";
        if (travel.Busy) return;
        if (toGrindSpot != null)
        {
            grindSpot = toGrindSpot;
            toGrindSpot = null;
            if (travel.State == TravelState.Failed) Note($"Couldn't get to the levelling spot ({travel.Status}); levelling where I am.");
            Enter(RunState.Grinding);
            return;
        }
        if (travel.State == TravelState.Failed)
        {
            Note($"{Current?.Name}: {travel.Status}; skipping it for now.");
            if (Current != null) GaveUp.Add(Current.Name);
            Enter(RunState.Picking);
            return;
        }
        Enter(goalLevel > 0 && Current != null && Current.Level > (Plugin.ObjectTable.LocalPlayer?.Level ?? 0) ? RunState.Grinding : RunState.Searching);
    }

    // ---------------------------------------------------------------- finding the beast

    private void Search(IBattleChara me)
    {
        if (Current == null) { Enter(RunState.Picking); return; }
        // Capture doesn't work on a beast above your level: take the lowest level at or below yours, then the nearest.
        var beast = Current.Name;
        bool IsBeast(IBattleNpc n) => string.Equals(n.Name.TextValue, beast, StringComparison.OrdinalIgnoreCase);
        var found = Candidates(me, n => IsBeast(n) && n.Level <= me.Level)
            .OrderBy(n => n.Level).ThenBy(n => Vector3.Distance(n.Position, me.Position)).FirstOrDefault();
        if (found == null && config.GrindWhenUnderLevel && Candidates(me, IsBeast).Any())
        {
            // Only higher-level ones about: level up on the mobs here, then look again.
            goalLevel = me.Level + 1;
            Note($"{Current.Name}: the ones here are above level {me.Level}; levelling to {goalLevel} first.");
            Enter(RunState.Grinding);
            return;
        }
        if (found != null)
        {
            targetId = found.GameObjectId;
            Plugin.TargetManager.Target = found;
            travel.Stop();
            Enter(RunState.Approaching);
            return;
        }
        Status = $"Looking for {Current.Name}";
        if ((DateTime.UtcNow - phaseStarted).TotalSeconds < config.SearchSeconds && vnav.IsBusy) return;
        if ((DateTime.UtcNow - phaseStarted).TotalSeconds < config.SearchSeconds) return;
        // Not here: wander around the spot.
        if (++wanderRounds > config.WanderRounds)
        {
            Note($"{Current.Name}: none found around {Current.Zone} ({Current.MapX:0.0}, {Current.MapY:0.0}); skipping it for now.");
            GaveUp.Add(Current.Name);
            Enter(RunState.Picking);
            return;
        }
        var spot = Spot(Current);
        var angle = rng.NextDouble() * Math.PI * 2;
        var r = 15 + rng.NextDouble() * 25;
        var p = new Vector3(spot.X + (float)(Math.Cos(angle) * r), me.Position.Y, spot.Z + (float)(Math.Sin(angle) * r));
        if (vnav.NearestPoint(p, 5f, 60f) is { } ground) travel.Walk(ground);
        phaseStarted = DateTime.UtcNow;
    }

    /// <summary>Living, targetable enemies within 60 y that nobody else is already fighting.</summary>
    private IEnumerable<IBattleNpc> Candidates(IBattleChara me, Func<IBattleNpc, bool> filter, float range = 60)
    {
        var ours = Ours(me);
        foreach (var o in Plugin.ObjectTable)
        {
            if (o is not IBattleNpc n || (byte)n.BattleNpcKind != 5 || n.IsDead || n.CurrentHp == 0 || !n.IsTargetable) continue;
            if (ignored.Contains(n.GameObjectId)) continue;
            if (Vector3.Distance(n.Position, me.Position) > range) continue;
            // Marked stronger than usual (an icon before its level on the nameplate): leave it alone.
            if (Strong(n)) continue;
            // Claimed by someone else: in combat with a target that isn't you or yours.
            if ((n.StatusFlags & StatusFlags.InCombat) != 0 && !ours.Contains(n.TargetObjectId)) continue;
            if (filter(n)) yield return n;
        }
    }

    private readonly HashSet<string> loggedStrong = new();

    /// <summary>
    /// A mob to leave alone: one that killed you before (the avoid list), one with a nameplate icon, or one
    /// with far more HP than the other mobs of about its level here (the blue and red icons before the level
    /// mark stronger monsters; [Assumption] they come with much more HP, since the icons aren't the
    /// NamePlateIconId: a blue Scarred Antelope and a red Rockskin Peiste never showed up as one).
    /// </summary>
    private bool Strong(IBattleNpc n)
    {
        var name = n.Name.TextValue;
        if (config.AvoidMobs.Contains(name)) return true;
        var icon = ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)n.Address)->NamePlateIconId;
        if (icon != 0) { LogStrong(n, $"nameplate icon {icon}"); return true; }
        var peers = Plugin.ObjectTable.OfType<IBattleNpc>()
            .Where(o => (byte)o.BattleNpcKind == 5 && o.GameObjectId != n.GameObjectId && o.MaxHp > 0 && Math.Abs(o.Level - n.Level) <= 2
                        && o.Name.TextValue != name)
            .Select(o => o.MaxHp).OrderBy(h => h).ToList();
        if (peers.Count < 3) return false;
        var typical = peers[peers.Count / 2];
        if (n.MaxHp <= typical * 2.5) return false;
        LogStrong(n, $"{n.MaxHp} HP against {typical} for mobs of its level here");
        return true;
    }

    private void LogStrong(IBattleNpc n, string why)
    {
        if (!loggedStrong.Add(n.Name.TextValue)) return;
        Plugin.Log.Information($"Beastmaster Helper: leaving {n.Name} (level {n.Level}, rank {Rank(n)}) alone: {why}");
    }

    private static byte Rank(IBattleNpc n) =>
        Plugin.DataManager.GetExcelSheet<Lumina.Excel.Sheets.BNpcBase>().GetRowOrDefault(n.BaseId)?.Rank ?? 0;

    /// <summary>The nearest living enemy attacking you or your familiar, other than <paramref name="except"/>.</summary>
    private static IBattleNpc? Attacker(IBattleChara me, ulong except)
    {
        var ours = Ours(me);
        return Plugin.ObjectTable.OfType<IBattleNpc>()
            .Where(n => (byte)n.BattleNpcKind == 5 && !n.IsDead && n.CurrentHp > 0 && n.GameObjectId != except
                        // In combat, not just looking your way: an idle mob can have you as its target too.
                        && (n.StatusFlags & StatusFlags.InCombat) != 0 && ours.Contains(n.TargetObjectId))
            .OrderBy(n => Vector3.Distance(n.Position, me.Position)).FirstOrDefault();
    }

    /// <summary>How many other living enemies stand within 10 y of this one (they may join in).</summary>
    private static int Crowd(IBattleNpc n) =>
        Plugin.ObjectTable.OfType<IBattleNpc>().Count(o => (byte)o.BattleNpcKind == 5 && o.GameObjectId != n.GameObjectId && !o.IsDead && o.CurrentHp > 0
                                                         && Vector3.Distance(o.Position, n.Position) < 10);

    private static HashSet<ulong> Ours(IBattleChara me)
    {
        var ours = new HashSet<ulong> { me.GameObjectId };
        foreach (var o in Plugin.ObjectTable)
            if (o is IBattleNpc pet && pet.OwnerId == me.EntityId) ours.Add(pet.GameObjectId);
        return ours;
    }

    // ---------------------------------------------------------------- the capture fight

    private void Approach(IBattleChara me)
    {
        if (Target() is not { } t) { pilot.Resume(); Enter(RunState.Searching); return; }
        Status = $"Closing in on {t.Name}";
        // Pause Combat Pilot from the start: on "any target" it attacks the beast as soon as it's in reach.
        pilot.Pause();
        if (Reach(me, t) <= CaptureReach)
        {
            vnav.Stop();
            countBefore = Bestiary.Count;
            prevHp = t.CurrentHp;
            lowestHp = t.CurrentHp;
            lastProgress = DateTime.UtcNow;
            captureRefusedSince = DateTime.MinValue;
            lastDrop = 0;
            Enter(RunState.Weakening);
            return;
        }
        if ((DateTime.UtcNow - phaseStarted).TotalSeconds > 40) { Note($"Couldn't reach {t.Name}."); targetId = 0; pilot.Resume(); Enter(RunState.Searching); return; }
        if ((DateTime.UtcNow - lastMove).TotalSeconds > 1 || !vnav.IsBusy)
        {
            travel.Walk(t.Position);
            lastMove = DateTime.UtcNow;
        }
    }

    private void Weaken(IBattleChara me)
    {
        if (Target() is not { } t)
        {
            Note($"{Current?.Name} died before it was weak enough.");
            Enter(RunState.Verifying);
            return;
        }
        TrackDrop(t);
        var pct = t.MaxHp == 0 ? 100 : t.CurrentHp * 100.0 / t.MaxHp;
        // Capture can't kill and its odds go by the HP left when it lands, so it's the only attack until the beast
        // is low; from 10 y, so no auto-attacks land meanwhile. Then anything can finish it.
        if (HasMark(me, t) && pct <= config.FinishBelowPercent) { Enter(RunState.Finishing); return; }
        Status = $"{t.Name}: {pct:0}% HP, Capture";
        if (Reach(me, t) > CaptureReach) { Enter(RunState.Approaching); return; }
        vnav.Stop();

        // Capture refused for longer than a GCD (wrong level, a quest step first, out of sight...): don't stand there.
        var code = ActionStatus(CaptureAction, t);
        if (code == 0) captureRefusedSince = DateTime.MinValue;
        else if (captureRefusedSince == DateTime.MinValue) captureRefusedSince = DateTime.UtcNow;
        if (captureRefusedSince != DateTime.MinValue && (DateTime.UtcNow - captureRefusedSince).TotalSeconds > 8)
        {
            GiveUpOnBeast($"the game won't let you use Capture on it (code {code})" +
                          (Current?.Source.Contains("Hearts Aligned") == true ? "; it may need the Hearts Aligned quest step first" : ""));
            return;
        }
        Press(CaptureAction, t);

        // HP not going down (evading, out of reach, something healing it): give up on this one.
        if (t.CurrentHp < lowestHp) { lowestHp = t.CurrentHp; lastProgress = DateTime.UtcNow; }
        if ((DateTime.UtcNow - lastProgress).TotalSeconds > 25)
        {
            Note($"{t.Name}: no progress for 25 s; trying another.");
            targetId = 0;
            pilot.Resume();
            Enter(RunState.Searching);
            return;
        }
        if ((DateTime.UtcNow - phaseStarted).TotalSeconds > 90 && HasMark(me, t)) { Note($"{t.Name}: capture fight took too long; finishing it."); Enter(RunState.Finishing); }
    }

    private void GiveUpOnBeast(string why)
    {
        var name = Current?.Name ?? "beast";
        Note($"{name}: {why}; skipping it for now.");
        GaveUp.Add(name);
        targetId = 0;
        pilot.Resume();
        Enter(RunState.Picking);
    }

    private uint ActionStatus(uint action, IBattleNpc t)
    {
        var am = ActionManager.Instance();
        return am == null ? 0 : am->GetActionStatus(ActionType.Action, action, t.GameObjectId);
    }

    private void Finish(IBattleChara me)
    {
        if (Target() is not { } t) { Enter(RunState.Verifying); return; }
        Status = $"{t.Name}: marked, finishing it";
        if (Reach(me, t) > MeleeReach)
        {
            if ((DateTime.UtcNow - lastMove).TotalSeconds > 1) { travel.Walk(t.Position); lastMove = DateTime.UtcNow; }
            return;
        }
        vnav.Stop();
        Press(NextCombo(me), t);
    }

    private void Verify()
    {
        var name = Current?.Name ?? "beast";
        var got = Bestiary.Count > countBefore || (Current != null && Bestiary.IsCaught(Current.Pet) == true);
        if (got)
        {
            Captured++;
            Note($"Captured {name}!");
            targetId = 0;
            Enter(RunState.Picking);
            return;
        }
        if ((DateTime.UtcNow - phaseStarted).TotalSeconds < 5) { Status = $"{name}: checking the Bestiary"; return; }
        targetId = 0;
        if (++tries >= config.TriesPerBeast)
        {
            Note($"{name}: no capture after {tries} tries; skipping it for now.");
            if (Current != null) GaveUp.Add(Current.Name);
            Enter(RunState.Picking);
            return;
        }
        Note($"{name}: not captured (try {tries}/{config.TriesPerBeast}); trying another.");
        pilot.Resume();
        Enter(RunState.Searching);
    }

    // ---------------------------------------------------------------- grinding and self-defence

    private void Grind(IBattleChara me)
    {
        if (me.Level >= goalLevel) { Note($"Level {me.Level}: back to capturing."); goalLevel = 0; Enter(RunState.Picking); return; }
        Status = $"Levelling to {goalLevel} (now {me.Level})";
        var t = Target();
        if ((t == null || t.IsDead) && SummonChocobo()) return;
        if (t != null && !Plugin.Condition[ConditionFlag.InCombat] && (DateTime.UtcNow - targetSince).TotalSeconds > 20)
        {
            // Never got to it (out of reach, wrong floor, someone else's): leave it alone.
            ignored.Add(t.GameObjectId);
            t = null;
            targetId = 0;
        }
        if (t == null || t.IsDead)
        {
            // Mobs near your level (up to GrindLevelsAbove above, down to 3 below): the nearest one that qualifies.
            // Distance decides; a mob with others standing right by it (they may join in) or above your level
            // counts as 20 y further per extra mob / level, so a close one still wins over a far "ideal" one.
            int lo = me.Level - 3, hi = me.Level + config.GrindLevelsAbove;
            t = Candidates(me, n => n.Level >= lo && n.Level <= hi, 120)
                .OrderBy(n => Vector3.Distance(n.Position, me.Position) + 20 * Crowd(n) + 20 * Math.Max(0, n.Level - me.Level))
                .FirstOrDefault();
            if (t == null)
            {
                // None in sight: go to the levelling spot for your level (another zone if need be), then look around it.
                var spot = grindSpots.Where(g => g.Level <= me.Level).OrderByDescending(g => g.Level).FirstOrDefault();
                if (spot != null && !Plugin.Condition[ConditionFlag.InCombat]
                    && (spot.Territory != Plugin.ClientState.TerritoryType || FlatDistance(me.Position, Spot(spot)) > 80)
                    && spot != grindSpot)
                {
                    Note($"Levelling at {spot.Zone} ({spot.MapX:0.0}, {spot.MapY:0.0}): mobs around level {spot.Level}.");
                    toGrindSpot = spot;
                    travel.Go(spot.Territory, spot.WorldX, spot.WorldZ);
                    Enter(RunState.Travelling);
                    return;
                }
                if (!vnav.IsBusy && (DateTime.UtcNow - lastMove).TotalSeconds > 5)
                {
                    var c = spot != null && spot.Territory == Plugin.ClientState.TerritoryType ? Spot(spot) : me.Position;
                    var angle = rng.NextDouble() * Math.PI * 2;
                    var r = FlatDistance(me.Position, c) > 40 ? 0 : 20 + rng.NextDouble() * 25;
                    var p = new Vector3(c.X + (float)(Math.Cos(angle) * r), me.Position.Y, c.Z + (float)(Math.Sin(angle) * r));
                    if (vnav.NearestPoint(p, 5f, 60f) is { } ground) travel.Walk(ground);
                    Status = $"Levelling to {goalLevel}: looking for mobs level {lo}-{hi}";
                    lastMove = DateTime.UtcNow;
                }
                return;
            }
            targetId = t.GameObjectId;
            targetSince = DateTime.UtcNow;
            Plugin.TargetManager.Target = t;
        }
        Fight(me, t);
    }

    private void Defend(IBattleChara me)
    {
        if (!Plugin.Condition[ConditionFlag.InCombat])
        {
            targetId = 0;
            Enter(afterDefending);
            return;
        }
        var ours = Ours(me);
        var t = Target();
        // Fight whatever is actually hitting you: keep the current target only while it's on you (or nothing else is).
        var attacker = Attacker(me, 0);
        if (t == null || t.IsDead || (attacker != null && !ours.Contains(t.TargetObjectId)))
        {
            t = attacker;
            if (t == null) { Status = "In combat (waiting it out)"; return; }
            targetId = t.GameObjectId;
            Plugin.TargetManager.Target = t;
        }
        Status = $"Fighting {t.Name}";
        Fight(me, t);
    }

    /// <summary>A normal fight: Combat Pilot when it's Live (opened with Smash Axe), else the axe combo.</summary>
    private void Fight(IBattleChara me, IBattleNpc t)
    {
        pilot.Resume();
        if (Reach(me, t) > MeleeReach)
        {
            if ((DateTime.UtcNow - lastMove).TotalSeconds > 1) { travel.Walk(t.Position); lastMove = DateTime.UtcNow; }
            return;
        }
        vnav.Stop();
        var am = ActionManager.Instance();
        var gcd = am == null ? null : am->GetRecastGroupDetail(GcdGroup);
        if (gcd != null && gcd->IsActive) lastGcd = DateTime.UtcNow;
        // Combat Pilot fights when it's Live and actually pressing; if no GCD has gone off for a few seconds
        // (not Live on this job, paused, nothing planned) the axe combo takes over.
        if (config.UseCombatPilot && pilot.IsLive && Plugin.Condition[ConditionFlag.InCombat] && (DateTime.UtcNow - lastGcd).TotalSeconds < 3) return;
        Press(NextCombo(me), t);
    }

    /// <summary>The next step of the axe combo: Smash Axe → Axeblade Bite (2) → Shieldsplitter (12).</summary>
    private static uint NextCombo(IBattleChara me)
    {
        var am = ActionManager.Instance();
        var combo = am == null ? 0u : am->Combo.Action;
        return combo == SmashAxe && me.Level >= 2 ? AxebladeBite : combo == AxebladeBite && me.Level >= 12 ? Shieldsplitter : SmashAxe;
    }

    // ---------------------------------------------------------------- helpers

    private IBattleNpc? Target()
    {
        if (targetId == 0) return null;
        return Plugin.ObjectTable.SearchById(targetId) is IBattleNpc n && !n.IsDead && n.CurrentHp > 0 ? n : null;
    }

    private void TrackDrop(IBattleNpc t)
    {
        if (t.CurrentHp < prevHp) lastDrop = Math.Max(lastDrop * 3 / 4, prevHp - t.CurrentHp);
        prevHp = t.CurrentHp;
    }

    private const uint GysahlGreens = 4868;
    private DateTime lastGreens;
    private bool warnedNoGreens;

    /// <summary>
    /// Between pulls while levelling: Gysahl Greens when your chocobo isn't out, or has under 5 minutes left
    /// (they add time). Only out of combat, on foot and not casting. True when it used them (wait a moment).
    /// </summary>
    private bool SummonChocobo()
    {
        if (!config.ChocoboWhileLevelling || (DateTime.UtcNow - lastGreens).TotalSeconds < 5) return false;
        if (Plugin.Condition[ConditionFlag.InCombat] || Plugin.Condition[ConditionFlag.Mounted] || Plugin.Condition[ConditionFlag.Casting]) return false;
        var left = UIState.Instance()->Buddy.CompanionInfo.TimeLeft;
        var isOut = Plugin.BuddyList.CompanionBuddy != null;
        if (isOut && left > 300) return false;
        var inv = InventoryManager.Instance();
        if (inv == null) return false;
        if (inv->GetInventoryItemCount(GysahlGreens) == 0)
        {
            if (!warnedNoGreens) { Note("No Gysahl Greens in your bags: levelling without your chocobo."); warnedNoGreens = true; }
            return false;
        }
        lastGreens = DateTime.UtcNow;
        travel.Stop();
        AgentInventoryContext.Instance()->UseItem(GysahlGreens);
        Status = isOut ? "Topping up your chocobo's time" : "Calling your chocobo";
        return true;
    }

    private static bool HasMark(IBattleChara me, IBattleNpc t)
    {
        foreach (var st in t.StatusList)
            if (st.StatusId == InterestCaptured && st.SourceId == me.EntityId) return true;
        return false;
    }

    private void Press(uint action, IBattleNpc t)
    {
        if ((DateTime.UtcNow - lastPress).TotalSeconds < 0.3) return;
        var am = ActionManager.Instance();
        if (am == null || am->AnimationLock > 0) return;
        if (Travel.IsMounted()) { Travel.DoDismount(); lastPress = DateTime.UtcNow; return; }
        if (am->GetActionStatus(ActionType.Action, action, t.GameObjectId) != 0) return;
        Plugin.TargetManager.Target = t;
        if (am->UseAction(ActionType.Action, action, t.GameObjectId)) lastPress = DateTime.UtcNow;
    }

    private static float Reach(IBattleChara me, IGameObject t) =>
        Vector2.Distance(new(me.Position.X, me.Position.Z), new(t.Position.X, t.Position.Z)) - t.HitboxRadius - me.HitboxRadius;

    private static float FlatDistance(Vector3 a, Vector3 b) => Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));

    private static Vector3 Spot(RouteStop s) => new(s.WorldX, 0, s.WorldZ);

    private void Enter(RunState s)
    {
        if (s is RunState.Picking or RunState.Searching or RunState.Defending or RunState.Grinding && State is RunState.Weakening or RunState.Finishing)
            pilot.Resume();
        State = s;
        phaseStarted = DateTime.UtcNow;
    }

    private void Note(string msg)
    {
        Log.Insert(0, $"{DateTime.Now:HH:mm:ss} {msg}");
        if (Log.Count > 60) Log.RemoveAt(Log.Count - 1);
        Plugin.Log.Information($"[BeastmasterHelper] {msg}");
        if (config.ChatFeedback) Plugin.ChatGui.Print($"[Beastmaster Helper] {msg}");
    }
}
