using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin.Ipc;

namespace CombatPilot.Engine;

/// <summary>
/// Mit Planner presses mitigation itself. It tells us when its next planned press is due
/// ("MitPlanner.PressDueIn", seconds; float.MaxValue = none), so we leave a weave slot for it.
/// Its reactive trash presses aren't announced; the game's animation lock keeps us from pressing
/// over them.
/// </summary>
public sealed class MitBridge
{
    private readonly ICallGateSubscriber<float> pressDueIn =
        Plugin.PluginInterface.GetIpcSubscriber<float>("MitPlanner.PressDueIn");

    private readonly ICallGateSubscriber<float[]> downtime =
        Plugin.PluginInterface.GetIpcSubscriber<float[]>("MitPlanner.Downtime");
    private readonly ICallGateSubscriber<float> timelineTime =
        Plugin.PluginInterface.GetIpcSubscriber<float>("MitPlanner.TimelineTime");
    private readonly ICallGateSubscriber<uint> territory =
        Plugin.PluginInterface.GetIpcSubscriber<uint>("MitPlanner.FightTerritory");
    private readonly ICallGateSubscriber<int, float> nextMechanic =
        Plugin.PluginInterface.GetIpcSubscriber<int, float>("MitPlanner.NextMechanicIn");

    private readonly ICallGateSubscriber<float[]> upcomingHits =
        Plugin.PluginInterface.GetIpcSubscriber<float[]>("MitPlanner.UpcomingHits");
    private readonly ICallGateSubscriber<string[]> upcomingHitsV3 =
        Plugin.PluginInterface.GetIpcSubscriber<string[]>("MitPlanner.UpcomingHitsV3");
    private readonly ICallGateSubscriber<string[]> upcomingHitsV2 =
        Plugin.PluginInterface.GetIpcSubscriber<string[]>("MitPlanner.UpcomingHitsV2");

    /// <summary>
    /// Hits coming on Mit Planner's running timeline in the next 15 s, weighed by how hard they land (its hit
    /// table, from FFLogs top kills). Older Mit Planner without "MitPlanner.UpcomingHits": the next buster and
    /// raid-wide only, at an [Estimate] of half max HP raw each.
    /// </summary>
    public List<Healing.IncomingHit> UpcomingHits()
    {
        // Prefer versioned per-recipient evidence. Never promote legacy plan-only booleans to confirmation.
        try { return Healing.TimelineHitWire.Version3(upcomingHitsV3.InvokeFunc()); }
        catch (Exception) { }
        try { return Healing.TimelineHitWire.Versioned(upcomingHitsV2.InvokeFunc()); }
        catch (Exception) { }
        try { return Healing.TimelineHitWire.Legacy(upcomingHits.InvokeFunc()); }
        catch (Exception) { }
        var list = new List<Healing.IncomingHit>();
        try
        {
            var b = nextMechanic.InvokeFunc(1);
            if (b < 15) list.Add(new Healing.IncomingHit { In = b, Buster = true, Weight = 0.5 });
            var r = nextMechanic.InvokeFunc(2);
            if (r < 15) list.Add(new Healing.IncomingHit { In = r, Buster = false, Weight = 0.5 });
        }
        catch (Exception) { }
        return list;
    }

    /// <summary>Seconds until the next raidwide (or stack) on Mit Planner's running timeline; null: none / not loaded.</summary>
    public double? NextRaidwideIn()
    {
        try { var v = nextMechanic.InvokeFunc(2); return v >= float.MaxValue / 2 ? null : v; }
        catch (Exception) { return null; }
    }

    private readonly ICallGateSubscriber<float[]> plannedUses =
        Plugin.PluginInterface.GetIpcSubscriber<float[]>("MitPlanner.PlannedUses");

    /// <summary>Seconds until Mit Planner's plan next presses this action (null: not planned, or no plan running).</summary>
    public double? PlannedIn(uint actionId)
    {
        try
        {
            var a = plannedUses.InvokeFunc(); // [action id, seconds] per use
            double? soonest = null;
            for (var i = 0; i + 1 < a.Length; i += 2)
                if ((uint)a[i] == actionId && (soonest == null || a[i + 1] < soonest)) soonest = a[i + 1];
            return soonest;
        }
        catch (Exception) { return null; }
    }

    private Dalamud.Plugin.Ipc.ICallGateSubscriber<bool>? gcdClaimed;

    /// <summary>Mit Planner is pressing a planned GCD (a shield, Afflatus Rapture): the next GCD slot is its.</summary>
    public bool GcdClaimed()
    {
        try { return (gcdClaimed ??= Plugin.PluginInterface.GetIpcSubscriber<bool>("MitPlanner.GcdClaimed")).InvokeFunc(); }
        catch (Exception) { return false; } // not loaded, or older than 0.14
    }

    public float PressDueIn()
    {
        try { return pressDueIn.InvokeFunc(); }
        catch (Exception) { return float.MaxValue; }
    }

    private readonly ICallGateSubscriber<float> bossLeavesIn =
        Plugin.PluginInterface.GetIpcSubscriber<float>("BossMod.Timeline.NextDowntimeIn");
    private readonly ICallGateSubscriber<float> bossReturnsIn =
        Plugin.PluginInterface.GetIpcSubscriber<float>("BossMod.Timeline.NextDowntimeEndIn");

    /// <summary>
    /// Upcoming boss downtime, (from, until) seconds from now: BossMod Reborn's fight module when it knows of one,
    /// else Mit Planner's running timeline.
    /// </summary>
    public List<(double From, double Until)> Downtime()
    {
        var list = new List<(double, double)>();
        try
        {
            var a = downtime.InvokeFunc();
            for (var i = 0; i + 1 < a.Length; i += 2) list.Add((a[i], a[i + 1]));
        }
        catch (Exception) { }
        double leaves = float.MaxValue, returns = float.MaxValue;
        try { leaves = bossLeavesIn.InvokeFunc(); returns = bossReturnsIn.InvokeFunc(); }
        catch (Exception) { }
        // The same "is it there" test as the downtime upkeep, less an enemy that takes no damage.
        var here = Plugin.TargetManager.Target is Dalamud.Game.ClientState.Objects.Types.IBattleNpc t && GameState.IsDamageable(t) &&
                   (t.StatusFlags & Dalamud.Game.ClientState.Objects.Enums.StatusFlags.Hostile) != 0;
        return BossDowntime.Pick(leaves, returns, list, here);
    }

    /// <summary>Mit Planner's synced timeline clock, or -1 (no timeline / Mit Planner not loaded).</summary>
    public float TimelineTime()
    {
        try { return timelineTime.InvokeFunc(); }
        catch (Exception) { return -1; }
    }

    public uint FightTerritory()
    {
        try { return territory.InvokeFunc(); }
        catch (Exception) { return 0; }
    }
}

/// <summary>
/// BossMod's danger knowledge (as Rescue Helper uses it): "BossMod.Hints.IsDashSafe(from, to)" checks
/// a dash's path and landing spot against every forbidden zone BossMod knows (boss AoEs, puddles,
/// the arena edge). Not loaded / no answer = no information (treated as safe), and it's said so on
/// the Pilot tab.
/// </summary>
public sealed class DangerBridge
{
    private readonly ICallGateSubscriber<Vector3, Vector3, bool> isDashSafe =
        Plugin.PluginInterface.GetIpcSubscriber<Vector3, Vector3, bool>("BossMod.Hints.IsDashSafe");
    private readonly ICallGateSubscriber<int> zoneCount =
        Plugin.PluginInterface.GetIpcSubscriber<int>("BossMod.Hints.ForbiddenZonesCount");

    /// <summary>True: safe or unknown. False: BossMod says the dash ends (or passes) somewhere bad.</summary>
    public bool DashSafe(Vector3 from, Vector3 to, out bool known)
    {
        known = false;
        try
        {
            var ok = isDashSafe.InvokeFunc(from, to);
            known = true;
            return ok;
        }
        catch (Exception) { return true; }
    }

    public int Zones()
    {
        try { return zoneCount.InvokeFunc(); }
        catch (Exception) { return -1; }
    }

    // ---- What's coming (BossMod's hints), for casts and movement. All "unknown" when BossMod isn't loaded.
    private readonly ICallGateSubscriber<float> nextZone =
        Plugin.PluginInterface.GetIpcSubscriber<float>("BossMod.Hints.ForbiddenZonesNextActivation");
    private readonly ICallGateSubscriber<float> maxCast =
        Plugin.PluginInterface.GetIpcSubscriber<float>("BossMod.Hints.MaxCastTime");
    private readonly ICallGateSubscriber<Vector3, bool> posSafe =
        Plugin.PluginInterface.GetIpcSubscriber<Vector3, bool>("BossMod.Hints.IsPositionSafe");
    private readonly ICallGateSubscriber<float> speed =
        Plugin.PluginInterface.GetIpcSubscriber<float>("BossMod.AI.PlayerSpeed");

    /// <summary>Seconds until the next danger zone goes off (null: none or unknown).</summary>
    public double? NextZoneIn()
    {
        try { var v = nextZone.InvokeFunc(); return v > 1e6 ? null : Math.Max(0, v); }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// BossMod's leeway: how long a cast can run before you must move to be safe in time (null:
    /// unknown). [Assumption, from BossMod's source] only filled while BossMod's own movement runs;
    /// otherwise it reads "unlimited", which is reported as null too.
    /// </summary>
    public double? CastLeeway()
    {
        try { var v = maxCast.InvokeFunc(); return v > 1e6 ? null : Math.Max(0, v); }
        catch (Exception) { return null; }
    }

    private readonly ICallGateSubscriber<Vector3, float> safeFor =
        Plugin.PluginInterface.GetIpcSubscriber<Vector3, float>("BossMod.Hints.PositionSafeFor");

    /// <summary>
    /// Seconds until the zone over this spot goes off (null: none or unknown). BossMod without
    /// "PositionSafeFor" (7.5.8.39) only says when the soonest zone anywhere goes off, so that's used.
    /// </summary>
    public double? HitIn(Vector3 p)
    {
        try { var v = safeFor.InvokeFunc(p); return v > 1e6 ? null : Math.Max(0, v); }
        catch (Exception) { return NextZoneIn(); }
    }

    public bool? PositionSafe(Vector3 p)
    {
        try { return posSafe.InvokeFunc(p); }
        catch (Exception) { return null; }
    }

    public double RunSpeed()
    {
        try { var v = speed.InvokeFunc(); return v > 1 ? v : 6; }
        catch (Exception) { return 6; } // [Estimate] normal run speed, yalms per second
    }

    private DateTime runAt = DateTime.MinValue;
    private (bool? Safe, double Distance) runCache = (null, 0);

    /// <summary>
    /// Is where you stand safe from every zone BossMod knows (including ones that haven't gone off yet),
    /// and if not, how far is the nearest safe spot (rings of 16 points out to 20 y). Throttled to 4 a second.
    /// </summary>
    public (bool? Safe, double Distance) SafeHere(Vector3 me)
    {
        if ((DateTime.UtcNow - runAt).TotalSeconds < 0.25) return runCache;
        runAt = DateTime.UtcNow;
        var here = PositionSafe(me);
        if (here != false) return runCache = (here, 0);
        foreach (var r in new[] { 1.5, 3, 5, 8, 12, 16, 20 })
            for (var i = 0; i < 16; i++)
            {
                var a = i * Math.PI / 8;
                var p = new Vector3(me.X + (float)(r * Math.Sin(a)), me.Y, me.Z + (float)(r * Math.Cos(a)));
                if (PositionSafe(p) == true) return runCache = (false, r);
            }
        return runCache = (false, 99);
    }
}

/// <summary>
/// RotationSolver Reborn: turned off when Combat Pilot flies a job, back on when you switch to a
/// job Combat Pilot doesn't fly (if allowed). [Assumption] RSR's "/rotation off" and
/// "/rotation auto" commands; unverified in game.
/// </summary>
public sealed class RsrBridge
{
    public bool WeTurnedItOff { get; private set; }

    public static bool Loaded => Find() is { IsLoaded: true };

    private static Dalamud.Plugin.IExposedPlugin? Find() =>
        Plugin.PluginInterface.InstalledPlugins.FirstOrDefault(p =>
            p.InternalName.StartsWith("RotationSolver", StringComparison.OrdinalIgnoreCase));

    // ---- Unloading RSR while Live (Dalamud's /xldisableplugintemp: until re-enabled or the game
    // restarts; your saved plugin list is untouched, so Settings Sync doesn't carry it to other PCs).
    private string? unloadedName;
    private DateTime lastUnload = DateTime.MinValue, reloadedAt = DateTime.MinValue;
    private bool autoAfterReload;
    public bool WeUnloaded => unloadedName != null;
    public int TimesUnloaded { get; private set; }

    /// <summary>Unload RSR if it's loaded (checked every frame while Live; at most every 5 s).</summary>
    public void KeepUnloaded()
    {
        if (Find() is not { IsLoaded: true } p || (DateTime.UtcNow - lastUnload).TotalSeconds < 5) return;
        lastUnload = DateTime.UtcNow;
        TimesUnloaded++;
        unloadedName = p.InternalName;
        autoAfterReload = false;
        Plugin.CommandManager.ProcessCommand($"/xldisableplugintemp \"{p.InternalName}\"");
        Plugin.Log.Information($"[Pilot] RotationSolver unloaded while Live ({p.InternalName})");
    }

    /// <summary>Load RSR again if we unloaded it; autoOn: then start its rotation (hand back).</summary>
    public void Reload(bool autoOn = false)
    {
        autoOn = false; // seen live: "/rotation auto" after reloading made RSR pick a target and attack
        if (unloadedName == null) return;
        Plugin.CommandManager.ProcessCommand($"/xlenableplugintemp \"{unloadedName}\"");
        Plugin.Log.Information($"[Pilot] RotationSolver loaded again ({unloadedName})");
        unloadedName = null;
        reloadedAt = DateTime.UtcNow;
        autoAfterReload = autoOn;
    }

    /// <summary>Kept for the frame loop; RSR is never started by Combat Pilot (it comes back loaded and off).</summary>
    public void Tick() { }

    public void TurnOff()
    {
        if (!Loaded) return;
        Plugin.CommandManager.ProcessCommand("/rotation off");
        WeTurnedItOff = true;
    }

    private Dalamud.Plugin.Ipc.ICallGateSubscriber<bool>? active;
    private DateTime lastForcedOff = DateTime.MinValue;
    public int TimesForcedOff { get; private set; }

    /// <summary>RSR's own "is the rotation running" (IPC RotationSolverReborn.AutorotationActive). Null if unknown.</summary>
    public bool? Active()
    {
        if (!Loaded) return false;
        try
        {
            active ??= Plugin.PluginInterface.GetIpcSubscriber<bool>("RotationSolverReborn.AutorotationActive");
            return active.InvokeFunc();
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// While Combat Pilot flies Live: RSR switches itself back on (start on countdown, auto-on when
    /// attacked, ...). Checked every frame; turned off again at once (at most twice a second).
    /// </summary>
    public void KeepOff()
    {
        if (!Loaded || Active() != true || (DateTime.UtcNow - lastForcedOff).TotalSeconds < 0.5) return;
        lastForcedOff = DateTime.UtcNow;
        TimesForcedOff++;
        Plugin.CommandManager.ProcessCommand("/rotation off");
        WeTurnedItOff = true;
        Plugin.Log.Debug("[Pilot] RSR switched itself on: turned it off again");
    }

    /// <summary>Leaving Live after only turning RSR off: leave it off (you start it yourself).</summary>
    public void HandBack() => WeTurnedItOff = false;
}
