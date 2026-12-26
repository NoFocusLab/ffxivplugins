using System;
using System.Linq;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DailyTracker.Windows;

namespace DailyTracker;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;

    private const string CommandName = "/dailies";
    private const string AlliedCommand = "/allied";

    public Configuration Configuration { get; }
    public Checklist Checklist { get; }
    public QuestionableIpc Questionable { get; }
    public AlliedSocieties Allied { get; }
    public ClassSwitcher Switcher { get; }
    public BossModSwap Swap { get; }
    public OverCapConfirm OverCap { get; }

    private readonly WindowSystem windowSystem = new("DailyTracker");
    public TrackerWindow Tracker { get; }
    public AlliedWindow AlliedWindow { get; }
    public SettingsWindow Settings { get; }

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        // Earlier versions appended a Fashion Report on every load: keep one of each (the latest tick).
        var dedup = Configuration.ManualItems
            .GroupBy(m => (m.Name.Trim().ToLowerInvariant(), m.Reset))
            .Select(g => g.OrderByDescending(m => m.DoneAt).First())
            .ToList();
        if (dedup.Count != Configuration.ManualItems.Count) { Configuration.ManualItems = dedup; Configuration.Save(); }
        Checklist = new Checklist(Configuration);
        Questionable = new QuestionableIpc();
        Allied = new AlliedSocieties(Configuration, Questionable);
        Switcher = new ClassSwitcher(Configuration, Questionable, Allied);
        Allied.Switcher = Switcher;
        Swap = new BossModSwap(Configuration, Questionable, Switcher);
        Allied.Swap = Swap;
        OverCap = new OverCapConfirm(Configuration, Questionable, Allied);

        Tracker = new TrackerWindow(this);
        AlliedWindow = new AlliedWindow(this);
        Settings = new SettingsWindow(this);
        windowSystem.AddWindow(Tracker);
        windowSystem.AddWindow(AlliedWindow);
        windowSystem.AddWindow(Settings);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Show/hide the tracker. /dailies settings | allied",
        });
        CommandManager.AddHandler(AlliedCommand, new CommandInfo((_, _) => AlliedWindow.Toggle())
        {
            HelpMessage = "Open Allied Societies (ranks, today's quests, queue dailies for Questionable).",
        });

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += Settings.Toggle;
        PluginInterface.UiBuilder.OpenMainUi += ToggleTracker;
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= Settings.Toggle;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleTracker;
        windowSystem.RemoveAllWindows();
        Swap.Dispose();
        Switcher.Dispose();
        OverCap.Dispose();
        CommandManager.RemoveHandler(CommandName);
        CommandManager.RemoveHandler(AlliedCommand);
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "settings": case "config": Settings.Toggle(); break;
            case "allied": AlliedWindow.Toggle(); break;
            default: ToggleTracker(); break;
        }
    }

    public void ToggleTracker()
    {
        Configuration.ShowTracker = !Configuration.ShowTracker;
        Configuration.Save();
        Tracker.IsOpen = Configuration.ShowTracker;
    }

    /// <summary>Opens another installed plugin's main window (or its settings, or runs its command).</summary>
    public static bool OpenPlugin(Func<string, bool> matches, string? fallbackCommand)
    {
        var p = PluginInterface.InstalledPlugins.FirstOrDefault(x => x.IsLoaded && (matches(x.InternalName) || matches(x.Name)));
        if (p != null)
        {
            if (p.HasMainUi) { p.OpenMainUi(); return true; }
            if (p.HasConfigUi) { p.OpenConfigUi(); return true; }
        }
        if (fallbackCommand != null && CommandManager.ProcessCommand(fallbackCommand)) return true;
        return false;
    }

    public static void OpenVsatisfy()
    {
        if (!OpenPlugin(n => n.Contains("satisfy", StringComparison.OrdinalIgnoreCase), "/vsatisfy"))
            ChatGui.PrintError("[Daily Tracker] vsatisfy isn't loaded.");
    }

    public static void OpenSaucerRun()
    {
        if (!OpenPlugin(n => n.Equals("SaucerRun", StringComparison.OrdinalIgnoreCase) || n.Equals("Saucer Run", StringComparison.OrdinalIgnoreCase), null))
            ChatGui.PrintError("[Daily Tracker] Saucer Run isn't loaded.");
    }
}
