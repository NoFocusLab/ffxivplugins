using System;
using System.Linq;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using BeastmasterHelper.Windows;

namespace BeastmasterHelper;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IToastGui ToastGui { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static ITargetManager TargetManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IBuddyList BuddyList { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;

    private const string CommandName = "/bst";

    public Configuration Configuration { get; }
    public VNavIpc VNav { get; }
    public PilotIpc Pilot { get; }
    public Travel Travel { get; }
    public CaptureRunner Runner { get; }
    public DummyDrill Drill { get; }
    public InfinitiveDrill Infinitive { get; }
    public Crucible Crucible { get; }
    public BoardRunner Board { get; }

    private readonly WindowSystem windows = new("BeastmasterHelper");
    private readonly MainWindow main;

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        VNav = new VNavIpc();
        Pilot = new PilotIpc();
        Travel = new Travel(Configuration, VNav);
        Runner = new CaptureRunner(Configuration, VNav, Travel, Pilot);
        Drill = new DummyDrill(Travel, Pilot);
        Infinitive = new InfinitiveDrill(Travel, Pilot);
        Crucible = new Crucible(Configuration, Travel, Pilot);
        try { _ = CrucibleItems.All.Count; } catch (Exception ex) { Log.Warning(ex, "Beastmaster Helper: Crucible items"); }
        Board = new BoardRunner(Configuration, Travel);

        main = new MainWindow(this);
        windows.AddWindow(main);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Beastmaster Helper. /bst (window) | start | stop | board (run the First Board) | board stop | items (list the Crucible items)",
        });
        PluginInterface.UiBuilder.Draw += windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi += main.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi += main.Toggle;
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= windows.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= main.Toggle;
        PluginInterface.UiBuilder.OpenConfigUi -= main.Toggle;
        windows.RemoveAllWindows();
        Runner.Dispose();
        Drill.Dispose();
        Infinitive.Dispose();
        Crucible.Dispose();
        Board.Dispose();
        Travel.Dispose();
        CommandManager.RemoveHandler(CommandName);
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "start": Runner.Start(null); break;
            case "stop": Runner.Stop("stopped (/bst stop)"); Board.Stop("stopped (/bst stop)"); break;
            case "board": Board.Start(); break;
            case "board stop": Board.Stop("stopped (/bst board stop)"); break;
            case "items":
                foreach (var i in CrucibleItems.All.Where(i => i.Type == "Crucible Item"))
                    ChatGui.Print($"[Beastmaster Helper] {i.Name}: {i.Description.Replace('\n', ' ')}");
                ChatGui.Print($"[Beastmaster Helper] {CrucibleItems.All.Count} Crucible items (gear and feed too) written to crucible-ui/items.txt.");
                break;
            default: main.Toggle(); break;
        }
    }
}
