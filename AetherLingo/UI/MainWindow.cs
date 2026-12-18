using System.Collections.Concurrent;
using System.Numerics;
using AetherLingo.Chat;
using AetherLingo.Models;
using AetherLingo.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;

namespace AetherLingo.UI;

/// <summary>
/// Unified compact default window combining:
/// - Dense scrollable Party Chat Translate feed (click [訳] on any line; cached in memory)
/// - Compact Party Auto-Translate & Solo Test popups
/// - Slim docked EN -> JP Reply bar with preview, back-translation, presets, Copy, and Send to /p
/// </summary>
public sealed class MainWindow : Window
{
    private static readonly (string Sender, string Message)[] SoloTestSamples =
    [
        ("Tank Lead", "次は頭割りのあと散開です！D1さん北東お願いします"),
        ("Healer", "よろしくお願いします！"),
        ("DPS", "クリ目ですが予習済みなので頑張ります！"),
        ("Off-Tank", "すみません、自分のミスです…次は誘導気をつけます！"),
        ("Party Lead", "消化パーティです。ロットは左から取り抜けでお願いします"),
    ];

    private readonly Configuration config;
    private readonly IPartyList partyList;
    private readonly TranslationCoordinator coordinator;
    private readonly ChatSender chatSender;
    private readonly PartyChatListener chatListener;
    private readonly Action openConfigAction;
    private readonly Action<string, string, string, bool> testPfOverlayAction;

    private bool autoScrollFeed = true;
    private bool showFeed = true;
    private int soloSampleIndex;

    // Compact Outgoing Reply state
    private readonly ConcurrentQueue<Action> uiThreadActions = new();
    private string outgoingInput = string.Empty;
    private string translatedJapanese = string.Empty;
    private string backTranslation = string.Empty;
    private string composerStatus = string.Empty;
    private bool composerStatusIsError;
    private bool isTranslatingOutgoing;
    private bool isSendingOutgoing;

    public MainWindow(
        Configuration config,
        IPartyList partyList,
        TranslationCoordinator coordinator,
        ChatSender chatSender,
        PartyChatListener chatListener,
        Action openConfigAction,
        Action<string, string, string, bool> testPfOverlayAction)
        : base("AetherLingo###AetherLingoCompact")
    {
        this.config = config;
        this.partyList = partyList;
        this.coordinator = coordinator;
        this.chatSender = chatSender;
        this.chatListener = chatListener;
        this.openConfigAction = openConfigAction;
        this.testPfOverlayAction = testPfOverlayAction;

        IsOpen = config.ShowReplyBarOnStartup;
        Size = new Vector2(400, 320);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(310, 175),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public void OpenAndTranslateOutgoing(string text)
    {
        outgoingInput = text;
        IsOpen = true;
        StartOutgoingTranslation(bypassCache: false);
    }

    public void TriggerNextSoloSample()
    {
        var (sender, msg) = SoloTestSamples[soloSampleIndex % SoloTestSamples.Length];
        soloSampleIndex++;
        chatListener.SimulateIncomingMessage(sender, msg);
    }

    public override void Draw()
    {
        while (uiThreadActions.TryDequeue(out var pendingUiAction))
            pendingUiAction();

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(5f, 4f));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(5f, 3f));

        try
        {
            DrawCompactHeader();
            ImGui.Separator();

            if (showFeed)
            {
                DrawCompactPartyFeed();
                ImGui.Separator();
            }

            DrawCompactReplyFooter();
        }
        finally
        {
            ImGui.PopStyleVar(2);
        }
    }

    private void DrawCompactHeader()
    {
        var enabled = config.Enabled;
        if (ImGui.Checkbox("##ActiveToggle", ref enabled))
        {
            config.Enabled = enabled;
            config.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(enabled ? "AetherLingo active (click to pause)" : "AetherLingo paused (click to resume)");

        ImGui.SameLine();
        if (ImGui.SmallButton(showFeed ? "Feed: On" : "Feed: Off"))
            showFeed = !showFeed;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Toggle the Party Chat Translate list (collapse to reply-bar-only mode)");

        ImGui.SameLine();
        DrawAutoPartyPopupButton();

        ImGui.SameLine();
        DrawSoloTestPopupButton();

        ImGui.SameLine();
        if (ImGui.SmallButton("Clear"))
            coordinator.ClearHistory();

        ImGui.SameLine();
        if (ImGui.SmallButton("Cfg"))
            openConfigAction();
        if (ImGui.IsItemHovered())
        {
            var u = coordinator.Usage.GetSnapshot();
            ImGui.SetTooltip(
                $"Settings ({coordinator.ActiveProvider.Name})\n" +
                $"Today: {u.Today.ApiRequests:N0} API calls  •  {u.Today.TotalTokens:N0} tokens  •  {u.Today.CacheSavedCalls:N0} saved by cache\n" +
                $"Last 60s: {u.RequestsLastMinute} req  •  Memory cache: {coordinator.Cache.EntryCount:N0} entries");
        }
    }

    private void DrawAutoPartyPopupButton()
    {
        var autoCount = config.AutoTranslatePlayers.Count;
        var label = config.AutoTranslateAllParty
            ? "Auto: All"
            : autoCount > 0 ? $"Auto ({autoCount})" : "Auto";

        if (ImGui.SmallButton(label))
            ImGui.OpenPopup("AutoPartyPopup");

        if (ImGui.BeginPopup("AutoPartyPopup"))
        {
            var autoAll = config.AutoTranslateAllParty;
            if (ImGui.Checkbox("Auto-translate ALL party chat", ref autoAll))
            {
                config.AutoTranslateAllParty = autoAll;
                config.Save();
            }

            ImGui.Separator();

            if (partyList.Length == 0)
            {
                ImGui.TextDisabled("Not in a party right now.");
                ImGui.TextDisabled("Tip: Right-click players in Chat or Party List too.");
            }
            else
            {
                ImGui.TextDisabled("Pick teammates to auto-translate:");
                foreach (var member in partyList)
                {
                    var name = SeStringProcessor.StripPrivateUseChars(member.Name.TextValue).Trim();
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    var world = member.World.ValueNullable?.Name.ExtractText() ?? string.Empty;
                    var key = string.IsNullOrWhiteSpace(world) ? name : $"{name}@{world}";
                    var isAuto = config.AutoTranslatePlayers.Contains(key) || config.AutoTranslatePlayers.Contains(name);

                    if (ImGui.Checkbox($"{name}##auto_{key}", ref isAuto))
                    {
                        if (isAuto)
                        {
                            config.IgnoredPlayers.Remove(key);
                            config.IgnoredPlayers.Remove(name);
                            config.AutoTranslatePlayers.Add(key);
                        }
                        else
                        {
                            config.AutoTranslatePlayers.Remove(key);
                            config.AutoTranslatePlayers.Remove(name);
                        }
                        config.Save();
                    }
                }
            }

            ImGui.EndPopup();
        }
    }

    private void DrawSoloTestPopupButton()
    {
        if (ImGui.SmallButton("Test"))
            ImGui.OpenPopup("SoloTestPopup");

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Simulate incoming JP party messages for solo testing (or run /altest)");

        if (ImGui.BeginPopup("SoloTestPopup"))
        {
            ImGui.TextDisabled("Solo Party Chat Simulator:");
            if (ImGui.MenuItem("Send Sample JP Party Message"))
                TriggerNextSoloSample();

            if (ImGui.MenuItem("Send Greeting (0ms Phrasebook Test)"))
                chatListener.SimulateIncomingMessage("Healer", "よろしくお願いします！");

            if (ImGui.MenuItem("Send 4-Line Raid Macro Burst"))
                _ = Task.Run(() => chatListener.SimulateMacroBurstAsync("Party Lead"));

            if (ImGui.MenuItem("Test PF Description Translation"))
            {
                testPfOverlayAction(
                    "JP Party Lead",
                    "AAC Light-heavyweight M4 (Savage)",
                    "消化 クリ済 2滅解散 Game8準拠 頭割りMT組西/ST組東 左から取り抜け D1D2〆 サブジョブOK",
                    false);
            }

            ImGui.Separator();
            ImGui.TextDisabled("Or: /altest <JP>  •  /altest pf <JP>");
            ImGui.EndPopup();
        }
    }

    private void DrawCompactPartyFeed()
    {
        // Reserve exact vertical space needed by the docked Reply footer
        var footerHeight = EstimateFooterHeight();
        var feedHeight = Math.Max(85f, ImGui.GetContentRegionAvail().Y - footerHeight);

        var records = coordinator.GetHistorySnapshot();
        if (ImGui.BeginChild("CompactPartyFeed", new Vector2(0, feedHeight), true))
        {
            if (records.Count == 0)
            {
                ImGui.TextDisabled("Party chat messages appear here.");
                ImGui.TextDisabled("Click [Test] above or run /altest to try solo.");
            }
            else
            {
                foreach (var record in records)
                {
                    DrawCompactChatRow(record);
                }

                if (autoScrollFeed && ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 18f)
                    ImGui.SetScrollHereY(1.0f);
            }
        }
        ImGui.EndChild();
    }

    private void DrawCompactChatRow(ChatRecord record)
    {
        ImGui.PushID((int)record.Id);

        // Action pill on the left so you can click straight down the column without chasing ragged text ends
        if (record.Status == TranslationStatus.None)
        {
            if (ImGui.SmallButton("Tr"))
                _ = Task.Run(() => coordinator.TranslateRecordAsync(record, bypassCache: false, printToChat: config.PrintTranslationToChat));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Translate this message");
        }
        else if (record.Status == TranslationStatus.Pending)
        {
            ImGui.TextDisabled("...");
        }
        else if (record.Status == TranslationStatus.Translated)
        {
            if (ImGui.SmallButton("Re"))
                _ = Task.Run(() => coordinator.TranslateRecordAsync(record, bypassCache: true, printToChat: false));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Re-translate fresh ({(record.FromCache ? record.CacheSource : $"{record.ElapsedMs} ms")})");
        }
        else
        {
            if (ImGui.SmallButton("!"))
                _ = Task.Run(() => coordinator.TranslateRecordAsync(record, bypassCache: true, printToChat: config.PrintTranslationToChat));
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Failed: {record.ErrorMessage} (click to retry)");
        }

        ImGui.SameLine();
        ImGui.TextColored(new Vector4(0.55f, 0.82f, 1.0f, 1.0f), record.SenderName);

        if (record.IsMacroGroup)
        {
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1.0f, 0.80f, 0.35f, 1.0f), $"[{record.LineCount}L]");
        }

        ImGui.SameLine();
        ImGui.TextWrapped(record.OriginalText);

        if (record.Status == TranslationStatus.Translated && !string.IsNullOrWhiteSpace(record.TranslatedText))
        {
            ImGui.Indent(22f);
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.65f, 0.96f, 0.72f, 1.0f));
            ImGui.TextWrapped($"> {record.TranslatedText}");
            ImGui.PopStyleColor();

            if (ImGui.IsItemClicked())
            {
                ImGui.SetClipboardText(record.TranslatedText);
                composerStatus = "Copied translation.";
                composerStatusIsError = false;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Click to copy  •  {(record.FromCache ? record.CacheSource : $"{record.ElapsedMs} ms")}");

            ImGui.Unindent(22f);
        }
        else if (record.Status == TranslationStatus.Failed && !string.IsNullOrWhiteSpace(record.ErrorMessage))
        {
            ImGui.Indent(22f);
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1.0f, 0.45f, 0.45f, 1.0f));
            ImGui.TextWrapped(record.ErrorMessage);
            ImGui.PopStyleColor();
            ImGui.Unindent(22f);
        }

        ImGui.Separator();
        ImGui.PopID();
    }

    private float EstimateFooterHeight()
    {
        var height = 34f; // Input row
        if (!string.IsNullOrWhiteSpace(translatedJapanese))
            height += 32f; // Preview + Send/Copy row
        if (!string.IsNullOrWhiteSpace(backTranslation))
            height += 22f; // Back-translation line
        if (!string.IsNullOrWhiteSpace(composerStatus))
            height += 20f; // Status line
        return height;
    }

    private void DrawCompactReplyFooter()
    {
        // Row 1: Compact EN input + Translate + Tone + Presets popup
        const float buttonsWidth = 148f;
        var inputWidth = Math.Max(110f, ImGui.GetContentRegionAvail().X - buttonsWidth);
        ImGui.SetNextItemWidth(inputWidth);
        var pressedEnter = ImGui.InputTextWithHint(
            "##CompactReplyInput",
            $"Reply ({config.UserLanguage.ToUpperInvariant()} → JP) + Enter...",
            ref outgoingInput,
            400,
            ImGuiInputTextFlags.EnterReturnsTrue);

        ImGui.SameLine();
        ImGui.BeginDisabled(isTranslatingOutgoing || string.IsNullOrWhiteSpace(outgoingInput));
        if (ImGui.Button(isTranslatingOutgoing ? "..." : "→JP")
            || (pressedEnter && !isTranslatingOutgoing && !string.IsNullOrWhiteSpace(outgoingInput)))
        {
            StartOutgoingTranslation(bypassCache: false);
        }
        ImGui.EndDisabled();

        ImGui.SameLine();
        var isPolite = config.DefaultReplyTone == ReplyTone.Polite;
        if (ImGui.Button(isPolite ? "Polite" : "Short"))
        {
            config.DefaultReplyTone = isPolite ? ReplyTone.CasualShort : ReplyTone.Polite;
            config.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Toggle JP reply tone: Polite (です/ます) vs Casual/Short");

        ImGui.SameLine();
        DrawPresetsPopupButton();

        // Row 2: Compact Japanese Preview + Send/Copy (only shown when ready)
        if (!string.IsNullOrWhiteSpace(translatedJapanese))
        {
            var byteCount = TextFilterHelper.GetUtf8ByteCount(translatedJapanese);
            var fits = byteCount <= TextFilterHelper.MaxPartyChatUtf8Bytes;

            var previewButtonsWidth = config.EnableDirectPartySend ? 126f : 72f;
            ImGui.SetNextItemWidth(Math.Max(100f, ImGui.GetContentRegionAvail().X - previewButtonsWidth));
            ImGui.InputText("##CompactJpPreview", ref translatedJapanese, 500);

            ImGui.SameLine();
            if (config.EnableDirectPartySend)
            {
                ImGui.BeginDisabled(!fits || isSendingOutgoing);
                if (ImGui.Button(isSendingOutgoing ? "..." : "Send /p"))
                    SendCurrentJapaneseToParty();
                ImGui.EndDisabled();
                if (!fits && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip($"Too long for /p ({byteCount}/{TextFilterHelper.MaxPartyChatUtf8Bytes} UTF-8 bytes)");
                ImGui.SameLine();
            }

            if (ImGui.Button("Copy"))
            {
                var safeCopy = TextFilterHelper.SanitizeOutgoingChatText(translatedJapanese, stripLeadingSlash: true);
                ImGui.SetClipboardText(safeCopy);
                composerStatus = "Copied JP to clipboard.";
                composerStatusIsError = false;
            }

            ImGui.SameLine();
            if (ImGui.Button("X##ClearPreview"))
            {
                outgoingInput = string.Empty;
                translatedJapanese = string.Empty;
                backTranslation = string.Empty;
                composerStatus = string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(backTranslation))
            {
                ImGui.PushStyleColor(
                    ImGuiCol.Text,
                    fits ? new Vector4(0.75f, 0.85f, 1.0f, 1.0f) : new Vector4(1.0f, 0.45f, 0.45f, 1.0f));
                ImGui.TextWrapped($"Check: {backTranslation}  ({byteCount}/{TextFilterHelper.MaxPartyChatUtf8Bytes}B)");
                ImGui.PopStyleColor();
            }
        }

        if (!string.IsNullOrWhiteSpace(composerStatus))
        {
            ImGui.PushStyleColor(
                ImGuiCol.Text,
                composerStatusIsError ? new Vector4(1.0f, 0.45f, 0.45f, 1.0f) : new Vector4(0.65f, 0.95f, 0.7f, 1.0f));
            ImGui.TextWrapped(composerStatus);
            ImGui.PopStyleColor();
        }
    }

    private void DrawPresetsPopupButton()
    {
        if (ImGui.Button("PF"))
            ImGui.OpenPopup("QuickPresetsPopup");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Quick PF Reply Presets (0 API calls)");

        if (ImGui.BeginPopup("QuickPresetsPopup"))
        {
            ImGui.TextDisabled("Quick PF Replies (0 API cost):");
            for (var i = 0; i < config.QuickReplyPresets.Count; i++)
            {
                var preset = config.QuickReplyPresets[i];
                var label = string.IsNullOrWhiteSpace(preset.Label) ? $"Preset {i + 1}" : preset.Label;
                if (ImGui.MenuItem($"{label}##qp_{i}"))
                {
                    outgoingInput = preset.SourceText;
                    translatedJapanese = preset.JapaneseText;
                    backTranslation = preset.SourceText;
                    composerStatus = "Loaded preset (0 API calls).";
                    composerStatusIsError = false;
                }

                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"{preset.JapaneseText}\n({preset.SourceText})");
            }
            ImGui.EndPopup();
        }
    }

    private void StartOutgoingTranslation(bool bypassCache)
    {
        if (isTranslatingOutgoing || string.IsNullOrWhiteSpace(outgoingInput))
            return;

        isTranslatingOutgoing = true;
        composerStatus = "Translating...";
        composerStatusIsError = false;
        var inputSnapshot = outgoingInput;
        var tone = config.DefaultReplyTone;
        var backCheck = config.IncludeBackTranslation;

        _ = Task.Run(async () =>
        {
            var result = await coordinator.TranslateOutgoingAsync(
                inputSnapshot,
                tone,
                backCheck,
                bypassCache).ConfigureAwait(false);

            uiThreadActions.Enqueue(() =>
            {
                isTranslatingOutgoing = false;
                if (result.IsSuccess)
                {
                    translatedJapanese = result.TranslatedText;
                    backTranslation = result.BackTranslation ?? string.Empty;
                    composerStatus = result.FromCache
                        ? $"Ready ({result.CacheSource})"
                        : $"Ready ({result.ElapsedMs} ms)";
                    composerStatusIsError = false;
                }
                else
                {
                    composerStatus = result.ErrorMessage ?? "Translation failed.";
                    composerStatusIsError = true;
                }
            });
        });
    }

    private void SendCurrentJapaneseToParty()
    {
        if (isSendingOutgoing || string.IsNullOrWhiteSpace(translatedJapanese))
            return;

        isSendingOutgoing = true;
        var textToSend = translatedJapanese;
        _ = Task.Run(async () =>
        {
            var (ok, msg) = await chatSender.SendToPartyAsync(textToSend).ConfigureAwait(false);
            uiThreadActions.Enqueue(() =>
            {
                isSendingOutgoing = false;
                composerStatus = msg;
                composerStatusIsError = !ok;
                if (ok && config.ClearComposerAfterSend)
                {
                    outgoingInput = string.Empty;
                    translatedJapanese = string.Empty;
                    backTranslation = string.Empty;
                }
            });
        });
    }
}
