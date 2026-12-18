using System.Collections.Concurrent;
using AetherLingo.Models;
using AetherLingo.Services;
using Dalamud.Game.Chat;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Plugin.Services;

namespace AetherLingo.Chat;

/// <summary>
/// Hooks Dalamud API 15 `IChatGui.ChatMessage` (`IHandleableChatMessage`) for Party & CrossParty chat.
/// Supports:
/// - Synchronous `[訳]` clickable chat links (using a fixed ring of DalamudLinkPayload slots)
/// - Selective per-player, keyword, or minimum-length auto-translation
/// - Macro burst grouping so multi-line raid macros translate in one request
/// </summary>
public sealed class PartyChatListener : IDisposable
{
    private const int LinkSlotCount = 128;
    private const uint BaseCommandId = 71000;

    private readonly Configuration config;
    private readonly IChatGui chatGui;
    private readonly IFramework framework;
    private readonly IPlayerState playerState;
    private readonly IObjectTable objectTable;
    private readonly IPluginLog log;
    private readonly TranslationCoordinator coordinator;

    private readonly MacroBurstBuffer macroBuffer = new();
    private readonly DalamudLinkPayload[] linkPayloads = new DalamudLinkPayload[LinkSlotCount];
    private readonly ConcurrentDictionary<uint, uint> slotToRecordId = new();
    private bool disposed;

    public PartyChatListener(
        Configuration config,
        IChatGui chatGui,
        IFramework framework,
        IPlayerState playerState,
        IObjectTable objectTable,
        IPluginLog log,
        TranslationCoordinator coordinator)
    {
        this.config = config;
        this.chatGui = chatGui;
        this.framework = framework;
        this.playerState = playerState;
        this.objectTable = objectTable;
        this.log = log;
        this.coordinator = coordinator;

        // Pre-register a fixed ring of chat link handlers (zero handler leaks over long play sessions)
        for (uint i = 0; i < LinkSlotCount; i++)
        {
            var commandId = BaseCommandId + i;
            linkPayloads[i] = chatGui.AddChatLinkHandler(commandId, OnChatLinkClicked);
        }

        chatGui.ChatMessage += OnChatMessage;
        framework.Update += OnFrameworkUpdate;
    }

    private void OnChatMessage(IHandleableChatMessage message)
    {
        if (disposed || !config.Enabled)
            return;

        if (message.LogKind is not (XivChatType.Party or XivChatType.CrossParty))
            return;

        var (senderName, senderKey) = SeStringProcessor.ExtractSender(message.Sender);

        if (config.SkipOwnMessages && IsLocalPlayer(senderName))
            return;

        if (IsIgnoredPlayer(senderName, senderKey))
            return;

        var analyzed = SeStringProcessor.AnalyzeMessage(message.Message);
        if (string.IsNullOrWhiteSpace(analyzed.CleanText))
            return;

        if (config.SkipPureAutoTranslateMessages && analyzed.IsPureAutoTranslate)
            return;

        var hasJapanese = TextFilterHelper.ContainsJapanese(analyzed.CleanText);
        if (config.SkipNonJapaneseIncoming
            && config.ServerLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
            && !hasJapanese)
        {
            return;
        }

        var shouldAutoTranslate = ShouldAutoTranslate(senderName, senderKey, analyzed.CleanText);
        var nowUtc = DateTimeOffset.UtcNow;

        // Check if this message merges into an active macro burst from the same sender
        if (config.EnableMacroBurstGrouping)
        {
            if (macroBuffer.TryMergeIntoExisting(
                    senderKey,
                    analyzed.CleanText,
                    shouldAutoTranslate,
                    config.MacroBurstWindowMs,
                    nowUtc,
                    out _))
            {
                // Merged into existing burst; line 1 already carries the clickable [訳] link for the whole macro
                return;
            }

            var record = coordinator.AddIncomingRecord(
                message.LogKind,
                senderName,
                senderKey,
                analyzed.CleanText,
                hasJapanese);

            macroBuffer.StartBurst(record, shouldAutoTranslate, nowUtc);

            if (config.AttachClickableChatLink)
                AttachClickableLink(message, record.Id);

            return;
        }

        // Standard single-line path (macro burst grouping disabled)
        var singleRecord = coordinator.AddIncomingRecord(
            message.LogKind,
            senderName,
            senderKey,
            analyzed.CleanText,
            hasJapanese);

        if (config.AttachClickableChatLink)
            AttachClickableLink(message, singleRecord.Id);

        if (shouldAutoTranslate)
        {
            _ = Task.Run(() => coordinator.TranslateRecordAsync(singleRecord, bypassCache: false, printToChat: true));
        }
    }

    private void OnFrameworkUpdate(IFramework frameworkArg)
    {
        if (disposed || !config.EnableMacroBurstGrouping)
            return;

        var settled = macroBuffer.FlushSettled(config.MacroBurstWindowMs, DateTimeOffset.UtcNow);
        foreach (var (record, shouldAutoTranslate) in settled)
        {
            if (shouldAutoTranslate && record.Status == TranslationStatus.None)
            {
                _ = Task.Run(() => coordinator.TranslateRecordAsync(record, bypassCache: false, printToChat: true));
            }
        }
    }

    private void AttachClickableLink(IHandleableChatMessage message, uint recordId)
    {
        var slot = recordId % LinkSlotCount;
        slotToRecordId[slot] = recordId;

        var linkLabel = string.IsNullOrWhiteSpace(config.ClickableLinkLabel)
            ? "[Tr]"
            : config.ClickableLinkLabel.Trim();

        var builder = new SeStringBuilder()
            .Append(message.Message)
            .AddText(" ")
            .Add(linkPayloads[slot])
            .AddUiForeground(config.ClickableLinkColorKey)
            .AddText(linkLabel)
            .AddUiForegroundOff()
            .Add(RawPayload.LinkTerminator);

        message.Message = builder.Build();
    }

    /// <summary>
    /// Simulates an incoming Japanese Party Chat message locally (client-side Echo only)
    /// so the user can test clickable [訳] links, caching, selective auto-translate, and UI solo.
    /// </summary>
    public ChatRecord? SimulateIncomingMessage(string senderName, string japaneseText, bool triggerAutoTranslate = false)
    {
        if (disposed)
            return null;

        var cleanText = japaneseText.Trim();
        var senderKey = $"{senderName}@Simulated";
        var hasJapanese = TextFilterHelper.ContainsJapanese(cleanText);
        var nowUtc = DateTimeOffset.UtcNow;

        var shouldAuto = triggerAutoTranslate || ShouldAutoTranslate(senderName, senderKey, cleanText);

        if (config.EnableMacroBurstGrouping
            && macroBuffer.TryMergeIntoExisting(senderKey, cleanText, shouldAuto, config.MacroBurstWindowMs, nowUtc, out var merged)
            && merged is not null)
        {
            PrintSimulatedLineToChat(senderName, cleanText, recordIdForLink: null);
            return merged;
        }

        var record = coordinator.AddIncomingRecord(
            XivChatType.CrossParty,
            senderName,
            senderKey,
            cleanText,
            hasJapanese);

        if (config.EnableMacroBurstGrouping)
            macroBuffer.StartBurst(record, shouldAuto, nowUtc);

        PrintSimulatedLineToChat(senderName, cleanText, config.AttachClickableChatLink ? record.Id : null);

        if (!config.EnableMacroBurstGrouping && shouldAuto)
        {
            _ = Task.Run(() => coordinator.TranslateRecordAsync(record, bypassCache: false, printToChat: true));
        }

        return record;
    }

    public async Task SimulateMacroBurstAsync(string senderName)
    {
        string[] lines =
        [
            "■散開マクロ (Game8準拠)",
            "D3 MT D4 / H1 ボス H2 / D1 ST D2",
            "■頭割り：MT組(西) ST組(東)",
            "準備できたらレディチェします！",
        ];

        for (var i = 0; i < lines.Length; i++)
        {
            if (disposed)
                return;

            SimulateIncomingMessage(senderName, lines[i]);
            if (i < lines.Length - 1)
                await Task.Delay(50).ConfigureAwait(false);
        }
    }

    private void PrintSimulatedLineToChat(string senderName, string text, uint? recordIdForLink)
    {
        if (disposed)
            return;

        _ = framework.RunOnFrameworkThread(() =>
        {
            if (disposed)
                return;

            var builder = new SeStringBuilder()
                .AddUiForeground(546) // Soft party-like blue for simulated preview
                .AddText($"(Test Party) {senderName}: ")
                .AddUiForegroundOff()
                .AddText(text);

            if (recordIdForLink.HasValue)
            {
                var slot = recordIdForLink.Value % LinkSlotCount;
                slotToRecordId[slot] = recordIdForLink.Value;
                var linkLabel = string.IsNullOrWhiteSpace(config.ClickableLinkLabel)
                    ? "[Tr]"
                    : config.ClickableLinkLabel.Trim();

                builder
                    .AddText(" ")
                    .Add(linkPayloads[slot])
                    .AddUiForeground(config.ClickableLinkColorKey)
                    .AddText(linkLabel)
                    .AddUiForegroundOff()
                    .Add(RawPayload.LinkTerminator);
            }

            chatGui.Print(new XivChatEntry
            {
                Type = XivChatType.Echo,
                Message = builder.Build(),
            });
        });
    }

    private void OnChatLinkClicked(uint commandId, SeString linkText)
    {
        if (disposed || commandId < BaseCommandId)
            return;

        var slot = commandId - BaseCommandId;
        if (!slotToRecordId.TryGetValue(slot, out var recordId))
            return;

        var record = coordinator.GetRecordById(recordId);
        if (record is null)
        {
            chatGui.PrintError("[AL] That message is no longer in the recent buffer.");
            return;
        }

        _ = Task.Run(() => coordinator.TranslateRecordAsync(record, bypassCache: false, printToChat: true));
    }

    private bool ShouldAutoTranslate(string senderName, string senderKey, string cleanText)
    {
        if (config.AutoTranslateAllParty)
            return true;

        if (!string.IsNullOrWhiteSpace(senderKey) && config.AutoTranslatePlayers.Contains(senderKey))
            return true;

        if (!string.IsNullOrWhiteSpace(senderName) && config.AutoTranslatePlayers.Contains(senderName))
            return true;

        if (config.EnableKeywordAutoTranslate && TextFilterHelper.MatchesAnyKeyword(cleanText, config.AutoTranslateKeywords))
            return true;

        if (config.EnableMinLengthAutoTranslate
            && TextFilterHelper.CountJapaneseChars(cleanText) >= config.MinJapaneseCharsForAutoTranslate)
        {
            return true;
        }

        return false;
    }

    private bool IsIgnoredPlayer(string senderName, string senderKey)
        => (!string.IsNullOrWhiteSpace(senderKey) && config.IgnoredPlayers.Contains(senderKey))
           || (!string.IsNullOrWhiteSpace(senderName) && config.IgnoredPlayers.Contains(senderName));

    private bool IsLocalPlayer(string senderName)
    {
        if (string.IsNullOrWhiteSpace(senderName))
            return false;

        if (playerState.IsLoaded && !string.IsNullOrWhiteSpace(playerState.CharacterName))
            return string.Equals(senderName, playerState.CharacterName, StringComparison.OrdinalIgnoreCase);

        var localName = objectTable.LocalPlayer?.Name.TextValue;
        return !string.IsNullOrWhiteSpace(localName)
               && string.Equals(senderName, localName, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        chatGui.ChatMessage -= OnChatMessage;
        framework.Update -= OnFrameworkUpdate;
        chatGui.RemoveChatLinkHandler();
        macroBuffer.Clear();
        slotToRecordId.Clear();
        log.Debug("PartyChatListener disposed.");
    }
}
