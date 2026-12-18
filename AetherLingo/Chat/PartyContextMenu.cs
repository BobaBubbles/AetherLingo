using AetherLingo.Services;
using Dalamud.Game.Gui.ContextMenu;
using Dalamud.Plugin.Services;

namespace AetherLingo.Chat;

/// <summary>
/// Adds selective AetherLingo actions to right-click context menus:
/// - Chat Log / Party List: toggle per-player auto-translate & translate player's last message
/// - Party Finder List / Detail: quick-translate PF description without leaving the PF list
/// </summary>
public sealed class PartyContextMenu : IDisposable
{
    private readonly Configuration config;
    private readonly IContextMenu contextMenu;
    private readonly IChatGui chatGui;
    private readonly TranslationCoordinator coordinator;
    private readonly PartyFinderTracker pfTracker;
    private readonly Action<string, string, string, bool> openPfOverlayAction;
    private bool disposed;

    public PartyContextMenu(
        Configuration config,
        IContextMenu contextMenu,
        IChatGui chatGui,
        TranslationCoordinator coordinator,
        PartyFinderTracker pfTracker,
        Action<string, string, string, bool> openPfOverlayAction)
    {
        this.config = config;
        this.contextMenu = contextMenu;
        this.chatGui = chatGui;
        this.coordinator = coordinator;
        this.pfTracker = pfTracker;
        this.openPfOverlayAction = openPfOverlayAction;

        contextMenu.OnMenuOpened += OnMenuOpened;
    }

    private void OnMenuOpened(IMenuOpenedArgs args)
    {
        if (disposed || !config.Enabled)
            return;

        if (args.Target is not MenuTargetDefault target)
            return;

        if (args.AddonName is "LookingForGroup" or "LookingForGroupDetail")
        {
            TryAddPartyFinderMenuItem(args, target);
            return;
        }

        if (args.AddonName is not ("ChatLog" or "_PartyList"))
            return;

        if (string.IsNullOrWhiteSpace(target.TargetName))
            return;

        var playerName = SeStringProcessor.StripPrivateUseChars(target.TargetName).Trim();
        if (string.IsNullOrWhiteSpace(playerName))
            return;

        var worldName = target.TargetHomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty;
        var playerKey = string.IsNullOrWhiteSpace(worldName) ? playerName : $"{playerName}@{worldName}";

        var isAutoTranslated = config.AutoTranslatePlayers.Contains(playerKey)
                               || config.AutoTranslatePlayers.Contains(playerName);

        args.AddMenuItem(new MenuItem
        {
            Name = isAutoTranslated ? "Stop Auto-Translate" : "Auto-Translate Party Chat",
            PrefixChar = 'A',
            PrefixColor = config.ClickableLinkColorKey,
            OnClicked = _ => ToggleAutoTranslate(playerName, playerKey, isAutoTranslated),
        });

        var latestRecord = coordinator.GetLatestRecordForPlayer(playerName);
        if (latestRecord is not null)
        {
            args.AddMenuItem(new MenuItem
            {
                Name = "Translate Last Message",
                PrefixChar = 'A',
                PrefixColor = config.ChatOutputColorKey,
                OnClicked = clickArgs => _ = Task.Run(() => coordinator.TranslateRecordAsync(latestRecord, bypassCache: false, printToChat: true)),
            });
        }
    }

    private void TryAddPartyFinderMenuItem(IMenuOpenedArgs args, MenuTargetDefault target)
    {
        if (!pfTracker.TryGetListing(target.TargetContentId, target.TargetName, out var listing)
            || listing is null
            || string.IsNullOrWhiteSpace(listing.Description))
        {
            return;
        }

        args.AddMenuItem(new MenuItem
        {
            Name = "Translate PF Description",
            PrefixChar = 'A',
            PrefixColor = config.ClickableLinkColorKey,
            OnClicked = _ => openPfOverlayAction(
                listing.LeaderName,
                listing.DutyName,
                listing.Description,
                true),
        });
    }

    private void ToggleAutoTranslate(string playerName, string playerKey, bool currentlyEnabled)
    {
        if (currentlyEnabled)
        {
            config.AutoTranslatePlayers.Remove(playerKey);
            config.AutoTranslatePlayers.Remove(playerName);
            chatGui.Print($"Stopped auto-translating {playerName}.", "AetherLingo", config.ClickableLinkColorKey);
        }
        else
        {
            config.IgnoredPlayers.Remove(playerKey);
            config.IgnoredPlayers.Remove(playerName);
            config.AutoTranslatePlayers.Add(playerKey);
            chatGui.Print($"Now auto-translating party messages from {playerName}.", "AetherLingo", config.ChatOutputColorKey);
        }

        config.Save();
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        contextMenu.OnMenuOpened -= OnMenuOpened;
    }
}
