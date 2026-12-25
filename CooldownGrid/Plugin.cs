using System;
using System.Collections.Generic;
using System.Linq;
using CooldownGrid.HealBoard;
using CooldownGrid.Windows;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace CooldownGrid;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IJobGauges JobGauges { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static IPartyList PartyList { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ISeStringEvaluator SeStringEvaluator { get; private set; } = null!;

    private const string CommandName = "/cdgrid";
    private const string HealBoardCommand = "/healboard";

    public Configuration Configuration { get; }

    private readonly WindowSystem windowSystem = new("CooldownGrid");
    private readonly ConfigWindow configWindow;
    private readonly PluginsButton pluginsButton;
    private readonly HealBoardWindow healBoard;
    /// <summary>The heal clicked on the board that waits for its slot (HealCaster.Queued), for Combat Pilot.</summary>
    private readonly Dalamud.Plugin.Ipc.ICallGateProvider<ulong[]> healBoardQueued;
    private readonly Dictionary<Guid, GroupWindow> groupWindows = new();

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Configuration.EnsureDefaults();
        Configuration.Migrate();
        Configuration.Save();

        configWindow = new ConfigWindow(this);
        windowSystem.AddWindow(configWindow);
        pluginsButton = new PluginsButton(this);
        windowSystem.AddWindow(pluginsButton);
        healBoard = new HealBoardWindow(this);
        windowSystem.AddWindow(healBoard);
        SyncGroupWindows();

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open settings. /cdgrid lock | unlock | show | hide",
        });

        CommandManager.AddHandler(HealBoardCommand, new CommandInfo(OnHealBoardCommand)
        {
            HelpMessage = "Heal Board: /healboard heal <tank|ot|lowest|selected|self> (smart pick) | /healboard cast <action> <tank|ot|lowest|selected|self|centre> | select next|prev|tank|ot|lowest|self | on | off",
        });
        healBoardQueued = PluginInterface.GetIpcProvider<ulong[]>("CooldownGrid.HealBoardQueued");
        healBoardQueued.RegisterFunc(HealCaster.Queued);
        Framework.Update += OnFrameworkUpdate;
        Log.Information($"[CooldownGrid] {GetType().Assembly.GetName().Version} loaded. Heal Board {(Configuration.HealBoardEnabled ? "on" : "off")}.");

        // The Plugins button stays up in cutscenes; the cooldown grids hide themselves there instead (GroupWindow).
        PluginInterface.UiBuilder.DisableCutsceneUiHide = true;
        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfig;
        PluginInterface.UiBuilder.OpenMainUi += ToggleConfig;
    }

    public void Dispose()
    {
        Framework.Update -= OnFrameworkUpdate;
        healBoardQueued.UnregisterFunc();
        CommandManager.RemoveHandler(HealBoardCommand);
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfig;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleConfig;
        windowSystem.RemoveAllWindows();
        CommandManager.RemoveHandler(CommandName);
    }

    /// <summary>Add a window for each new group and remove windows for deleted ones.</summary>
    public void SyncGroupWindows()
    {
        foreach (var id in groupWindows.Keys.Where(id => Configuration.Groups.All(g => g.Id != id)).ToList())
        {
            windowSystem.RemoveWindow(groupWindows[id]);
            groupWindows.Remove(id);
        }

        foreach (var g in Configuration.Groups.Where(g => !groupWindows.ContainsKey(g.Id)))
        {
            var w = new GroupWindow(this, g);
            groupWindows[g.Id] = w;
            windowSystem.AddWindow(w);
        }
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "lock": Configuration.Groups.ForEach(g => g.Locked = true); break;
            case "unlock": Configuration.Groups.ForEach(g => g.Locked = false); break;
            case "show": Configuration.Groups.ForEach(g => g.Visible = true); break;
            case "hide": Configuration.Groups.ForEach(g => g.Visible = false); break;
            default: ToggleConfig(); return;
        }
        Configuration.Save();
        ChatGui.Print($"[CooldownGrid] All groups: {args.Trim().ToLowerInvariant()}");
    }

    private void ToggleConfig() => configWindow.Toggle();

    private void OnFrameworkUpdate(IFramework framework)
    {
        try
        {
            ArenaCentre.Update();
            HealCaster.Update();
            var wanted = HealBoardWindow.Wanted(Configuration);
            PartyListCheck.Update();
            if (wanted)
            {
                var members = PartyView.All(PartyView.Read()).ToList();
                IncomingDamage.Update(members);
                IncomingHeals.Update(members);
            }
        }
        catch (Exception e)
        {
            Log.Error(e, "[HealBoard] Frame update failed");
        }
    }

    /// <summary>
    /// /healboard cast &lt;action name or id&gt; [tank|ot|lowest|selected|self|centre]
    /// /healboard select next|prev|tank|ot|lowest|self|none
    /// /healboard on|off
    /// </summary>
    private void OnHealBoardCommand(string command, string args)
    {
        var parts = args.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
        var me = ObjectTable.LocalPlayer;
        string? error = null;
        switch (verb)
        {
            case "on" or "off" or "":
                Configuration.HealBoardEnabled = verb == "on" || (verb == "" && !Configuration.HealBoardEnabled);
                Configuration.Save();
                ChatGui.Print($"[Heal Board] {(Configuration.HealBoardEnabled ? "On (healers only)" : "Off")}.");
                return;
            case "cast":
            {
                if (me == null) return;
                var rest = parts.Skip(1).ToList();
                string? keyword = null;
                if (rest.Count > 1 && Keywords.Contains(rest[^1].ToLowerInvariant()))
                {
                    keyword = rest[^1].ToLowerInvariant();
                    rest.RemoveAt(rest.Count - 1);
                }
                var name = string.Join(' ', rest);
                if (HealCaster.Find(name) is not { } id) { error = $"no action called \"{name}\" for your job."; break; }
                error = HealCaster.Cast(id, keyword, Configuration.HealBoardFor(me.ClassJob.RowId));
                break;
            }
            case "heal":
            {
                if (me == null) return;
                var kw = parts.Length > 1 ? parts[1].ToLowerInvariant() : "selected";
                error = HealCaster.SmartHeal(kw, Configuration.HealBoardFor(me.ClassJob.RowId));
                break;
            }
            case "select":
            {
                if (me == null) return;
                var what = parts.Length > 1 ? parts[1].ToLowerInvariant() : "next";
                try { error = HealCaster.SelectCommand(what, Configuration.HealBoardFor(me.ClassJob.RowId).LeftClick); }
                catch (ArgumentException) { error = $"select what? next, prev, tank, ot, lowest, self or none."; }
                break;
            }
            default:
                error = "use /healboard heal <tank|ot|lowest|selected|self>, /healboard cast <action> <tank|ot|lowest|selected|self|centre>, /healboard select next|prev|tank|ot|lowest|self, or /healboard on|off.";
                break;
        }
        if (error != null) ChatGui.Print($"[Heal Board] {error}");
    }

    private static readonly HashSet<string> Keywords = new() { "tank", "mt", "ot", "lowest", "selected", "self", "me", "centre", "center", "arena" };

    public void ToggleConfigPublic() => configWindow.Toggle();
}
