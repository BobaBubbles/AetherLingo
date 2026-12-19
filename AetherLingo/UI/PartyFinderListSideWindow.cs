using System.Collections.Concurrent;
using System.Numerics;
using AetherLingo.Chat;
using AetherLingo.Services;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace AetherLingo.UI;

/// <summary>
/// Scroll-synced Party Finder side panel that docks flush beside FFXIV's Party Finder (`LookingForGroup`)
/// in BOTH Normal and Compact views. Each translated row locks 1:1 to its matching native PF row's
/// screen Y bounds as the user scrolls, using 1-call batch translation + memory caching + scroll debounce.
/// </summary>
public sealed class PartyFinderListSideWindow : Window
{
    private readonly Configuration config;
    private readonly PartyFinderTracker tracker;
    private readonly TranslationCoordinator coordinator;
    private readonly ConcurrentQueue<Action> uiActions = new();

    private ActivePfListState? currentState;

    // Scroll debounce & batch state
    private string lastUntranslatedFingerprint = string.Empty;
    private DateTimeOffset lastFingerprintChangeUtc = DateTimeOffset.MinValue;
    private DateTimeOffset lastErrorCooldownUntilUtc = DateTimeOffset.MinValue;
    private bool isBatchRunning;
    private bool isDraggingWidth;
    private float dragStartMouseX;
    private float dragStartWidth;
    private string statusMessage = string.Empty;
    private bool statusIsError;

    public PartyFinderListSideWindow(
        Configuration config,
        PartyFinderTracker tracker,
        TranslationCoordinator coordinator)
        : base(
            "AetherLingo PF List###AetherLingoPfListSide",
            ImGuiWindowFlags.NoTitleBar
            | ImGuiWindowFlags.NoMove
            | ImGuiWindowFlags.NoResize
            | ImGuiWindowFlags.NoCollapse
            | ImGuiWindowFlags.NoFocusOnAppearing
            | ImGuiWindowFlags.NoScrollbar
            | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.config = config;
        this.tracker = tracker;
        this.coordinator = coordinator;

        RespectCloseHotkey = false;
        BgAlpha = 0.88f;
    }

    public override void PreOpenCheck()
    {
        if (!config.Enabled || !config.EnablePfListSidePanel)
        {
            IsOpen = false;
            currentState = null;
            return;
        }

        var state = tracker.ReadOpenPfListWindow();
        if (!state.IsOpen)
        {
            IsOpen = false;
            currentState = null;
            lastUntranslatedFingerprint = string.Empty;
            return;
        }

        currentState = state;
        IsOpen = true;

        var viewport = ImGui.GetMainViewport();
        var vpPos = viewport.Pos;
        var vpSize = viewport.Size;

        if (config.PfListSidePanelCollapsed)
        {
            const float miniWidth = 64f;
            const float miniHeight = 28f;
            var miniX = state.AddonPos.X + state.AddonSize.X + 4f;
            if (miniX + miniWidth > vpPos.X + vpSize.X - 6f)
                miniX = Math.Max(vpPos.X + 6f, state.AddonPos.X - miniWidth - 4f);

            Position = new Vector2(miniX, state.AddonPos.Y);
            PositionCondition = ImGuiCond.Always;
            Size = new Vector2(miniWidth, miniHeight);
            SizeCondition = ImGuiCond.Always;
            return;
        }

        var panelWidth = Math.Clamp(config.PfListSidePanelWidth, 260f, 700f);

        // Dock flush to the right of Party Finder; auto-flip to left if near monitor right edge
        var desiredX = state.AddonPos.X + state.AddonSize.X + 4f;
        if (desiredX + panelWidth > vpPos.X + vpSize.X - 6f)
        {
            var maxRightFit = (vpPos.X + vpSize.X - 6f) - desiredX;
            if (maxRightFit >= 280f)
            {
                panelWidth = maxRightFit;
            }
            else
            {
                desiredX = Math.Max(vpPos.X + 6f, state.AddonPos.X - panelWidth - 4f);
            }
        }

        Position = new Vector2(desiredX, state.AddonPos.Y);
        PositionCondition = ImGuiCond.Always;

        Size = new Vector2(panelWidth, Math.Max(180f, state.AddonSize.Y));
        SizeCondition = ImGuiCond.Always;
    }

    public override void Draw()
    {
        while (uiActions.TryDequeue(out var pending))
            pending();

        var state = currentState;
        if (state is null || !state.IsOpen)
            return;

        if (config.PfListSidePanelCollapsed)
        {
            DrawMinimizedTab();
            return;
        }

        var winPos = ImGui.GetWindowPos();
        var winSize = ImGui.GetWindowSize();
        var drawList = ImGui.GetWindowDrawList();

        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(5f, 3f));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(5f, 2f));

        try
        {
            // Analyze visible rows once for header counts & auto-batch scheduling
            var untranslatedVisible = new List<string>();
            var cachedCount = 0;
            var jpRowCount = 0;
            var missingMetadataCount = 0;

            foreach (var row in state.VisibleRows)
            {
                if (row.Snapshot is null)
                {
                    missingMetadataCount++;
                    continue;
                }

                if (string.IsNullOrWhiteSpace(row.Snapshot.Description))
                    continue;

                var needsJpCheck = config.SkipNonJapaneseIncoming
                                   && config.ServerLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase);
                if (needsJpCheck && !row.Snapshot.HasJapanese)
                    continue;

                jpRowCount++;
                if (coordinator.TryGetCachedPfTranslation(row.Snapshot.Description, out _))
                {
                    cachedCount++;
                }
                else if (!coordinator.IsPfDescriptionInFlight(row.Snapshot.Description))
                {
                    untranslatedVisible.Add(row.Snapshot.Description);
                }
            }

            HandleAutoBatchDebounce(state, untranslatedVisible);

            // Header bar (above the PF list rows)
            DrawSidePanelHeader(state, jpRowCount, cachedCount, missingMetadataCount, untranslatedVisible);

            // Separator aligned right at ListTop
            var listClipMin = new Vector2(winPos.X + 4f, Math.Max(winPos.Y + 46f, state.ListTop));
            var listClipMax = new Vector2(winPos.X + winSize.X - 4f, Math.Min(winPos.Y + winSize.Y - 6f, state.ListBottom));

            drawList.AddLine(
                new Vector2(winPos.X + 6f, listClipMin.Y - 1f),
                new Vector2(winPos.X + winSize.X - 6f, listClipMin.Y - 1f),
                ImGui.GetColorU32(new Vector4(0.65f, 0.58f, 0.45f, 0.45f)));

            if (listClipMax.Y <= listClipMin.Y)
                return;

            ImGui.PushClipRect(listClipMin, listClipMax, true);

            if (state.VisibleRows.Count == 0)
            {
                ImGui.SetCursorScreenPos(new Vector2(listClipMin.X + 6f, listClipMin.Y + 8f));
                ImGui.TextDisabled("No PF listings visible on this tab.");
            }
            else
            {
                DrawAlignedRows(state, drawList, listClipMin, listClipMax);
            }

            ImGui.PopClipRect();

            // Drag right border to resize panel width smoothly without breaking vertical PF alignment
            HandleWidthDragResize(winPos, winSize, drawList);
        }
        finally
        {
            ImGui.PopStyleVar(2);
        }
    }

    private void HandleWidthDragResize(Vector2 winPos, Vector2 winSize, ImDrawListPtr drawList)
    {
        var edgeMin = new Vector2(winPos.X + winSize.X - 7f, winPos.Y);
        var edgeMax = new Vector2(winPos.X + winSize.X + 2f, winPos.Y + winSize.Y);
        var mousePos = ImGui.GetMousePos();
        var hoveringEdge = mousePos.X >= edgeMin.X && mousePos.X <= edgeMax.X
                           && mousePos.Y >= edgeMin.Y && mousePos.Y <= edgeMax.Y
                           && ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);

        if (hoveringEdge || isDraggingWidth)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);
            drawList.AddLine(
                new Vector2(winPos.X + winSize.X - 2f, winPos.Y + 4f),
                new Vector2(winPos.X + winSize.X - 2f, winPos.Y + winSize.Y - 4f),
                ImGui.GetColorU32(new Vector4(0.55f, 0.85f, 1.0f, 0.75f)),
                2f);
        }

        if (hoveringEdge && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            isDraggingWidth = true;
            dragStartMouseX = mousePos.X;
            dragStartWidth = config.PfListSidePanelWidth;
        }

        if (isDraggingWidth)
        {
            if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                var delta = mousePos.X - dragStartMouseX;
                config.PfListSidePanelWidth = Math.Clamp(dragStartWidth + delta, 260f, 700f);
            }
            else
            {
                isDraggingWidth = false;
                config.Save();
            }
        }
    }

    private void DrawMinimizedTab()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(6f, 2f));
        try
        {
            if (ImGui.SmallButton("AL +##ExpandPfPanel"))
            {
                config.PfListSidePanelCollapsed = false;
                config.Save();
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Expand AetherLingo PF Translator\nRight-click to hide completely");

            if (ImGui.BeginPopupContextItem("PfMinimizedTabContext"))
            {
                if (ImGui.MenuItem("Expand PF Panel"))
                {
                    config.PfListSidePanelCollapsed = false;
                    config.Save();
                }
                if (ImGui.MenuItem("Hide completely (re-enable via /al pf or Settings)"))
                {
                    config.EnablePfListSidePanel = false;
                    config.Save();
                }
                ImGui.EndPopup();
            }
        }
        finally
        {
            ImGui.PopStyleVar();
        }
    }

    private void DrawSidePanelHeader(
        ActivePfListState state,
        int jpRowCount,
        int cachedCount,
        int missingMetadataCount,
        List<string> untranslatedVisible)
    {
        var modeBadge = state.IsCompactView ? "Compact" : "Normal";
        ImGui.TextColored(new Vector4(0.55f, 0.85f, 1.0f, 1.0f), $"AetherLingo PF ({modeBadge})");

        ImGui.SameLine();
        ImGui.BeginDisabled(isBatchRunning || untranslatedVisible.Count == 0);
        if (ImGui.SmallButton(isBatchRunning ? "..." : "All"))
            TriggerBatchTranslation(untranslatedVisible, bypassCache: false);
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Translate all visible untranslated JP rows in 1 batch");

        ImGui.SameLine();
        var auto = config.AutoTranslatePfList;
        if (ImGui.Checkbox("Auto##PfListAuto", ref auto))
        {
            config.AutoTranslatePfList = auto;
            config.Save();
            if (auto)
                lastErrorCooldownUntilUtc = DateTimeOffset.MinValue;
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Optional: automatically batch-translate all visible rows when scrolling pauses");

        ImGui.SameLine();
        ImGui.BeginDisabled(isBatchRunning || cachedCount == 0);
        if (ImGui.SmallButton("Fresh"))
        {
            var cachedVisibleJp = state.VisibleRows
                .Where(r => r.Snapshot is not null
                            && !string.IsNullOrWhiteSpace(r.Snapshot.Description)
                            && r.Snapshot.HasJapanese
                            && coordinator.TryGetCachedPfTranslation(r.Snapshot.Description, out _))
                .Select(r => r.Snapshot!.Description)
                .ToList();
            TriggerBatchTranslation(cachedVisibleJp, bypassCache: true);
        }
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Re-translate already translated visible rows fresh");

        // Minimize button pinned to the right edge of the header (state persisted in config)
        var minBtnWidth = 22f;
        var targetX = ImGui.GetWindowContentRegionMax().X - minBtnWidth;
        if (targetX > ImGui.GetCursorPosX() + 4f)
            ImGui.SameLine(targetX);
        else
            ImGui.SameLine();

        if (ImGui.SmallButton("-##MinimizePfPanel"))
        {
            config.PfListSidePanelCollapsed = true;
            config.Save();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("Minimize PF panel (remembered)\nRight-click to hide completely");

        if (ImGui.BeginPopupContextItem("PfMinimizeContext"))
        {
            if (ImGui.MenuItem("Minimize to tab"))
            {
                config.PfListSidePanelCollapsed = true;
                config.Save();
            }
            if (ImGui.MenuItem("Hide completely (re-enable via /al pf or Settings)"))
            {
                config.EnablePfListSidePanel = false;
                config.Save();
            }
            ImGui.EndPopup();
        }

        // Compact status sub-line
        if (missingMetadataCount > 0 && missingMetadataCount == state.VisibleRows.Count)
        {
            ImGui.TextColored(new Vector4(1.0f, 0.82f, 0.4f, 1.0f), "Click PF Refresh once to sync listing text.");
        }
        else if (isBatchRunning)
        {
            ImGui.TextDisabled($"Translating... ({cachedCount}/{jpRowCount} saved)");
        }
        else if (!string.IsNullOrWhiteSpace(statusMessage))
        {
            ImGui.TextColored(
                statusIsError ? new Vector4(1.0f, 0.45f, 0.45f, 1.0f) : new Vector4(0.65f, 0.95f, 0.72f, 1.0f),
                statusMessage);
        }
        else
        {
            ImGui.TextDisabled($"Click row • {cachedCount}/{jpRowCount} saved • Drag right edge");
        }
    }

    private void DrawAlignedRows(
        ActivePfListState state,
        ImDrawListPtr drawList,
        Vector2 listClipMin,
        Vector2 listClipMax)
    {
        var evenBg = ImGui.GetColorU32(new Vector4(0.14f, 0.14f, 0.16f, 0.55f));
        var oddBg = ImGui.GetColorU32(new Vector4(0.19f, 0.19f, 0.22f, 0.55f));
        var hoverBg = ImGui.GetColorU32(new Vector4(0.28f, 0.34f, 0.42f, 0.72f));
        var sepCol = ImGui.GetColorU32(new Vector4(0.45f, 0.45f, 0.50f, 0.28f));

        var mousePos = ImGui.GetMousePos();
        var windowHovered = ImGui.IsWindowHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem);

        foreach (var row in state.VisibleRows)
        {
            var rowMin = new Vector2(listClipMin.X, row.RowTop);
            var rowMax = new Vector2(listClipMax.X, row.RowBottom);

            // Clamped hit-test rect respects the PF list top/bottom clip edge
            var hitMin = new Vector2(rowMin.X, Math.Max(rowMin.Y, listClipMin.Y));
            var hitMax = new Vector2(rowMax.X, Math.Min(rowMax.Y, listClipMax.Y));

            var isRowHovered = windowHovered
                               && hitMax.Y > hitMin.Y
                               && mousePos.X >= hitMin.X && mousePos.X <= hitMax.X
                               && mousePos.Y >= hitMin.Y && mousePos.Y <= hitMax.Y;

            var bgColor = isRowHovered ? hoverBg : (row.LogicalIndex % 2 == 0 ? evenBg : oddBg);
            drawList.AddRectFilled(rowMin, rowMax, bgColor);
            drawList.AddLine(new Vector2(rowMin.X, rowMax.Y - 1f), new Vector2(rowMax.X, rowMax.Y - 1f), sepCol);

            // Per-row clip rect guarantees text never overflows into adjacent rows in Compact view
            ImGui.PushClipRect(hitMin, hitMax, true);
            ImGui.PushID(row.LogicalIndex);

            var padX = 7f;
            var textTopY = state.IsCompactView
                ? row.RowTop + Math.Max(1f, (row.RowHeight - ImGui.GetTextLineHeight()) * 0.5f)
                : row.RowTop + 4f;
            var wrapWidth = Math.Max(80f, (rowMax.X - rowMin.X) - padX * 2f);

            ImGui.SetCursorScreenPos(new Vector2(rowMin.X + padX, textTopY));

            string? tooltipTranslated = null;
            string? tooltipMeta = null;

            if (row.Snapshot is null)
            {
                ImGui.TextDisabled("— (Refresh PF to sync)");
            }
            else if (string.IsNullOrWhiteSpace(row.Snapshot.Description))
            {
                ImGui.TextDisabled("— (No description)");
            }
            else
            {
                var snap = row.Snapshot;
                var skipNonJp = config.SkipNonJapaneseIncoming
                                && config.ServerLanguage.StartsWith("ja", StringComparison.OrdinalIgnoreCase);

                if (skipNonJp && !snap.HasJapanese)
                {
                    RenderRowText(snap.Description, state.IsCompactView, wrapWidth, row.RowHeight, rowMax, drawList, new Vector4(0.68f, 0.70f, 0.74f, 0.9f));
                }
                else if (coordinator.TryGetCachedPfTranslation(snap.Description, out var cached))
                {
                    tooltipTranslated = cached.TranslatedText;
                    tooltipMeta = cached.CacheSource;
                    RenderRowText(cached.TranslatedText, state.IsCompactView, wrapWidth, row.RowHeight, rowMax, drawList, new Vector4(0.72f, 0.97f, 0.78f, 1.0f));

                    if (isRowHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
                    {
                        ImGui.SetClipboardText(cached.TranslatedText);
                        statusMessage = "Copied PF translation!";
                        statusIsError = false;
                    }
                }
                else if (coordinator.IsPfDescriptionInFlight(snap.Description))
                {
                    ImGui.TextDisabled("Translating...");
                }
                else
                {
                    // Clean per-row button — zero clutter and zero API calls until clicked; stays saved in memory afterward
                    var btnLabel = state.IsCompactView ? "Tr" : "Translate";
                    if (ImGui.SmallButton(btnLabel))
                        TriggerSingleRowTranslation(snap);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip("Translate this PF listing and keep it saved here");
                }
            }

            ImGui.PopID();
            ImGui.PopClipRect();

            // Full unwrapped hover tooltip (especially awesome in Compact View where rows are 1 line tall!)
            if (isRowHovered && row.Snapshot is not null && !string.IsNullOrWhiteSpace(row.Snapshot.Description))
            {
                ImGui.BeginTooltip();
                ImGui.PushTextWrapPos(420f);

                if (!string.IsNullOrWhiteSpace(row.Snapshot.DutyName))
                    ImGui.TextColored(new Vector4(0.55f, 0.85f, 1.0f, 1.0f), $"{row.Snapshot.DutyName}  ({row.Snapshot.LeaderName})");
                else if (!string.IsNullOrWhiteSpace(row.Snapshot.LeaderName))
                    ImGui.TextColored(new Vector4(0.55f, 0.85f, 1.0f, 1.0f), row.Snapshot.LeaderName);

                ImGui.Separator();

                if (!string.IsNullOrWhiteSpace(tooltipTranslated))
                {
                    ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.70f, 0.97f, 0.76f, 1.0f));
                    ImGui.TextUnformatted(tooltipTranslated);
                    ImGui.PopStyleColor();
                    ImGui.Spacing();
                }

                ImGui.TextDisabled(row.Snapshot.Description);

                if (!string.IsNullOrWhiteSpace(tooltipMeta))
                {
                    ImGui.Spacing();
                    ImGui.TextDisabled($"{tooltipMeta}  •  Click row to copy");
                }

                ImGui.PopTextWrapPos();
                ImGui.EndTooltip();
            }
        }
    }

    private static void RenderRowText(
        string text,
        bool isCompact,
        float wrapWidth,
        float rowHeight,
        Vector2 rowMax,
        ImDrawListPtr drawList,
        Vector4 color)
    {
        var overflowed = false;
        ImGui.PushStyleColor(ImGuiCol.Text, color);

        if (isCompact)
        {
            var singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
            var lineWidth = ImGui.CalcTextSize(singleLine).X;
            var scale = 1.0f;
            if (lineWidth > wrapWidth)
            {
                scale = lineWidth * 0.86f <= wrapWidth ? 0.86f : 0.84f;
                overflowed = lineWidth * scale > wrapWidth;
            }

            if (scale < 0.99f)
                ImGui.SetWindowFontScale(scale);

            ImGui.TextUnformatted(singleLine);

            if (scale < 0.99f)
                ImGui.SetWindowFontScale(1.0f);
        }
        else
        {
            var availH = Math.Max(14f, rowHeight - 6f);
            var scale = 1.0f;
            var needed100 = ImGui.CalcTextSize(text, false, wrapWidth).Y;

            if (needed100 > availH)
            {
                var needed88 = ImGui.CalcTextSize(text, false, wrapWidth / 0.88f).Y * 0.88f;
                if (needed88 <= availH)
                {
                    scale = 0.88f;
                }
                else
                {
                    var needed78 = ImGui.CalcTextSize(text, false, wrapWidth / 0.78f).Y * 0.78f;
                    scale = 0.78f;
                    overflowed = needed78 > availH;
                }
            }

            if (scale < 0.99f)
                ImGui.SetWindowFontScale(scale);

            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + wrapWidth);
            ImGui.TextUnformatted(text);
            ImGui.PopTextWrapPos();

            if (scale < 0.99f)
                ImGui.SetWindowFontScale(1.0f);
        }

        ImGui.PopStyleColor();

        // Subtle overflow pill at bottom-right when even scaled text exceeds the row (hover for full text)
        if (overflowed)
        {
            var badgeBg = ImGui.GetColorU32(new Vector4(0.10f, 0.12f, 0.15f, 0.92f));
            var badgeFg = ImGui.GetColorU32(new Vector4(1.0f, 0.85f, 0.45f, 1.0f));
            var badgeMin = new Vector2(rowMax.X - 24f, rowMax.Y - 16f);
            var badgeMax = new Vector2(rowMax.X - 2f, rowMax.Y - 2f);
            drawList.AddRectFilled(badgeMin, badgeMax, badgeBg, 3f);
            drawList.AddText(new Vector2(badgeMin.X + 4f, badgeMin.Y - 1f), badgeFg, "...");
        }
    }

    private void HandleAutoBatchDebounce(ActivePfListState state, List<string> untranslatedVisible)
    {
        if (!config.AutoTranslatePfList || isBatchRunning || untranslatedVisible.Count == 0)
        {
            if (untranslatedVisible.Count == 0)
                lastUntranslatedFingerprint = string.Empty;
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (now < lastErrorCooldownUntilUtc)
            return;

        var fingerprint = string.Join(
            ",",
            state.VisibleRows
                .Where(r => r.Snapshot is not null && untranslatedVisible.Contains(r.Snapshot.Description))
                .Select(r => r.ListingId));

        if (!string.Equals(fingerprint, lastUntranslatedFingerprint, StringComparison.Ordinal))
        {
            lastUntranslatedFingerprint = fingerprint;
            lastFingerprintChangeUtc = now;
            return;
        }

        var debounceMs = Math.Clamp(config.PfScrollDebounceMs, 100, 1500);
        if ((now - lastFingerprintChangeUtc).TotalMilliseconds >= debounceMs)
        {
            TriggerBatchTranslation(untranslatedVisible, bypassCache: false);
        }
    }

    private void TriggerSingleRowTranslation(PfListingSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.Description))
            return;

        statusMessage = string.Empty;
        statusIsError = false;

        _ = Task.Run(async () =>
        {
            var result = await coordinator.TranslatePfDescriptionAsync(
                snapshot.Description,
                snapshot.DutyName,
                snapshot.LeaderName,
                bypassCache: false,
                printToChat: false).ConfigureAwait(false);

            uiActions.Enqueue(() =>
            {
                if (!result.IsSuccess)
                {
                    statusMessage = result.ErrorMessage ?? "Translation failed.";
                    statusIsError = true;
                }
                else
                {
                    statusMessage = result.FromCache
                        ? $"Loaded from {result.CacheSource}."
                        : $"Translated ({result.ElapsedMs} ms) — saved in memory.";
                    statusIsError = false;
                }
            });
        });
    }

    private void TriggerBatchTranslation(List<string> descriptions, bool bypassCache)
    {
        if (isBatchRunning || descriptions.Count == 0)
            return;

        isBatchRunning = true;
        statusMessage = string.Empty;
        statusIsError = false;
        var batchCopy = descriptions.ToList();

        _ = Task.Run(async () =>
        {
            var (count, error) = await coordinator.TranslatePfBatchAsync(batchCopy, bypassCache).ConfigureAwait(false);
            uiActions.Enqueue(() =>
            {
                isBatchRunning = false;

                if (!string.IsNullOrWhiteSpace(error))
                {
                    statusMessage = error;
                    statusIsError = true;
                    // Wait 8 seconds before auto-retrying after an error (e.g., 429 rate limit)
                    lastErrorCooldownUntilUtc = DateTimeOffset.UtcNow.AddSeconds(8);
                }
                else if (count > 0)
                {
                    statusMessage = $"Translated {count} listing{(count == 1 ? "" : "s")} in 1 batch.";
                    statusIsError = false;
                }
            });
        });
    }
}
