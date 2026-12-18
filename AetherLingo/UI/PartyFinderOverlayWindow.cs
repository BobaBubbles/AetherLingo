using System.Collections.Concurrent;
using System.Numerics;
using AetherLingo.Chat;
using AetherLingo.Models;
using AetherLingo.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace AetherLingo.UI;

/// <summary>
/// Compact overlay that docks cleanly next to FFXIV's Party Finder Detail window (`LookingForGroupDetail`)
/// for instant 1-click (or automatic) PF description translation backed by AetherLingo's cache.
/// Also supports displaying right-clicked PF listings or solo `/altest pf` simulations.
/// </summary>
public sealed class PartyFinderOverlayWindow : Window
{
    private readonly Configuration config;
    private readonly PartyFinderTracker tracker;
    private readonly TranslationCoordinator coordinator;
    private readonly ConcurrentQueue<Action> uiActions = new();

    private string activeLeader = string.Empty;
    private string activeDuty = string.Empty;
    private string activeDescription = string.Empty;
    private bool activeHasJapanese;

    private TranslationStatus status = TranslationStatus.None;
    private string translatedText = string.Empty;
    private string metaText = string.Empty;
    private string errorText = string.Empty;
    private string copyNotice = string.Empty;

    private bool isManualPinMode;
    private int requestVersion;

    public PartyFinderOverlayWindow(
        Configuration config,
        PartyFinderTracker tracker,
        TranslationCoordinator coordinator)
        : base("AetherLingo PF###AetherLingoPfOverlay", ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.AlwaysAutoResize)
    {
        this.config = config;
        this.tracker = tracker;
        this.coordinator = coordinator;

        RespectCloseHotkey = false;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(320, 80),
            MaximumSize = new Vector2(480, 400),
        };
    }

    /// <summary>
    /// Displays and translates a specific PF description (from PF right-click context menu or `/altest pf`).
    /// </summary>
    public void ShowAndTranslateListing(string leaderName, string dutyName, string description, bool printToChat = false)
    {
        isManualPinMode = true;
        IsOpen = true;
        PositionCondition = ImGuiCond.FirstUseEver;

        SetActiveListing(leaderName, dutyName, description, TextFilterHelper.ContainsJapanese(description));
        StartTranslation(bypassCache: false, printToChat: printToChat);
    }

    public override void PreOpenCheck()
    {
        if (!config.Enabled || !config.EnablePfOverlay)
        {
            if (!isManualPinMode)
                IsOpen = false;
            return;
        }

        var detail = tracker.ReadOpenDetailWindow();
        if (detail.IsOpen)
        {
            isManualPinMode = false;

            // Only show if there is an actual description (and Japanese if filter enabled)
            var hasDesc = !string.IsNullOrWhiteSpace(detail.Description);
            var passesLangFilter = !config.SkipNonJapaneseIncoming
                                   || !config.ServerLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase)
                                   || detail.HasJapanese;

            if (!hasDesc || !passesLangFilter)
            {
                IsOpen = false;
                return;
            }

            IsOpen = true;
            AnchorToDetailAddon(detail.AddonPos, detail.AddonSize);

            if (!string.Equals(activeDescription, detail.Description, StringComparison.Ordinal))
            {
                SetActiveListing(detail.LeaderName, detail.DutyName, detail.Description, detail.HasJapanese);

                // Automatically translate if enabled AND not already satisfied from memory cache
                if (config.AutoTranslatePfDetail && status == TranslationStatus.None)
                    StartTranslation(bypassCache: false, printToChat: config.PrintPfTranslationToChat);
            }
        }
        else if (!isManualPinMode)
        {
            IsOpen = false;
            activeDescription = string.Empty;
        }
    }

    public override void OnClose()
    {
        isManualPinMode = false;
    }

    private void AnchorToDetailAddon(Vector2 addonPos, Vector2 addonSize)
    {
        var viewport = ImGui.GetMainViewport();
        var vpPos = viewport.Pos;
        var vpSize = viewport.Size;

        // Dock directly underneath the PF Detail window if room allows; otherwise dock to its right or left
        var desiredX = addonPos.X;
        var desiredY = addonPos.Y + addonSize.Y + 6f;

        if (desiredY + 170f > vpPos.Y + vpSize.Y)
        {
            // Place to the right of PF Detail, or left if near right screen edge
            desiredY = addonPos.Y;
            desiredX = addonPos.X + addonSize.X + 8f;
            if (desiredX + 380f > vpPos.X + vpSize.X)
                desiredX = Math.Max(vpPos.X + 8f, addonPos.X - 390f);
        }

        Position = new Vector2(
            Math.Clamp(desiredX, vpPos.X + 6f, vpPos.X + vpSize.X - 330f),
            Math.Clamp(desiredY, vpPos.Y + 6f, vpPos.Y + vpSize.Y - 120f));
        PositionCondition = ImGuiCond.Always;
    }

    private void SetActiveListing(string leader, string duty, string description, bool hasJapanese)
    {
        activeLeader = leader;
        activeDuty = duty;
        activeDescription = description;
        activeHasJapanese = hasJapanese;
        copyNotice = string.Empty;
        errorText = string.Empty;

        // Check memory cache synchronously for instant 0ms display on revisited PF listings!
        if (coordinator.TryGetCachedPfTranslation(description, out var cached))
        {
            status = TranslationStatus.Translated;
            translatedText = cached.TranslatedText;
            metaText = cached.CacheSource;
        }
        else
        {
            status = TranslationStatus.None;
            translatedText = string.Empty;
            metaText = string.Empty;
        }
    }

    public override void Draw()
    {
        while (uiActions.TryDequeue(out var pending))
            pending();

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(5f, 4f));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(5f, 3f));

        try
        {
            var headerLabel = !string.IsNullOrWhiteSpace(activeDuty)
                ? activeDuty
                : !string.IsNullOrWhiteSpace(activeLeader) ? activeLeader : "Party Finder";

            ImGui.TextColored(new Vector4(0.55f, 0.82f, 1.0f, 1.0f), headerLabel);
            if (!string.IsNullOrWhiteSpace(activeLeader) && !string.Equals(headerLabel, activeLeader, StringComparison.Ordinal))
            {
                ImGui.SameLine();
                ImGui.TextDisabled($"({activeLeader})");
            }

            // Right-side quick controls
            var autoPf = config.AutoTranslatePfDetail;
            if (ImGui.Checkbox("Auto##PfAuto", ref autoPf))
            {
                config.AutoTranslatePfDetail = autoPf;
                config.Save();
                if (autoPf && status == TranslationStatus.None && !string.IsNullOrWhiteSpace(activeDescription))
                    StartTranslation(bypassCache: false, printToChat: config.PrintPfTranslationToChat);
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Automatically translate Japanese PF descriptions when you open a listing");

            ImGui.SameLine();
            ImGui.BeginDisabled(status == TranslationStatus.Pending || string.IsNullOrWhiteSpace(activeDescription));
            if (ImGui.SmallButton(status == TranslationStatus.Translated ? "Fresh" : "Translate PF"))
                StartTranslation(bypassCache: status == TranslationStatus.Translated, printToChat: config.PrintPfTranslationToChat);
            ImGui.EndDisabled();

            if (status == TranslationStatus.Translated && !string.IsNullOrWhiteSpace(translatedText))
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("Copy"))
                {
                    ImGui.SetClipboardText(translatedText);
                    copyNotice = "Copied!";
                }
            }

            if (isManualPinMode)
            {
                ImGui.SameLine();
                if (ImGui.SmallButton("Close"))
                {
                    isManualPinMode = false;
                    IsOpen = false;
                }
            }

            ImGui.Separator();

            // Original PF description (muted, compact wrap)
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + 420f);
            ImGui.TextDisabled(activeDescription);

            ImGui.Spacing();

            switch (status)
            {
                case TranslationStatus.None:
                    ImGui.TextDisabled("Click [Translate PF] (or check Auto) to translate this listing.");
                    break;

                case TranslationStatus.Pending:
                    ImGui.TextDisabled("Translating PF description...");
                    break;

                case TranslationStatus.Translated:
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.65f, 0.96f, 0.72f, 1.0f));
                    ImGui.TextUnformatted(translatedText);
                    ImGui.PopStyleColor();

                    if (!string.IsNullOrWhiteSpace(metaText) || !string.IsNullOrWhiteSpace(copyNotice))
                    {
                        var footer = string.IsNullOrWhiteSpace(copyNotice)
                            ? metaText
                            : $"{metaText}  •  {copyNotice}";
                        ImGui.TextDisabled(footer);
                    }
                    break;

                case TranslationStatus.Failed:
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1.0f, 0.45f, 0.45f, 1.0f));
                    ImGui.TextUnformatted($"Error: {errorText}");
                    ImGui.PopStyleColor();
                    break;
            }

            ImGui.PopTextWrapPos();
        }
        finally
        {
            ImGui.PopStyleVar(2);
        }
    }

    private void StartTranslation(bool bypassCache, bool printToChat)
    {
        var descSnapshot = activeDescription;
        var dutySnapshot = activeDuty;
        var leaderSnapshot = activeLeader;
        if (string.IsNullOrWhiteSpace(descSnapshot))
            return;

        var version = Interlocked.Increment(ref requestVersion);
        status = TranslationStatus.Pending;
        errorText = string.Empty;
        copyNotice = string.Empty;

        _ = Task.Run(async () =>
        {
            var result = await coordinator.TranslatePfDescriptionAsync(
                descSnapshot,
                dutySnapshot,
                leaderSnapshot,
                bypassCache,
                printToChat).ConfigureAwait(false);

            // Ignore stale responses if the user already clicked another PF listing
            if (version != Volatile.Read(ref requestVersion))
                return;

            uiActions.Enqueue(() =>
            {
                if (version != Volatile.Read(ref requestVersion))
                    return;

                if (result.IsSuccess)
                {
                    translatedText = result.TranslatedText;
                    metaText = result.FromCache ? result.CacheSource : $"{result.ElapsedMs} ms";
                    status = TranslationStatus.Translated;
                }
                else
                {
                    errorText = result.ErrorMessage ?? "PF translation failed.";
                    status = TranslationStatus.Failed;
                }
            });
        });
    }
}
