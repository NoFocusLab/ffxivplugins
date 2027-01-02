using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using Dalamud.Game.ClientState.Objects.Types;
using Shared;
using System.Linq;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using MitPlanner.Windows;

namespace MitPlanner;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;
    [PluginService] internal static IPartyList PartyList { get; private set; } = null!;
    [PluginService] internal static IJobGauges JobGauges { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private const string CommandName = "/mitplan";

    public Configuration Configuration { get; }
    public TimelineRunner Runner { get; }
    public PlanTracker Tracker { get; }
    public Targeting Targeting { get; }
    public BusterGuard Guard { get; }
    public TrashMode Trash { get; }
    public ArenaCenter Arena { get; }
    public PlanLibrary Library { get; }

    /// <summary>Show the callout window's background so it can be dragged into place.</summary>
    public bool ShowCalloutPlacement { get; set; }

    private readonly WindowSystem windowSystem = new("MitPlanner");
    private readonly ConfigWindow configWindow;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Configuration.Migrate();
        Runner = new TimelineRunner();
        Targeting = new Targeting(Runner, Configuration);
        Arena = new ArenaCenter(Configuration, Runner);
        Library = new PlanLibrary(Configuration, Runner);
        Tracker = new PlanTracker(Configuration, Runner, Targeting, Arena);
        Guard = new BusterGuard(Configuration, Runner, Targeting, Tracker);
        Trash = new TrashMode(Configuration, Runner);
        RegisterIpc();

        configWindow = new ConfigWindow(this);
        windowSystem.AddWindow(configWindow);
        windowSystem.AddWindow(new TimelineWindow(this));
        windowSystem.AddWindow(new CalloutWindow(this));

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open settings. /mitplan mt | ot | on | off (plan) | auto on | auto off | preview | stop | timeline",
        });

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfig;
        PluginInterface.UiBuilder.OpenMainUi += ToggleConfig;
    }

    // ---- IPC for other plugins (Cooldown Grid's healer alerts).
    // "MitPlanner.NextMechanicIn"(type): seconds until the next timeline line of that kind, or
    // float.MaxValue. type 1 = tank buster (incl. shared), 2 = raidwide (incl. stacks).
    private Dalamud.Plugin.Ipc.ICallGateProvider<int, float>? nextMechanicIpc;
    // "MitPlanner.PressDueIn": seconds until the plan's next auto-press (Combat Pilot leaves a
    // weave slot for it), or float.MaxValue when none is coming.
    private Dalamud.Plugin.Ipc.ICallGateProvider<float>? pressDueIpc;
    // For Combat Pilot: from whichever timeline is running (bundled cactbot or learned), so it keeps
    // improving as timelines do.
    // "MitPlanner.Downtime": upcoming boss downtime as [from, until, from, until, ...] in seconds
    //   from now (from may be negative if it's already started), within the next 90 s.
    // "MitPlanner.TimelineTime": the synced timeline clock (seconds), or -1 when no timeline runs.
    // "MitPlanner.FightTerritory": the running fight's territory id, or 0.
    private Dalamud.Plugin.Ipc.ICallGateProvider<float[]>? downtimeIpc;
    // "MitPlanner.UpcomingHits": for Combat Pilot's heal planner. The tank busters and raid-wides (stacks too)
    //   landing in the next 15 s on the running timeline, five floats each: [seconds until it lands, kind
    //   (1 buster, 2 raid-wide), raw share of max HP (hit table, else the type's estimate), how many it hit in
    //   the table (0: unknown), confirmed own healer mitigation on the relevant living targets (1/0)].
    private Dalamud.Plugin.Ipc.ICallGateProvider<float[]>? upcomingHitsIpc;
    // Versioned companion: five strings per row (seconds, kind, raw share, sample targets, JSON map
    // of anonymized actor key -> actual observed effect). Legacy endpoint retains its five floats.
    private Dalamud.Plugin.Ipc.ICallGateProvider<string[]>? upcomingHitsV2Ipc;
    // V3 is a separate structured JSON-row endpoint for exact event/target pending intent. Legacy and V2 unchanged.
    private Dalamud.Plugin.Ipc.ICallGateProvider<string[]>? upcomingHitsV3Ipc;
    // "MitPlanner.PlannedUses": the plan's cooldowns still to press in the next 185 s (longer than any healer
    //   recast), two floats each: [action id, seconds until its press time]. Combat Pilot's healing and the Heal
    //   Board leave a cooldown alone when it wouldn't be back in time. Empty when no plan runs.
    private Dalamud.Plugin.Ipc.ICallGateProvider<float[]>? plannedUsesIpc;
    // "MitPlanner.GcdClaimed": the plan is pressing a GCD spell now; Combat Pilot leaves the next GCD slot to it.
    private Dalamud.Plugin.Ipc.ICallGateProvider<bool>? gcdClaimedIpc;
    private Dalamud.Plugin.Ipc.ICallGateProvider<float>? timelineTimeIpc;
    private Dalamud.Plugin.Ipc.ICallGateProvider<uint>? territoryIpc;

    private void RegisterIpc()
    {
        nextMechanicIpc = PluginInterface.GetIpcProvider<int, float>("MitPlanner.NextMechanicIn");
        nextMechanicIpc.RegisterFunc(NextMechanicIn);
        pressDueIpc = PluginInterface.GetIpcProvider<float>("MitPlanner.PressDueIn");
        pressDueIpc.RegisterFunc(PressDueIn);
        downtimeIpc = PluginInterface.GetIpcProvider<float[]>("MitPlanner.Downtime");
        downtimeIpc.RegisterFunc(Downtime);
        upcomingHitsIpc = PluginInterface.GetIpcProvider<float[]>("MitPlanner.UpcomingHits");
        upcomingHitsIpc.RegisterFunc(UpcomingHits);
        upcomingHitsV2Ipc = PluginInterface.GetIpcProvider<string[]>("MitPlanner.UpcomingHitsV2");
        upcomingHitsV2Ipc.RegisterFunc(UpcomingHitsV2);
        upcomingHitsV3Ipc = PluginInterface.GetIpcProvider<string[]>("MitPlanner.UpcomingHitsV3");
        upcomingHitsV3Ipc.RegisterFunc(UpcomingHitsV3);
        plannedUsesIpc = PluginInterface.GetIpcProvider<float[]>("MitPlanner.PlannedUses");
        plannedUsesIpc.RegisterFunc(() => Tracker.StillToPress(185).SelectMany(u => new[] { (float)u.ActionId, u.In }).ToArray());
        gcdClaimedIpc = PluginInterface.GetIpcProvider<bool>("MitPlanner.GcdClaimed");
        gcdClaimedIpc.RegisterFunc(() => Tracker.GcdClaimed);
        timelineTimeIpc = PluginInterface.GetIpcProvider<float>("MitPlanner.TimelineTime");
        timelineTimeIpc.RegisterFunc(() => Runner.Running && !Runner.Preview && Runner.Timeline != null ? Runner.Now : -1f);
        territoryIpc = PluginInterface.GetIpcProvider<uint>("MitPlanner.FightTerritory");
        territoryIpc.RegisterFunc(() => Runner.Running && !Runner.Preview && Runner.Fight is { } f ? f.TerritoryId : 0u);
    }

    private float[] Downtime()
    {
        if (!Runner.Running || Runner.Preview || Runner.Timeline is not { } tl) return Array.Empty<float>();
        var now = Runner.Now;
        var list = new System.Collections.Generic.List<float>();
        float? from = null;
        foreach (var e in tl.Events)
        {
            if (e.Time < now - 120) continue;
            if (e.Time > now + 90 && from == null) break;
            if (e.Label == "--untargetable--" && from == null) from = e.Time;
            else if (e.Label == "--targetable--" && from is { } f)
            {
                if (e.Time > now) { list.Add(f - now); list.Add(e.Time - now); }
                from = null;
            }
        }
        return list.ToArray();
    }

    private float PressDueIn()
    {
        if (!Configuration.AllowAutoUse) return float.MaxValue;
        var due = float.MaxValue;
        foreach (var p in Tracker.Active)
            if (!p.Done && !p.Skipped && !p.NotReady && !p.CostsGcd && p.Entry.AutoUse && p.SecondsToPress > -2)
                due = Math.Min(due, Math.Max(0, p.SecondsToPress));
        return due;
    }

    private IEnumerable<ProjectionHitRow> UpcomingHitRows()
    {
        if (!Runner.Running || Runner.Preview || Runner.Fight is not { } fight || Runner.Timeline is not { } tl) yield break;
        var now = Runner.Now;
        foreach (var row in PlanProjection.Rows(Runner.Upcoming(int.MaxValue), fight, now, e => Configuration.TagFor(fight,e.Label),
            e => Fights.Weights.For(fight.TerritoryId,tl,e), (e,t) => Fights.Weights.Near(fight.TerritoryId,e,t), Tracker.ConfirmedEffects))
            yield return row;
    }

    private float[] UpcomingHits() => PlanProjection.EncodeV1(UpcomingHitRows(),Tracker.PendingFor);

    private string[] UpcomingHitsV2() => PlanProjection.EncodeV2(UpcomingHitRows());

    private string[] UpcomingHitsV3() => UpcomingHitRows().Select(h =>
    {
        return PlanProjection.Encode(h.Event, h.Type, h.In, h.Kind, h.Raw, h.Targets, h.Effects, Tracker.PendingFor(h.Event), targets => MatchCast(h, targets));
    }).ToArray();

    private (string Actor, uint Action) MatchCast(ProjectionHitRow h, string[] targets)
    {
        if (Runner.Fight is not { } fight) return ("", 0);
        var casts = Plugin.ObjectTable.OfType<IBattleNpc>().Where(n => Shared.CastBar.IsCastingSafe(n)).Select(n =>
            new CastObservation(n.GameObjectId, n.CastActionId, n.CastTargetObjectId, n.TotalCastTime - n.CurrentCastTime, true));
        return PlanProjection.MatchCast(h.Event, h.In, targets, casts, Runner.Upcoming(int.MaxValue), Runner.Now, e => Configuration.TagFor(fight,e.Label));
    }

    private float NextMechanicIn(int type)
    {
        if (!Runner.Running || Runner.Preview || Runner.Fight is not { } fight) return float.MaxValue;
        var now = Runner.Now;
        foreach (var e in Runner.Upcoming(60, e => e.Time >= now))
        {
            var t = Configuration.TagFor(fight, e.Label);
            var match = type == 1 ? t is MechanicType.TankBuster or MechanicType.SharedTankBuster
                      : type == 2 && t is MechanicType.Raidwide or MechanicType.Stack;
            if (match) return e.Time - now;
        }
        return float.MaxValue;
    }

    public void Dispose()
    {
        nextMechanicIpc?.UnregisterFunc();
        pressDueIpc?.UnregisterFunc();
        downtimeIpc?.UnregisterFunc();
        upcomingHitsIpc?.UnregisterFunc();
        upcomingHitsV2Ipc?.UnregisterFunc();
        upcomingHitsV3Ipc?.UnregisterFunc();
        plannedUsesIpc?.UnregisterFunc();
        timelineTimeIpc?.UnregisterFunc();
        territoryIpc?.UnregisterFunc();
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfig;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleConfig;
        windowSystem.RemoveAllWindows();
        Trash.Dispose();
        Guard.Dispose();
        Tracker.Dispose();
        Arena.Dispose();
        Library.Dispose();
        Targeting.Dispose();
        Runner.Dispose();
        CommandManager.RemoveHandler(CommandName);
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "trash on":
            case "trash off":
                Configuration.Trash.Enabled = args.Trim().EndsWith("on", StringComparison.OrdinalIgnoreCase);
                Configuration.Save();
                ChatGui.Print($"[MitPlanner] Trash mode {(Configuration.Trash.Enabled ? "on" : "off")}.");
                return;
            case "preview":
                if (Runner.Fight != null) Runner.StartPreview(Runner.Fight);
                else ChatGui.Print("[MitPlanner] No timeline for this zone. Pick a fight under Display > Preview in /mitplan.");
                return;
            case "stop":
                Runner.Stop();
                return;
            case "on":
            case "off":
                Configuration.PlanEnabled = args.Trim().ToLowerInvariant() == "on";
                Configuration.Save();
                ChatGui.Print($"[MitPlanner] Plan {(Configuration.PlanEnabled ? "ON" : "OFF")}");
                return;
            case "auto on":
            case "auto off":
                Configuration.AllowAutoUse = args.Trim().ToLowerInvariant() == "auto on";
                Configuration.Save();
                ChatGui.Print($"[MitPlanner] Auto-use {(Configuration.AllowAutoUse ? "ON" : "OFF")}");
                return;
            case "mt":
            case "ot":
                Configuration.Role = args.Trim().ToLowerInvariant() == "ot" ? TankRole.OffTank : TankRole.MainTank;
                Configuration.Save();
                ChatGui.Print($"[MitPlanner] Role: {Configuration.RoleCode(Configuration.Role)}");
                return;
            case "timeline":
                Configuration.ShowTimeline = !Configuration.ShowTimeline;
                Configuration.Save();
                return;
            default:
                ToggleConfig();
                return;
        }
    }

    private void ToggleConfig() => configWindow.Toggle();
}
