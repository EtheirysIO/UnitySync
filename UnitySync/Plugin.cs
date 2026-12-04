using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using UnitySync.Sync;
using UnitySync.Windows;

namespace UnitySync;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IObjectTable Objects { get; private set; } = null!;
    [PluginService] internal static ITextureProvider TextureProvider { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;
    [PluginService] internal static ITargetManager Targets { get; private set; } = null!;

    private const string CommandName = "/unitysync";
    private const string ShortCommandName = "/usync";

    /// <summary>The loaded configuration.</summary>
    private static Configuration Config { get; set; } = new();

    private readonly WindowSystem windowSystem = new("UnitySync");
    private readonly MainWindow mainWindow;
    private readonly SyncHub hub;

    public Plugin()
    {
        Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        if (Config.Normalize())
            SaveConfig();

        hub = new SyncHub(Config);

        phys1ksUI.Kit.Initialize(PluginInterface, Log, TextureProvider, DataManager, Config.TextScale, Config.Accent, Config.Colorblind);
        mainWindow = new MainWindow(hub, Config);
        windowSystem.AddWindow(mainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open UnitySync. \"/unitysync config\" opens its settings, \"/unitysync activity\" what it did, " +
                          "\"/unitysync sounds\" who played custom sounds near you.",
        });
        CommandManager.AddHandler(ShortCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Same as /unitysync.",
        });

        hub.Autopilot.ReportReady += OnStartupReport;

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi += mainWindow.ToggleMain;
        PluginInterface.UiBuilder.OpenConfigUi += mainWindow.ToggleSettings;
    }

    /// <summary>Saves the configuration (the one way to do it).</summary>
    internal static void SaveConfig() => PluginInterface.SavePluginConfig(Config);

    /// <summary>The first check after loading: one line in chat (details on the Activity page).</summary>
    private void OnStartupReport(StartupReport report)
    {
        if (!Config.StartupReport)
            return;
        var acted = report.Deduped.Count + report.FailedOver.Count > 0;
        Chat.Print($"[UnitySync] {report.Text(details: false)}" + (acted ? " /usync activity for details." : string.Empty));
        var stuck = hub.Counts.StuckOnline;
        if (stuck > 0)
            Chat.Print($"[UnitySync] {stuck} online {(stuck == 1 ? "person is" : "people are")} paused on every client. " +
                       "/usync and pick the Paused filter to see why and unpause.");
        hub.Cache.Tick(System.DateTime.UtcNow, force: true);
        foreach (var issue in hub.Cache.Issues)
        {
            if (issue.Level == Health.IssueLevel.Error)
                Chat.PrintError($"[UnitySync] {issue.Text}");
            else
                Chat.Print($"[UnitySync] {issue.Text}");
        }
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "config" or "settings":
                mainWindow.ToggleSettings();
                break;
            case "activity" or "report":
                mainWindow.ShowActivity();
                break;
            case "sounds" or "sound":
                mainWindow.ShowSounds();
                break;
            default:
                mainWindow.ToggleMain();
                break;
        }
    }

    public void Dispose()
    {
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= mainWindow.ToggleMain;
        PluginInterface.UiBuilder.OpenConfigUi -= mainWindow.ToggleSettings;
        CommandManager.RemoveHandler(CommandName);
        CommandManager.RemoveHandler(ShortCommandName);
        hub.Autopilot.ReportReady -= OnStartupReport;
        hub.Dispose();
        windowSystem.RemoveAllWindows();
        phys1ksUI.Kit.Dispose();
    }
}
