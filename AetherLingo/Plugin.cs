using AetherLingo.Chat;
using AetherLingo.Services;
using AetherLingo.UI;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace AetherLingo;

public sealed class Plugin : IDalamudPlugin
{
    private const string MainCommand = "/al";
    private const string MainCommandAlias = "/alingo";
    private const string ConfigCommand = "/alconfig";
    private const string ReplyBarCommand = "/albar";
    private const string QuickTranslateCommand = "/alr";
    private const string SoloTestCommand = "/altest";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IPluginLog log;

    private readonly Configuration config;
    private readonly TranslationCoordinator coordinator;
    private readonly ChatSender chatSender;
    private readonly PartyChatListener chatListener;
    private readonly PartyFinderTracker pfTracker;
    private readonly PartyContextMenu partyContextMenu;

    private readonly WindowSystem windowSystem = new("AetherLingo");
    private readonly MainWindow mainWindow;
    private readonly ConfigWindow configWindow;
    private readonly PartyFinderOverlayWindow pfOverlayWindow;
    private readonly PartyFinderListSideWindow pfListSideWindow;

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        IChatGui chatGui,
        ICommandManager commandManager,
        IContextMenu contextMenu,
        IFramework framework,
        IGameGui gameGui,
        IObjectTable objectTable,
        IPartyFinderGui partyFinderGui,
        IPartyList partyList,
        IPlayerState playerState,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.log = log;

        config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        config.Initialize(pluginInterface);

        coordinator = new TranslationCoordinator(
            config,
            chatGui,
            framework,
            log,
            pluginInterface.GetPluginConfigDirectory());

        chatSender = new ChatSender(framework, playerState, log);

        chatListener = new PartyChatListener(
            config,
            chatGui,
            framework,
            playerState,
            objectTable,
            log,
            coordinator);

        pfTracker = new PartyFinderTracker(partyFinderGui, gameGui, log);
        pfOverlayWindow = new PartyFinderOverlayWindow(config, pfTracker, coordinator);
        pfListSideWindow = new PartyFinderListSideWindow(config, pfTracker, coordinator);

        partyContextMenu = new PartyContextMenu(
            config,
            contextMenu,
            chatGui,
            coordinator,
            pfTracker,
            openPfOverlayAction: (leader, duty, desc, printToChat) =>
                pfOverlayWindow.ShowAndTranslateListing(leader, duty, desc, printToChat));

        configWindow = new ConfigWindow(config, coordinator);
        mainWindow = new MainWindow(
            config,
            partyList,
            coordinator,
            chatSender,
            chatListener,
            openConfigAction: () => configWindow.IsOpen = true,
            testPfOverlayAction: (leader, duty, desc, printToChat) =>
                pfOverlayWindow.ShowAndTranslateListing(leader, duty, desc, printToChat));

        windowSystem.AddWindow(mainWindow);
        windowSystem.AddWindow(configWindow);
        windowSystem.AddWindow(pfOverlayWindow);
        windowSystem.AddWindow(pfListSideWindow);

        RegisterCommands();

        pluginInterface.UiBuilder.Draw += DrawUi;
        pluginInterface.UiBuilder.OpenConfigUi += OpenConfigUi;
        pluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;

        log.Info("AetherLingo initialized.");
    }

    private void RegisterCommands()
    {
        commandManager.AddHandler(MainCommand, new CommandInfo(OnMainCommand)
        {
            HelpMessage = "Toggle AetherLingo window. Subcommands: /al config | /al pf | /al test",
        });

        commandManager.AddHandler(MainCommandAlias, new CommandInfo(OnMainCommand)
        {
            HelpMessage = "Toggle the compact AetherLingo window.",
        });

        commandManager.AddHandler(ConfigCommand, new CommandInfo((_, _) => configWindow.Toggle())
        {
            HelpMessage = "Open AetherLingo settings.",
        });

        commandManager.AddHandler(ReplyBarCommand, new CommandInfo((_, _) => mainWindow.Toggle())
        {
            HelpMessage = "Toggle the compact AetherLingo window.",
        });

        commandManager.AddHandler(QuickTranslateCommand, new CommandInfo(OnQuickTranslateCommand)
        {
            HelpMessage = "Translate a message to Japanese for preview/sending: /alr <your message>",
        });

        commandManager.AddHandler(SoloTestCommand, new CommandInfo(OnSoloTestCommand)
        {
            HelpMessage = "Solo test simulator: /altest [macro | pf [jp text] | <jp text>]",
        });
    }

    private void OnMainCommand(string _, string arguments)
    {
        var arg = arguments.Trim().ToLowerInvariant();
        switch (arg)
        {
            case "config" or "settings":
                configWindow.Toggle();
                break;
            case "pf":
                if (!config.EnablePfListSidePanel)
                {
                    config.EnablePfListSidePanel = true;
                    config.PfListSidePanelCollapsed = false;
                }
                else
                {
                    config.PfListSidePanelCollapsed = !config.PfListSidePanelCollapsed;
                }
                config.Save();
                break;
            case "test":
                OnSoloTestCommand(SoloTestCommand, string.Empty);
                break;
            default:
                mainWindow.Toggle();
                break;
        }
    }

    private void OnQuickTranslateCommand(string _, string arguments)
    {
        var text = arguments.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            mainWindow.IsOpen = true;
            return;
        }

        mainWindow.OpenAndTranslateOutgoing(text);
    }

    private void OnSoloTestCommand(string command, string arguments)
    {
        var arg = arguments.Trim();

        if (arg.Equals("pf", StringComparison.OrdinalIgnoreCase)
            || arg.StartsWith("pf ", StringComparison.OrdinalIgnoreCase))
        {
            var pfText = arg.Length > 2
                ? arg[2..].Trim()
                : "消化 クリ済 2滅解散 Game8準拠 頭割りMT組西/ST組東 左から取り抜け D1D2〆 サブジョブOK";

            pfOverlayWindow.ShowAndTranslateListing("JP Party Lead", "Simulated PF Listing", pfText, printToChat: false);
            return;
        }

        mainWindow.IsOpen = true;

        if (string.IsNullOrWhiteSpace(arg))
        {
            mainWindow.TriggerNextSoloSample();
            return;
        }

        if (string.Equals(arg, "macro", StringComparison.OrdinalIgnoreCase))
        {
            _ = Task.Run(() => chatListener.SimulateMacroBurstAsync("Party Lead"));
            return;
        }

        chatListener.SimulateIncomingMessage("Test Player", arg);
    }

    private void DrawUi() => windowSystem.Draw();
    private void OpenConfigUi() => configWindow.IsOpen = true;
    private void ToggleMainUi() => mainWindow.Toggle();

    public void Dispose()
    {
        pluginInterface.UiBuilder.Draw -= DrawUi;
        pluginInterface.UiBuilder.OpenConfigUi -= OpenConfigUi;
        pluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;

        commandManager.RemoveHandler(MainCommand);
        commandManager.RemoveHandler(MainCommandAlias);
        commandManager.RemoveHandler(ConfigCommand);
        commandManager.RemoveHandler(ReplyBarCommand);
        commandManager.RemoveHandler(QuickTranslateCommand);
        commandManager.RemoveHandler(SoloTestCommand);

        windowSystem.RemoveAllWindows();
        partyContextMenu.Dispose();
        pfTracker.Dispose();
        chatListener.Dispose();
        coordinator.Dispose();
        log.Info("AetherLingo disposed.");
    }
}
