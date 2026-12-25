using System;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Framework;

namespace BeastmasterHelper;

public enum TravelState { Idle, Teleporting, WaitingForMesh, Mounting, Traveling, Arrived, Failed }

/// <summary>
/// Getting to a spot: teleport to the nearest attuned aetheryte (another zone, or when that's faster), wait for
/// vnavmesh, mount, then fly or ride there. Adapted from Map Click Nav's Navigator (itself modelled on
/// CBT/Automaton by Puni.sh, BSD-3-Clause: Tasks/CommonTasks.cs MoveTo/TeleportTo).
/// </summary>
public sealed unsafe class Travel : IDisposable
{
    private const uint MountRoulette = 9;   // GeneralAction
    private const uint Dismount = 23;       // GeneralAction
    private const float TeleportMargin = 300;

    private readonly Configuration config;
    private readonly VNavIpc vnav;

    public TravelState State { get; private set; } = TravelState.Idle;
    public string Status { get; private set; } = "";

    private uint targetTerritory;
    private Vector3 flatDestination;
    private Vector3 destination;
    private bool wantFly;
    private DateTime phaseStarted;
    private DateTime lastAttempt;
    private DateTime loadedAt;
    private bool sawZoneLoad;

    public Travel(Configuration config, VNavIpc vnav)
    {
        this.config = config;
        this.vnav = vnav;
        Plugin.Framework.Update += OnUpdate;
    }

    public void Dispose() => Plugin.Framework.Update -= OnUpdate;

    public bool Busy => State is TravelState.Teleporting or TravelState.WaitingForMesh or TravelState.Mounting or TravelState.Traveling;

    /// <summary>Go to a spot (world X/Z; height found on the navmesh) in a zone, teleporting first if needed.</summary>
    public void Go(uint territory, float worldX, float worldZ)
    {
        if (!vnav.IsLoaded) { Fail("vnavmesh isn't installed or enabled"); return; }
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null) { Fail("no character"); return; }
        vnav.Stop();
        targetTerritory = territory;
        flatDestination = new Vector3(worldX, 0, worldZ);

        if (territory != Plugin.ClientState.TerritoryType)
        {
            Teleport(required: true);
            return;
        }
        if (AetheryteFinder.FindClosest(territory, flatDestination) is { } a &&
            AetheryteFinder.IsTeleportFaster(Flat(player.Position), flatDestination, Flat(a.Position), TeleportMargin))
        {
            Teleport(required: false);
            return;
        }
        EnterWaitingForMesh();
    }

    /// <summary>Walk (never mount or fly) to a point in this zone: closing in on a beast, wandering.</summary>
    private Vector3? walkDest;

    /// <summary>vnavmesh has this zone's mesh.</summary>
    public bool NavReady => vnav.IsReady;

    /// <summary>
    /// Walk to a point. 0.17.30: the same point again while vnavmesh is still on its way is not asked again - each
    /// ask writes three lines to dalamud.log, and 2026-12-22's 90 minutes of re-asks wrote 4 MB of them (the log
    /// stopped at about 100 MB the next night).
    /// </summary>
    public bool Walk(Vector3 point)
    {
        if (IsMounted()) DoDismount();
        if (walkDest is { } d && Vector3.Distance(d, point) < 0.3f && vnav.IsBusy) return true;
        walkDest = point;
        return vnav.MoveTo(point, false);
    }

    public void Stop()
    {
        walkDest = null;
        vnav.Stop();
        State = TravelState.Idle;
    }

    public static bool IsMounted() => Plugin.Condition[ConditionFlag.Mounted] || Plugin.Condition[ConditionFlag.InFlight];

    public static void DoDismount()
    {
        var am = ActionManager.Instance();
        if (am != null && am->GetActionStatus(ActionType.GeneralAction, Dismount) == 0)
            am->UseAction(ActionType.GeneralAction, Dismount);
    }

    private void Teleport(bool required)
    {
        var aetheryte = AetheryteFinder.FindClosest(targetTerritory, flatDestination);
        if (aetheryte == null)
        {
            if (required) Fail("no attuned aetheryte in that zone");
            else EnterWaitingForMesh();
            return;
        }
        if (Plugin.Condition[ConditionFlag.InCombat] || !Telepo.Instance()->Teleport(aetheryte.Value.AetheryteId, 0))
        {
            if (required) Fail($"couldn't teleport to {aetheryte.Value.Name}");
            else EnterWaitingForMesh();
            return;
        }
        Status = $"Teleporting to {aetheryte.Value.Name}";
        State = TravelState.Teleporting;
        phaseStarted = DateTime.UtcNow;
        sawZoneLoad = false;
        loadedAt = DateTime.MinValue;
    }

    private void OnUpdate(IFramework framework)
    {
        try
        {
            switch (State)
            {
                case TravelState.Teleporting: TickTeleporting(); break;
                case TravelState.WaitingForMesh: TickWaitingForMesh(); break;
                case TravelState.Mounting: TickMounting(); break;
                case TravelState.Traveling: TickTraveling(); break;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Beastmaster Helper travel tick failed");
            Fail("travel error");
        }
    }

    private void TickTeleporting()
    {
        var elapsed = (DateTime.UtcNow - phaseStarted).TotalSeconds;
        var betweenAreas = Plugin.Condition[ConditionFlag.BetweenAreas] || Plugin.Condition[ConditionFlag.BetweenAreas51];
        if (betweenAreas) sawZoneLoad = true;
        // Same-zone teleports load too; a cast that never finished shows no load within ~12 s.
        if (!sawZoneLoad && elapsed > 12) { Fail("teleport didn't go through"); return; }
        if (elapsed > 90) { Fail("the zone never finished loading"); return; }
        var loaded = sawZoneLoad && !betweenAreas && Plugin.ObjectTable.LocalPlayer != null &&
                     GameMain.Instance()->TerritoryLoadState == 2 && Plugin.ClientState.TerritoryType == targetTerritory;
        if (!loaded) { loadedAt = DateTime.MinValue; return; }
        if (loadedAt == DateTime.MinValue) loadedAt = DateTime.UtcNow;
        if ((DateTime.UtcNow - loadedAt).TotalSeconds < 1.5) return;
        EnterWaitingForMesh();
    }

    private void EnterWaitingForMesh()
    {
        State = TravelState.WaitingForMesh;
        phaseStarted = DateTime.UtcNow;
        Status = "Waiting for vnavmesh";
    }

    private void TickWaitingForMesh()
    {
        if (vnav.IsBuilding || !vnav.IsReady)
        {
            if ((DateTime.UtcNow - phaseStarted).TotalSeconds > 180) Fail("vnavmesh never finished this zone's mesh");
            else Status = vnav.IsBuilding ? "vnavmesh is building this zone's mesh" : "Waiting for vnavmesh";
            return;
        }
        var y = Plugin.ObjectTable.LocalPlayer?.Position.Y ?? 0;
        var at = new Vector3(flatDestination.X, y, flatDestination.Z);
        // The spot is a map coordinate (no height): the walkable point nearest it, any height.
        var point = vnav.NearestPoint(at, 3f, 60f) ?? vnav.NearestPoint(at, 15f, 120f);
        if (point == null) { Fail("vnavmesh found no ground at that spot"); return; }
        destination = point.Value;
        wantFly = PlayerState.Instance()->CanFly;
        if (config.AutoMount && !IsMounted() && !Plugin.Condition[ConditionFlag.InCombat] &&
            Vector3.Distance(Plugin.ObjectTable.LocalPlayer?.Position ?? destination, destination) > 40)
        {
            State = TravelState.Mounting;
            phaseStarted = DateTime.UtcNow;
            lastAttempt = DateTime.MinValue;
            Status = "Mounting";
        }
        else BeginTravel();
    }

    private void TickMounting()
    {
        if (IsMounted()) { BeginTravel(); return; }
        if ((DateTime.UtcNow - phaseStarted).TotalSeconds > 6) { BeginTravel(); return; } // on foot then
        var player = Plugin.ObjectTable.LocalPlayer;
        if (player == null || player.IsCasting || (DateTime.UtcNow - lastAttempt).TotalSeconds < 2) return;
        var am = ActionManager.Instance();
        if (am == null || am->AnimationLock > 0 || am->GetActionStatus(ActionType.GeneralAction, MountRoulette) != 0) return;
        am->UseAction(ActionType.GeneralAction, MountRoulette);
        lastAttempt = DateTime.UtcNow;
    }

    private void BeginTravel()
    {
        var fly = wantFly && IsMounted();
        if (!vnav.MoveTo(destination, fly)) { Fail("vnavmesh refused the trip"); return; }
        State = TravelState.Traveling;
        phaseStarted = DateTime.UtcNow;
        Status = fly ? "Flying there" : "Travelling there";
    }

    private void TickTraveling()
    {
        if ((DateTime.UtcNow - phaseStarted).TotalSeconds < 1.5) return;
        if (vnav.IsBusy) return;
        State = TravelState.Arrived;
        Status = "Arrived";
    }

    private void Fail(string why)
    {
        vnav.Stop();
        State = TravelState.Failed;
        Status = why;
    }

    private static Vector3 Flat(Vector3 v) => new(v.X, 0, v.Z);
}
