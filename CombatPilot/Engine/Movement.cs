using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using CombatPilot.Jobs;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace CombatPilot.Engine;

/// <summary>
/// BossMod's AI, read over IPC: where its AI wants you to go (towers, stacks, dodges) and whether a
/// spot is safe. With BossMod's AI set to handle mechanics only (no follow distance), any
/// destination it has is a mechanic, and mechanics come first.
/// </summary>
public sealed class BossModAi
{
    private readonly ICallGateSubscriber<bool> isNavigating = Plugin.PluginInterface.GetIpcSubscriber<bool>("BossMod.AI.IsNavigating");
    private readonly ICallGateSubscriber<Vector3?> naviTarget = Plugin.PluginInterface.GetIpcSubscriber<Vector3?>("BossMod.AI.NaviTargetPos");
    private readonly ICallGateSubscriber<Vector3, bool> isPositionSafe = Plugin.PluginInterface.GetIpcSubscriber<Vector3, bool>("BossMod.Hints.IsPositionSafe");
    private readonly ICallGateSubscriber<float> specialModeIn = Plugin.PluginInterface.GetIpcSubscriber<float>("BossMod.Hints.SpecialModeIn");

    public bool Loaded { get; private set; }

    // ---- Feeding BossMod's AI (0.28.0). With Combat Pilot Live, RSR is unloaded, so BossMod's AI (which
    // AutoDuty drives) no longer gets RSR's positional and parked you wherever: 20 of 43 boss positionals
    // missed in Mistwake. Combat Pilot sets the AI's positional and its margin from danger zones instead,
    // as temporary settings that are never saved; your own values come back when it stops (ClearTransient).
    private readonly ICallGateSubscriber<List<string>, List<string>> setTransient =
        Plugin.PluginInterface.GetIpcSubscriber<List<string>, List<string>>("BossMod.Configuration.SetTransient");
    private readonly ICallGateSubscriber<int> clearTransient = Plugin.PluginInterface.GetIpcSubscriber<int>("BossMod.Configuration.ClearTransient");
    private string? sentPositional;
    private float? sentMargin;
    private bool? sentForbid;
    private DateTime feedRetryAt = DateTime.MinValue;
    public string FeedStatus { get; private set; } = "";

    /// <summary>"Any", "Flank" or "Rear": where BossMod's AI should stand you for the next GCD.</summary>
    public void FeedPositional(string positional)
    {
        if (positional == sentPositional) return;
        if (Set("AIConfig", "DesiredPositional", positional)) sentPositional = positional;
    }

    /// <summary>Extra distance BossMod's AI keeps from danger zones (the owner: 0.5 y).</summary>
    public void FeedMargin(float yalms)
    {
        if (sentMargin == yalms) return;
        if (Set("AIConfig", "PreferredDistance", yalms.ToString(System.Globalization.CultureInfo.CurrentCulture))) sentMargin = yalms;
    }

    /// <summary>Hold BossMod's AI movement while Combat Pilot walks you to the pack (never left on: see Restore).</summary>
    public void FeedForbidMovement(bool on)
    {
        if (sentForbid == on || (!on && sentForbid == null)) return;
        if (Set("AIConfig", "ForbidMovement", on ? "true" : "false")) sentForbid = on;
    }

    /// <summary>Give BossMod back your own settings.</summary>
    public void Restore()
    {
        if (sentPositional == null && sentMargin == null && sentForbid == null) return;
        try { clearTransient.InvokeFunc(); } catch (Exception) { }
        sentPositional = null; sentMargin = null; sentForbid = null;
        FeedStatus = "";
    }

    private bool Set(params string[] args)
    {
        if (DateTime.UtcNow < feedRetryAt) return false;
        try
        {
            var result = setTransient.InvokeFunc(args.ToList());
            if (result.Count == 0) { FeedStatus = $"BossMod {args[1]} = {args[2]}"; return true; }
            FeedStatus = $"BossMod refused {args[1]} = {args[2]}: {string.Join("; ", result)}";
            Plugin.Log.Warning($"[Pilot] {FeedStatus}");
            return false;
        }
        catch (Exception ex)
        {
            // Not loaded, or an older BossMod without the IPC: try again in 30 s.
            feedRetryAt = DateTime.UtcNow.AddSeconds(30);
            FeedStatus = $"BossMod settings IPC unavailable ({ex.GetType().Name})";
            return false;
        }
    }

    /// <summary>BossMod's AI has somewhere it wants you to be (a mechanic).</summary>
    public Vector3? MechanicSpot()
    {
        try
        {
            Loaded = true;
            return isNavigating.InvokeFunc() ? naviTarget.InvokeFunc() : null;
        }
        catch (Exception) { Loaded = false; return null; }
    }

    /// <summary>True: safe, or no information.</summary>
    public bool Safe(Vector3 spot)
    {
        try { return isPositionSafe.InvokeFunc(spot); }
        catch (Exception) { return true; }
    }

    /// <summary>Seconds until a special mechanic (pyretic, misdirection...); MaxValue if none.</summary>
    public float SpecialIn()
    {
        try { return specialModeIn.InvokeFunc(); }
        catch (Exception) { return float.MaxValue; }
    }
}

/// <summary>
/// Auto-move: picks where to stand and walks you there with vnavmesh. Priorities:
/// 1. BossMod's AI mechanic (tower, stack, dodge): it moves you, Combat Pilot steps aside.
/// 2. Safety: every spot needs floor, a BossMod-safe spot and a safe path; never chosen otherwise.
/// 3. Positional within the next 3 GCDs (melee): middle of the zone on your radius, cutting inside
///    the ring (at most halfway to its centre) only when walking around wouldn't make it in time.
/// 4. Your rules for the job: within X of the anchor (party member by role or name, or none for
///    tanks), within Y of the target; or, when an AoE around you would do 15%+ more than single
///    target (time to live and the walk counted), within Z of the pack's centre.
/// Hands back when you move yourself (1.5 s) and holds still while you cast.
/// </summary>
public sealed class Mover
{
    private readonly ICallGateSubscriber<bool> getAlignCamera = Plugin.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Path.GetAlignCamera");
    private readonly ICallGateSubscriber<bool, object> setAlignCamera = Plugin.PluginInterface.GetIpcSubscriber<bool, object>("vnavmesh.Path.SetAlignCamera");
    /// <summary>vnavmesh's own "align camera to movement" before we turned it off (null: we didn't).</summary>
    private bool? savedAlignCamera;

    /// <summary>
    /// vnavmesh can swing the camera toward wherever it walks; with Combat Pilot turning you back to
    /// the target before each press, the camera whipped back and forth. Off while we auto-move;
    /// your setting comes back when Combat Pilot stops moving you.
    /// </summary>
    private void CameraStill()
    {
        if (savedAlignCamera != null) return;
        try
        {
            var was = getAlignCamera.InvokeFunc();
            if (was) setAlignCamera.InvokeAction(false);
            savedAlignCamera = was;
        }
        catch (Exception) { }
    }

    public void RestoreCamera()
    {
        if (savedAlignCamera is not { } was) return;
        try { if (was) setAlignCamera.InvokeAction(true); } catch (Exception) { }
        savedAlignCamera = null;
    }

    private readonly ICallGateSubscriber<Vector3, bool, float, bool> moveCloseTo =
        Plugin.PluginInterface.GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo");
    private readonly ICallGateSubscriber<object> stop = Plugin.PluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop");
    private readonly ICallGateSubscriber<bool> pathRunning = Plugin.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
    public readonly BossModAi Bmr = new();

    public bool Moving { get; private set; }
    public string Status { get; private set; } = "";
    /// <summary>Why it chose the spot it did (for the Pilot tab).</summary>
    public string Reason { get; private set; } = "";

    private DateTime startedAt, nextThink = DateTime.MinValue, holdUntil = DateTime.MinValue;

    /// <summary>Stop for an action and stay put a moment (weaves, auto-attacks), instead of walking off facing away.</summary>
    public void PauseForAction(string what)
    {
        // Getting out of an AoE comes first: actions go out on the move (0.28.0; the owner: it put damage
        // ahead of dodging, and stopped at the edge of AoEs).
        if (Escaping) return;
        if (Moving) Halt("stopped to use " + what);
        // Long enough for the action to go out, short enough to walk in the weave window: a 1 s hold
        // with a GCD and two weaves every 2.5 s never ended, so rear positionals were missed.
        holdUntil = DateTime.UtcNow.AddSeconds(0.35);
    }
    private Vector3 dest, lastPos;
    private DateTime lastPosAt = DateTime.MinValue, youMovedAt;
    private bool youMoved;

    public static void Defaults(MoveRules r, uint role)
    {
        // ClassJob.Role: 1 tank, 2 melee, 3 ranged (physical and casters), 4 healer.
        r.Anchor = role == 1 ? AnchorKind.Target : AnchorKind.Role;
        r.AnchorRole = AnchorRole.Tank;
        r.AnchorRange = role == 1 ? 0 : 20;
        r.TargetRange = role is 1 or 2 ? 3 : 25;
        r.PackRange = 0;
        r.AoeGain = 0.15f;
        r.Initialized = true;
    }

    /// <summary>Whether you're walking yourself (it hands back for 1.5 s).</summary>
    private void WatchYou(IGameObject me, DateTime now)
    {
        if (!Moving && (now - lastPosAt).TotalSeconds < 0.5 && Vector3.Distance(me.Position, lastPos) > 0.3f) { youMoved = true; youMovedAt = now; }
        if (youMoved && (now - youMovedAt).TotalSeconds > 1.5) youMoved = false;
        lastPos = me.Position;
        lastPosAt = now;
    }

    private const int NpcPartyMember = 9; // BattleNpcSubKind.NpcPartyMember (Trust / Duty Support)

    /// <summary>
    /// Who to follow: the party member you're targeting, else the one named in Settings, else the tank.
    /// Null when that's you, or there's nobody (a tank with nobody named or targeted leads).
    /// </summary>
    private static IBattleChara? Leader(IGameObject me, string name)
    {
        var party = new List<IBattleChara>();
        foreach (var p in Plugin.PartyList)
            if (p.GameObject is IBattleChara c && c.GameObjectId != me.GameObjectId) party.Add(c);
        // Trust and Duty Support NPCs aren't in the party list.
        if (Plugin.PartyList.Length <= 1)
            foreach (var o in Plugin.ObjectTable)
                if (o is IBattleNpc n && (int)n.BattleNpcKind == NpcPartyMember) party.Add(n);
        party.RemoveAll(c => c.IsDead || c.CurrentHp == 0);
        var target = Plugin.TargetManager.Target;
        if (target != null && party.FirstOrDefault(c => c.GameObjectId == target.GameObjectId) is { } picked) return picked;
        if (name.Length > 0 && party.FirstOrDefault(c => c.Name.TextValue.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } named) return named;
        if (me is IBattleChara self && self.ClassJob.ValueNullable?.Role == 1) return null;
        return party.FirstOrDefault(c => c.ClassJob.ValueNullable?.Role == 1);
    }

    private bool following;

    /// <summary>
    /// Follow (its own toggle, apart from auto-move): in a duty, walk after the leader between packs, when
    /// you have no enemy to work on, or when they're far off. True while it's in charge of your movement;
    /// false leaves it to auto-move (the fight in front of you).
    /// </summary>
    public bool Follow(IGameObject me, bool inCombat, DangerBridge danger, string name, float range)
    {
        var now = DateTime.UtcNow;
        var leader = Leader(me, name);
        if (leader == null) { StopFollow(); return false; }
        var dist = Vector3.Distance(Flat(me.Position), Flat(leader.Position));
        var enemy = Plugin.TargetManager.Target is IBattleNpc { IsDead: false, IsTargetable: true } n &&
                    (n.StatusFlags & Dalamud.Game.ClientState.Objects.Enums.StatusFlags.Hostile) != 0 &&
                    Vector3.Distance(Flat(me.Position), Flat(n.Position)) - n.HitboxRadius <= 25;
        // Fighting something in reach, with the leader around: that's auto-move's job.
        if (inCombat && enemy && dist <= 30) { StopFollow(); return false; }

        if (!following) Halt(""); // drop auto-move's walk
        following = true;
        WatchYou(me, now);
        var hereSafe = SafeWithMargin(me.Position, 0);
        if (!hereSafe) { StopFollow(); return false; } // auto-move steps out of the AoE, if it's on
        var bmrSpot = Bmr.MechanicSpot();
        if (bmrSpot is { } m && Vector3.Distance(Flat(m), Flat(leader.Position)) > 5) { Halt("follow: BossMod is handling a mechanic"); return true; }
        if (Bmr.SpecialIn() < 3) { Halt("follow: special mechanic coming, holding"); return true; }
        if (youMoved) { Halt("follow: you're moving"); return true; }
        if (Plugin.ObjectTable.LocalPlayer?.IsCasting == true) return true;
        if (now < nextThink || now < holdUntil) return true;
        nextThink = now.AddMilliseconds(250);

        if (dist <= range || (!Moving && dist <= range + 2)) { Halt($"following {leader.Name.TextValue}"); return true; }
        // Someone else is already walking you (AutoDuty): leave it to them.
        if (!Moving && bmrSpot == null && PathRunning()) { Status = "follow: another plugin is moving you"; return true; }
        if (!Bmr.Safe(leader.Position) || (danger.Zones() > 0 && !danger.DashSafe(me.Position, leader.Position, out var known) && known))
        { Halt("follow: the way is in an AoE, waiting"); return true; }
        bmrFollowing = bmrSpot != null;
        if (Moving && (now - startedAt).TotalSeconds > 3) { Moving = false; dest = default; } // ask for a fresh path
        Go(leader.Position, $"following {leader.Name.TextValue}", now, Math.Max(0.3f, range - 0.5f));
        return true;
    }

    public void StopFollow()
    {
        if (!following) return;
        following = false;
        Halt("");
    }

    private bool PathRunning()
    {
        try { return pathRunning.InvokeFunc(); } catch (Exception) { return false; }
    }

    /// <summary>
    /// The game's own "can this be attacked", asked about the target you have now: the last read of the
    /// fight can be a GCD old, and you may have clicked a friendly since.
    /// </summary>
    private static unsafe bool Friendly(IGameObject? target, uint starterId) =>
        target != null && !ActionManager.CanUseActionOnTarget(starterId,
            (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)target.Address);

    public void Update(IGameObject me, JobBinding job, GameState? g, Decision? plan, MoveRules rules, DangerBridge danger, bool allowed)
    {
        var now = DateTime.UtcNow;
        WatchYou(me, now);

        if (!allowed) RestoreCamera();
        if (!allowed || g == null || !g.HasTarget) { Halt(allowed ? "" : Status == "" ? "" : "off"); return; }
        var target = Plugin.TargetManager.Target;
        // Auto-move never walks to a friendly (Follow is the toggle for that).
        if (Friendly(target, g.StarterId)) { Halt("target can't be attacked"); return; }
        var hereSafe = SafeWithMargin(me.Position, 0);
        // BossMod's AI with somewhere to go: a mechanic, unless it's only following your target (AutoDuty
        // keeps the AI following; it was treated as a mechanic, so auto-move never ran in dungeons).
        var bmrSpot = Bmr.MechanicSpot();
        bmrFollowing = bmrSpot is { } bs && hereSafe && target != null && Bmr.SpecialIn() >= 3 &&
                       Vector3.Distance(Flat(bs), Flat(target.Position)) - target.HitboxRadius <= 4f;
        if (bmrSpot is { } m && !bmrFollowing) { Halt("BossMod is handling a mechanic"); Reason = $"mechanic at {Vector3.Distance(me.Position, m):0.0}y"; return; }
        if (Bmr.SpecialIn() < 3) { Halt("special mechanic coming: holding"); return; }
        // (Movement while BossMod's AI is following is the AI's, not yours.)
        if (youMoved && hereSafe && bmrSpot == null) { Halt("you're moving: not taking over"); return; }
        if (Plugin.ObjectTable.LocalPlayer?.IsCasting == true && hereSafe) return; // never cut a cast (unless it's standing in an AoE)
        if (now < nextThink || (now < holdUntil && hereSafe)) return;
        nextThink = now.AddMilliseconds(250);

        if (target == null) { Halt(""); return; }
        // Standing in an AoE with nothing else moving you: step out (nearest safe spot, 0.5 y margin).
        if (!hereSafe && bmrSpot == null)
        {
            var esc = Escape(me, target, rules);
            if (esc != null) { Escaping = true; Go(esc.Value, "out of an AoE", now); return; }
            Halt("standing in an AoE: no safe spot found");
            return;
        }
        if (Escaping && hereSafe && Moving && Vector3.Distance(Flat(dest), Flat(me.Position)) > 0.5f) return; // finish the step out
        Escaping = false;
        var pick = Choose(me, target, job, g, plan, rules, danger, out var reason);
        // With BossMod's AI following (AutoDuty), only the pack walk is ours; positionals are BossMod's (fed).
        if (bmrFollowing && pick != null && !reason.StartsWith("pack")) { Halt("BossMod is moving you (positional fed)"); return; }
        Reason = reason;
        if (pick == null) { Halt(reason); return; }
        // Close enough: for a positional, when you're well inside the zone (by angle, not distance:
        // 1 y off at a dummy's edge is 30° and can be the wrong side); otherwise within 1.2 y.
        var forPositional = reason.EndsWith("for the positional");
        var inPlace = forPositional
            ? Positionals.SafeSideOf(me.Position, target) == reason.Split(' ')[0] || Vector3.Distance(Flat(pick.Value), Flat(me.Position)) < 0.4f
            : Vector3.Distance(Flat(pick.Value), Flat(me.Position)) < 0.5f;
        if (inPlace) { Halt($"in place ({reason})"); return; }
        if (Moving && (now - startedAt).TotalSeconds > 4) { Halt("gave up (4 s)"); return; }
        Go(pick.Value, reason, now);
    }

    public bool Escaping { get; private set; }
    private bool bmrFollowing;

    private void Go(Vector3 spot, string reason, DateTime now, float stopWithin = 0.3f)
    {
        if (Moving && Vector3.Distance(spot, dest) <= 1f) return;
        try
        {
            CameraStill();
            // BossMod's AI would pull you back to its follow spot: hold it for this walk only.
            if (bmrFollowing) Bmr.FeedForbidMovement(true);
            if (moveCloseTo.InvokeFunc(spot, false, stopWithin))
            {
                if (!Moving) startedAt = now;
                Moving = true;
                dest = spot;
                Status = $"moving: {reason}";
            }
            else Halt("vnavmesh refused the move");
        }
        catch (Exception) { Halt("vnavmesh not loaded"); }
    }

    /// <summary>Safe by BossMod at the spot and at 8 points this far around it (the owner: 0.5 y past an AoE's edge).</summary>
    public bool SafeWithMargin(Vector3 p, float margin)
    {
        if (!Bmr.Safe(p)) return false;
        if (margin <= 0) return true;
        foreach (var q in Ring(p, margin, margin, 8)) if (!Bmr.Safe(q)) return false;
        return true;
    }

    /// <summary>Nearest spot that's safe with the margin and has floor; one in reach of the target preferred.</summary>
    private Vector3? Escape(IGameObject me, IGameObject target, MoveRules r)
    {
        Vector3? best = null, bestInReach = null;
        foreach (var rad in new[] { 1f, 2f, 3f, 4.5f, 6f, 8f })
        {
            foreach (var p in Ring(me.Position, rad, rad, 16))
            {
                if (!GameState.FloorAt(p, me.Position.Y) || !SafeWithMargin(p, 0.5f)) continue;
                best ??= p;
                if (bestInReach == null && Vector3.Distance(Flat(p), Flat(target.Position)) - target.HitboxRadius <= Math.Max(3f, r.TargetRange)) bestInReach = p;
            }
            if (bestInReach != null) return bestInReach;
            if (best != null && rad >= 3f) return best;
        }
        return best;
    }

    /// <summary>The best safe spot under the rules, or null (stay).</summary>
    private Vector3? Choose(IGameObject me, IGameObject target, JobBinding job, GameState g, Decision? plan, MoveRules r,
        DangerBridge danger, out string reason)
    {
        var anchor = Anchor(me, target, r);
        var tr = target.HitboxRadius;

        // Positional within the next two GCDs.
        string? need = null;
        var needIn = 0.0; // seconds until the positional GCD goes out
        if (plan != null && g.Position is { Omni: false } pos && !HasStatus(job.Def.TrueNorthStatus))
        {
            var gcds = 0;
            var t = g.GcdRemaining;
            foreach (var name in plan.Path)
            {
                if (!job.ByName.TryGetValue(name, out var a) || !a.IsGcd) continue;
                if (a.Def.Positional != null) { need = a.Def.Positional; needIn = t; break; }
                t += a.GcdTimeAt(g.GcdLength);
                // Mudra sequences (Raiton, Ten Chi Jin) don't count: they're short and auto-move holds
                // during them, so the finisher after one still needs the walk started now.
                if (a.Def.Sequence != null) continue;
                if (++gcds >= 3) break; // start walking up to 3 GCDs early (arrivals were cutting it close)
            }
            // Already well inside that zone (not just over its edge): stay.
            if (need != null && pos.SafeSide == need) need = null;
        }

        bool Ok(Vector3 p) => GameState.FloorAt(p, me.Position.Y) && SafeWithMargin(p, 0.5f) &&
                              !(danger.Zones() > 0 && !danger.DashSafe(me.Position, p, out var k) && k);
        bool Rules(Vector3 p, double targetRange) =>
            Vector3.Distance(Flat(p), Flat(target.Position)) - tr <= targetRange &&
            (anchor == null || r.AnchorRange <= 0 || Vector3.Distance(Flat(p), Flat(anchor.Position)) <= r.AnchorRange);

        var melee = r.TargetRange <= 3.5f;
        // Ring to ring (yours and the target's), the same measure as the log and the game's range.
        var mr = me.HitboxRadius;
        var d = Vector3.Distance(Flat(me.Position), Flat(target.Position)) - mr;
        var fromRing = d - tr;                          // + outside the ring, - inside it
        var innerR = Math.Max(0.3f, tr * (1 - r.InnerShare)); // closest to the centre we ever stand
        var restR = Math.Clamp(d, tr + r.RestNear, tr + r.RestFar);

        // 0. Pack mode (0.28.0, the owner): 2+ enemies fighting and the next GCD is an AoE around you. Positionals
        // and the spacing from your target don't matter; stand at the safe spot closest to the pack's centre
        // that reaches the most of them. Instant-cast jobs move for any enemy more; casters only when it
        // beats the walk (they can't cast on the move).
        var nextGcd = plan?.Path.Select(n => job.ByName.GetValueOrDefault(n)).FirstOrDefault(a => a != null && a.IsGcd);
        if (g.Enemies.Count >= 2 && nextGcd is { IsAoe: true, Shape: Shape.CircleSelf })
        {
            var centre = new Vector3(g.Enemies.Average(e => e.Position.X), me.Position.Y, g.Enemies.Average(e => e.Position.Z));
            int Hits(Vector3 p) => g.Enemies.Count(e => Vector3.Distance(Flat(e.Position), Flat(p)) - e.Hitbox <= nextGcd.Radius);
            var hereHits = Hits(me.Position);
            var hereOff = Vector3.Distance(Flat(me.Position), Flat(centre));
            var spots = Ring(centre, 1f, 1f, 8).Concat(Ring(centre, 2f, 2f, 8)).Concat(Ring(centre, 3f, 3f, 8)).Prepend(centre)
                .Where(Ok).Select(p => (P: p, H: Hits(p), Off: Vector3.Distance(Flat(p), Flat(centre))))
                .OrderByDescending(x => x.H).ThenBy(x => x.Off).ThenBy(x => Vector3.Distance(Flat(x.P), Flat(me.Position))).ToList();
            if (spots.Count == 0) { reason = "pack: no safe spot"; return null; }
            var b = spots[0];
            var caster = !job.Def.CastsWhileMoving && job.Actions.Any(a => a.IsGcd && a.Def.CastTime > 0);
            var worth = caster
                ? b.H > hereHits && (b.H - hereHits) * nextGcd.Potency * (1 - nextGcd.Falloff) >
                  Vector3.Distance(Flat(b.P), Flat(me.Position)) / Positionals.RunSpeed / Math.Max(1, g.GcdLength) * nextGcd.Potency * (1 + r.AoeGain)
                : b.H > hereHits || (b.H == hereHits && hereOff - b.Off > 1.5f);
            if (!worth) { reason = $"pack: in place ({hereHits}/{g.Enemies.Count} in reach)"; return null; }
            reason = $"pack centre for {nextGcd.Name} ({hereHits} -> {b.H} of {g.Enemies.Count})";
            return b.P;
        }

        // 1. Positional spot: the middle of the zone on your current radius (kept within the resting
        // range); cutting inside the ring only when walking around wouldn't make it in time.
        if (need != null && g.Position is { } pi)
        {
            var facing = new Vector3((float)Math.Sin(target.Rotation), 0, (float)Math.Cos(target.Rotation));
            var right = new Vector3(facing.Z, 0, -facing.X);
            var dir = need == "rear" ? -facing
                : Vector3.Dot(me.Position - target.Position, right) >= 0 ? right : -right;
            Vector3 At(float radius) => target.Position + dir * (radius + mr);
            double Eta(Vector3 p) => Vector3.Distance(Flat(p), Flat(me.Position)) / Positionals.RunSpeed + 0.35;
            var spot = At(restR);
            var cut = false;
            if (Eta(spot) > needIn)
            {
                // Try closer radii, down to the inner limit, for the first that makes it.
                foreach (var rad in new[] { tr + 0.3f, tr, tr - (tr - innerR) / 2, innerR })
                {
                    if (rad < innerR - 0.01f || rad >= restR) continue;
                    var p2 = At(rad);
                    if (Eta(p2) <= needIn && Ok(p2)) { spot = p2; cut = true; break; }
                }
            }
            if (Ok(spot)) { reason = $"{need} for the positional" + (cut ? " (cutting in)" : ""); return spot; }
        }

        // 2. AoE around me: worth walking to the pack?
        var aoe = job.Actions.Where(a => a.IsGcd && a.Shape == Shape.CircleSelf && a.Potency > 0).OrderByDescending(a => a.Potency).FirstOrDefault();
        var st = job.Actions.Where(a => a.IsGcd && !a.IsAoe && a.Potency > 0 && !a.Def.Ranged).Select(a => Math.Max(a.Potency, a.ComboPotency)).DefaultIfEmpty(0).Max();
        if (aoe != null && g.Enemies.Count >= 2 && st > 0)
        {
            var center = new Vector3(g.Enemies.Average(e => e.Position.X), target.Position.Y, g.Enemies.Average(e => e.Position.Z));
            var z = r.PackRange > 0 ? r.PackRange : Math.Max(1, aoe.Radius - 1);
            Vector3? best = null;
            var bestGain = 0.0;
            foreach (var p in Ring(center, 0, (float)z, 8).Prepend(center))
            {
                if (!Rules(p, Math.Max(r.TargetRange, z + 30)) || !Ok(p)) continue; // pack spot may be far from the target's ring
                var eta = Vector3.Distance(Flat(p), Flat(me.Position)) / Positionals.RunSpeed;
                var hits = g.Enemies.Count(e => Vector3.Distance(Flat(e.Position), Flat(p)) - e.Hitbox <= aoe.Radius && e.Ttk > eta + g.GcdLength);
                var aoeValue = aoe.Potency * (1 + (hits - 1) * (1 - aoe.Falloff));
                // The walk costs GCDs for casters (no casting on the move), little for instant jobs.
                var walkCost = (job.Def.CastsWhileMoving ? 0.1 : 1.0) * st * eta / Math.Max(1, g.GcdLength);
                var gain = (aoeValue - walkCost) / st - 1;
                if (gain > bestGain) { bestGain = gain; best = p; }
            }
            if (best != null && bestGain >= r.AoeGain) { reason = $"pack for {aoe.Name} (+{bestGain:P0})"; return best; }
        }

        // 3. Rules. Melee: anywhere from the inner limit to the far edge of the resting range is fine
        // (no fidgeting); deep inside the ring, ease back out to the resting range between GCDs.
        if (melee)
        {
            var anchorOk = anchor == null || r.AnchorRange <= 0 || Vector3.Distance(Flat(me.Position), Flat(anchor.Position)) <= r.AnchorRange;
            var tooDeep = d < innerR - 0.05f;
            var drifting = fromRing < r.RestNear - 0.5f && g.GcdRemaining > 0.8; // well inside: step out between GCDs
            if (anchorOk && !tooDeep && !drifting && fromRing <= r.RestFar + 0.3f) { reason = "in range"; return null; }
        }
        else if (fromRing > 3 && ReturnDash.StepIn(job, g))
        {
            // A caster with a melee combo ready: into reach for it, if a spot there is safe.
            var near = tr + mr + (r.RestNear + r.RestFar) / 2;
            var spot = Ring(target.Position, near, near, 16).Where(p => Rules(p, 3) && Ok(p))
                .OrderBy(p => Vector3.Distance(Flat(p), Flat(me.Position))).Select(p => (Vector3?)p).FirstOrDefault();
            if (spot != null) { reason = "in reach for the melee combo"; return spot; }
            if (Rules(me.Position, r.TargetRange)) { reason = "in range (no safe spot in melee reach)"; return null; }
        }
        else if (Rules(me.Position, r.TargetRange)) { reason = "in range"; return null; }
        var stand = melee ? (r.RestNear + r.RestFar) / 2 : Math.Max(0.5f, Math.Min(r.TargetRange - 0.5f, r.TargetRange * 0.8f));
        var ringR = melee ? StandSpot.Radius(tr, stand, mr, r.TargetRange) : tr + stand;
        var found = StandSpot.Pick(Ring(target.Position, ringR, ringR, 16), me.Position,
            p => Vector3.Distance(Flat(p), Flat(target.Position)) - tr <= r.TargetRange,
            p => anchor == null || r.AnchorRange <= 0 || Vector3.Distance(Flat(p), Flat(anchor.Position)) <= r.AnchorRange,
            p => GameState.FloorAt(p, me.Position.Y) && SafeWithMargin(p, 0.5f),
            p => !(danger.Zones() > 0 && !danger.DashSafe(me.Position, p, out var k) && k));
        if (found.Spot == null) { reason = $"no safe spot meets the rules ({found.Why})"; return null; }
        // The anchor is too far to satisfy and you're already on the target: stay, don't fidget.
        if (found.LeftAnchor && (melee
                ? d >= innerR - 0.05f && !(fromRing < r.RestNear - 0.5f && g.GcdRemaining > 0.8) && fromRing <= r.RestFar + 0.3f
                : d - tr <= r.TargetRange)) { reason = "in range (the anchor is too far to keep to)"; return null; }
        reason = anchor != null && r.AnchorRange > 0 && !found.LeftAnchor
            ? $"within {r.TargetRange:0}y of target and {r.AnchorRange:0}y of {anchor.Name}"
            : $"within {r.TargetRange:0}y of target{(found.LeftAnchor ? " (too far from the anchor to keep to it)" : "")}";
        return found.Spot;
    }

    private static IGameObject? Anchor(IGameObject me, IGameObject target, MoveRules r)
    {
        if (r.Anchor == AnchorKind.Target) return null;
        foreach (var m in Plugin.PartyList)
        {
            // A dead anchor isn't one to stay near.
            if (m.GameObject is not { } o || o.GameObjectId == me.GameObjectId || m.CurrentHP == 0) continue;
            if (r.Anchor == AnchorKind.Name && m.Name.TextValue.Equals(r.AnchorName, StringComparison.OrdinalIgnoreCase)) return o;
            if (r.Anchor == AnchorKind.Role && (m.ClassJob.ValueNullable?.Role ?? 0) == r.AnchorRole switch
                { AnchorRole.Tank => 1, AnchorRole.Melee => 2, AnchorRole.Ranged => 3, _ => 4 })
                return o;
        }
        return null;
    }

    private static IEnumerable<Vector3> Ring(Vector3 c, float rMin, float rMax, int n)
    {
        foreach (var rr in rMin == rMax ? new[] { rMax } : new[] { (rMin + rMax) / 2, rMax })
            for (var i = 0; i < n; i++)
            {
                var a = Math.PI * 2 * i / n;
                yield return new Vector3(c.X + rr * (float)Math.Sin(a), c.Y, c.Z + rr * (float)Math.Cos(a));
            }
    }

    private static bool HasStatus(string name) =>
        name.Length > 0 && Plugin.ObjectTable.LocalPlayer?.StatusList.Any(s => StatusNames.Of(s.StatusId) == name) == true;

    private static Vector3 Flat(Vector3 v) => new(v.X, 0, v.Z);

    public void Halt(string why)
    {
        Escaping = false;
        Bmr.FeedForbidMovement(false);
        var was = Moving;
        if (Moving) { try { stop.InvokeAction(); } catch (Exception) { } }
        Moving = false;
        // Walking leaves you facing the way you went: turn back to the target.
        if (was) Facing.Face(Plugin.TargetManager.Target);
        Status = why;
    }
}
