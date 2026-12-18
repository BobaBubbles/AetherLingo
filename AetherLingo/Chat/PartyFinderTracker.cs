using System.Collections.Concurrent;
using System.Numerics;
using Dalamud.Game.Gui.PartyFinder.Types;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.String;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Common.Math;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Vector2 = System.Numerics.Vector2;

namespace AetherLingo.Chat;

public sealed record PfListingSnapshot(
    ulong ListingId,
    ulong ContentId,
    string LeaderName,
    string DutyName,
    string Description,
    bool HasJapanese,
    DateTimeOffset SeenUtc);

public sealed record ActivePfDetailState(
    bool IsOpen,
    ulong ListingId,
    string LeaderName,
    string DutyName,
    string Description,
    bool HasJapanese,
    Vector2 AddonPos,
    Vector2 AddonSize);

public sealed record PfVisibleRow(
    int LogicalIndex,
    ulong ListingId,
    float RowTop,
    float RowBottom,
    PfListingSnapshot? Snapshot)
{
    public float RowHeight => Math.Max(1f, RowBottom - RowTop);
}

public sealed record ActivePfListState(
    bool IsOpen,
    bool IsCompactView,
    Vector2 AddonPos,
    Vector2 AddonSize,
    float ListTop,
    float ListBottom,
    int TotalDisplayedCount,
    List<PfVisibleRow> VisibleRows);

/// <summary>
/// Tracks Party Finder listings via `IPartyFinderGui.ReceiveListing` (keyed by ListingId, ContentId, and LeaderName)
/// and safely reads both `LookingForGroup` (Normal & Compact scroll lists) and `LookingForGroupDetail` on the UI thread.
/// </summary>
public sealed class PartyFinderTracker : IDisposable
{
    private const int MaxCachedListings = 500;

    private readonly IPartyFinderGui partyFinderGui;
    private readonly IGameGui gameGui;
    private readonly IPluginLog log;

    private readonly ConcurrentDictionary<ulong, PfListingSnapshot> byListingId = new();
    private readonly ConcurrentDictionary<ulong, PfListingSnapshot> byContentId = new();
    private readonly ConcurrentDictionary<string, PfListingSnapshot> byLeaderName = new(StringComparer.OrdinalIgnoreCase);
    private readonly object pruneLock = new();
    private DateTimeOffset lastPruneUtc = DateTimeOffset.MinValue;
    private bool disposed;

    public PartyFinderTracker(
        IPartyFinderGui partyFinderGui,
        IGameGui gameGui,
        IPluginLog log)
    {
        this.partyFinderGui = partyFinderGui;
        this.gameGui = gameGui;
        this.log = log;

        partyFinderGui.ReceiveListing += OnReceiveListing;
    }

    private void OnReceiveListing(IPartyFinderListing listing, IPartyFinderListingEventArgs args)
    {
        if (disposed)
            return;

        try
        {
            var analyzedDesc = SeStringProcessor.AnalyzeMessage(listing.Description);
            var leaderName = SeStringProcessor.StripPrivateUseChars(listing.Name.TextValue).Trim();
            var dutyName = listing.Duty.ValueNullable?.Name.ExtractText() ?? string.Empty;

            var snapshot = new PfListingSnapshot(
                ListingId: listing.Id,
                ContentId: listing.ContentId,
                LeaderName: leaderName,
                DutyName: dutyName,
                Description: analyzedDesc.CleanText,
                HasJapanese: TextFilterHelper.ContainsJapanese(analyzedDesc.CleanText),
                SeenUtc: DateTimeOffset.UtcNow);

            if (listing.Id != 0)
                byListingId[listing.Id] = snapshot;

            if (listing.ContentId != 0)
                byContentId[listing.ContentId] = snapshot;

            if (!string.IsNullOrWhiteSpace(leaderName))
                byLeaderName[leaderName] = snapshot;

            if (byListingId.Count > MaxCachedListings)
                PruneOldListings();
        }
        catch (Exception ex)
        {
            log.Debug($"Error caching PF listing: {ex.Message}");
        }
    }

    public bool TryGetListingById(ulong listingId, out PfListingSnapshot? snapshot)
    {
        if (listingId != 0 && byListingId.TryGetValue(listingId, out snapshot))
            return true;

        snapshot = null;
        return false;
    }

    public bool TryGetListing(ulong contentId, string? leaderName, out PfListingSnapshot? snapshot)
    {
        if (contentId != 0 && byContentId.TryGetValue(contentId, out snapshot))
            return true;

        if (!string.IsNullOrWhiteSpace(leaderName))
        {
            var cleanLeader = SeStringProcessor.StripPrivateUseChars(leaderName).Trim();
            if (byLeaderName.TryGetValue(cleanLeader, out snapshot))
                return true;
        }

        snapshot = null;
        return false;
    }

    /// <summary>
    /// Must be called on the main game / ImGui draw thread.
    /// Reads the live Party Finder list (`LookingForGroup`), detecting Normal vs. Compact view
    /// and capturing exact per-row screen Y bounds as the user scrolls.
    /// </summary>
    public unsafe ActivePfListState ReadOpenPfListWindow()
    {
        if (disposed || gameGui.GameUiHidden)
            return ClosedListState;

        try
        {
            var addon = gameGui.GetAddonByName<AddonLookingForGroup>("LookingForGroup", 1);
            if (addon == null || !addon->IsVisible || !addon->IsReady)
                return ClosedListState;

            var stdList = addon->StandardViewList;
            var cmpList = addon->CompactViewList;

            var stdVisible = stdList != null && stdList->OwnerNode != null && stdList->OwnerNode->IsVisible();
            var cmpVisible = cmpList != null && cmpList->OwnerNode != null && cmpList->OwnerNode->IsVisible();

            AtkComponentList* activeList;
            bool isCompactView;
            if (cmpVisible && !stdVisible)
            {
                activeList = cmpList;
                isCompactView = true;
            }
            else if (stdVisible)
            {
                activeList = stdList;
                isCompactView = false;
            }
            else
            {
                return ClosedListState;
            }

            if (activeList == null || activeList->OwnerNode == null)
                return ClosedListState;

            Bounds listBounds;
            activeList->OwnerNode->GetBounds(&listBounds);
            float listTop = listBounds.Pos1.Y;
            float listBottom = listBounds.Pos2.Y;
            if (listBottom <= listTop)
                return ClosedListState;

            var agent = AgentLookingForGroup.Instance();
            if (agent == null || !agent->IsAgentActive())
                return ClosedListState;

            var listingIds = agent->Listings.ListingIds;
            var displayedCount = Math.Min((int)agent->NumberOfListingsDisplayed, listingIds.Length);

            var candidates = new List<PfVisibleRow>(24);

            if (activeList->ItemRendererList != null && displayedCount > 0)
            {
                var poolLimit = Math.Clamp(activeList->AllocatedItemRendererListLength, 0, 64);
                for (var i = 0; i < poolLimit; i++)
                {
                    var renderer = activeList->ItemRendererList[i].AtkComponentListItemRenderer;
                    if (renderer == null || renderer->OwnerNode == null || !renderer->OwnerNode->IsVisible())
                        continue;

                    var logicalIdx = renderer->ListItemIndex;
                    if (logicalIdx < 0 || logicalIdx >= displayedCount)
                        continue;

                    Bounds rowBounds;
                    renderer->OwnerNode->GetBounds(&rowBounds);

                    float rowTop = rowBounds.Pos1.Y;
                    float rowBottom = rowBounds.Pos2.Y;
                    if (rowBottom <= rowTop)
                        continue;

                    // Skip rows scrolled completely outside the list viewport
                    if (rowBottom <= listTop || rowTop >= listBottom)
                        continue;

                    var listingId = listingIds[logicalIdx];
                    byListingId.TryGetValue(listingId, out var snapshot);

                    candidates.Add(new PfVisibleRow(
                        LogicalIndex: logicalIdx,
                        ListingId: listingId,
                        RowTop: rowTop,
                        RowBottom: rowBottom,
                        Snapshot: snapshot));
                }
            }

            var rows = ResolveVisibleRows(candidates);

            var addonPos = new Vector2(addon->X, addon->Y);
            var addonSize = new Vector2(addon->GetScaledWidth(true), addon->GetScaledHeight(true));

            return new ActivePfListState(
                IsOpen: true,
                IsCompactView: isCompactView,
                AddonPos: addonPos,
                AddonSize: addonSize,
                ListTop: listTop,
                ListBottom: listBottom,
                TotalDisplayedCount: displayedCount,
                VisibleRows: rows);
        }
        catch (Exception ex)
        {
            log.Debug($"Failed reading LookingForGroup list: {ex.Message}");
            return ClosedListState;
        }
    }

    /// <summary>
    /// Must be called on the main game / ImGui draw thread.
    /// Reads the currently open Party Finder detail window (`LookingForGroupDetail`) safely.
    /// </summary>
    public unsafe ActivePfDetailState ReadOpenDetailWindow()
    {
        if (disposed || gameGui.GameUiHidden)
            return ClosedDetailState;

        try
        {
            var addon = gameGui.GetAddonByName<AddonLookingForGroupDetail>("LookingForGroupDetail", 1);
            if (addon == null || !addon->IsVisible || !addon->IsReady)
                return ClosedDetailState;

            var rawAgent = AgentLookingForGroup.Instance();
            var agent = (rawAgent != null && rawAgent->IsAgentActive()) ? rawAgent : null;
            var listingId = agent != null ? agent->LastViewedListing.ListingId : 0UL;

            var rawDesc = ReadDescriptionFromAddonOrAgent(addon, agent);
            var analyzedDesc = SeStringProcessor.AnalyzeMessage(rawDesc);
            var cleanDesc = analyzedDesc.CleanText;

            var leaderName = string.Empty;
            if (addon->PartyLeaderTextNode != null)
            {
                var leaderSe = ReadUtf8SeString(ref addon->PartyLeaderTextNode->NodeText);
                leaderName = SeStringProcessor.StripPrivateUseChars(leaderSe.TextValue).Trim();
            }

            if (string.IsNullOrWhiteSpace(leaderName) && agent != null)
            {
                var leaderSe = ReadUtf8SeString(ref agent->LastLeader);
                leaderName = SeStringProcessor.StripPrivateUseChars(leaderSe.TextValue).Trim();
            }

            var dutyName = string.Empty;
            if (addon->DutyNameTextNode != null)
            {
                var dutySe = ReadUtf8SeString(ref addon->DutyNameTextNode->NodeText);
                dutyName = SeStringProcessor.StripPrivateUseChars(dutySe.TextValue).Trim();
            }

            if (string.IsNullOrWhiteSpace(cleanDesc)
                && agent != null
                && TryGetListing(agent->LastViewedListing.LeaderContentId, leaderName, out var cached)
                && cached is not null)
            {
                cleanDesc = cached.Description;
                if (string.IsNullOrWhiteSpace(dutyName))
                    dutyName = cached.DutyName;
            }

            var pos = new Vector2(addon->X, addon->Y);
            var size = new Vector2(addon->GetScaledWidth(true), addon->GetScaledHeight(true));

            return new ActivePfDetailState(
                IsOpen: true,
                ListingId: listingId,
                LeaderName: leaderName,
                DutyName: dutyName,
                Description: cleanDesc,
                HasJapanese: TextFilterHelper.ContainsJapanese(cleanDesc),
                AddonPos: pos,
                AddonSize: size);
        }
        catch (Exception ex)
        {
            log.Debug($"Failed reading LookingForGroupDetail: {ex.Message}");
            return ClosedDetailState;
        }
    }

    private static unsafe SeString ReadDescriptionFromAddonOrAgent(
        AddonLookingForGroupDetail* addon,
        AgentLookingForGroup* agent)
    {
        var desc = ReadUtf8SeString(ref addon->DescriptionString);
        if (!string.IsNullOrWhiteSpace(desc.TextValue))
            return desc;

        if (addon->DescriptionTextNode != null)
        {
            var nodeDesc = ReadUtf8SeString(ref addon->DescriptionTextNode->NodeText);
            if (!string.IsNullOrWhiteSpace(nodeDesc.TextValue))
                return nodeDesc;
        }

        if (agent != null)
        {
            var agentDesc = ReadUtf8SeString(ref agent->LastComment);
            if (!string.IsNullOrWhiteSpace(agentDesc.TextValue))
                return agentDesc;
        }

        return SeString.Empty;
    }

    private static unsafe SeString ReadUtf8SeString(ref Utf8String utf8)
    {
        if (utf8.IsEmpty || utf8.Length <= 0 || !utf8.StringPtr.HasValue)
            return SeString.Empty;

        var span = utf8.AsSpan();
        if (span.IsEmpty)
            return SeString.Empty;

        if (span.Length > 4096)
            span = span[..4096];

        return SeString.Parse(span);
    }

    /// <summary>
    /// Groups visible AtkComponentList renderers by visual Y row band (within 6px) and resolves any
    /// overlapping parked recycled renderers by matching the consecutive LogicalIndex sequence of neighboring rows.
    /// Never drops real rows at distinct Y positions when scrolling up or down.
    /// </summary>
    public static List<PfVisibleRow> ResolveVisibleRows(List<PfVisibleRow> candidates)
    {
        if (candidates.Count <= 1)
            return candidates;

        // Sort strictly top-to-bottom visually
        candidates.Sort((a, b) =>
        {
            var cmp = a.RowTop.CompareTo(b.RowTop);
            return cmp != 0 ? cmp : a.LogicalIndex.CompareTo(b.LogicalIndex);
        });

        // Group candidates occupying the same visual Y slot (within 6px)
        var buckets = new List<List<PfVisibleRow>>();
        foreach (var row in candidates)
        {
            if (buckets.Count == 0 || Math.Abs(row.RowTop - buckets[^1][0].RowTop) > 6f)
            {
                buckets.Add([row]);
            }
            else
            {
                buckets[^1].Add(row);
            }
        }

        // First pass: pick unambiguous single-candidate buckets as anchors
        var resolved = new PfVisibleRow?[buckets.Count];
        for (var i = 0; i < buckets.Count; i++)
        {
            if (buckets[i].Count == 1)
                resolved[i] = buckets[i][0];
        }

        // Second pass: resolve overlapping buckets using neighboring consecutive LogicalIndex (+1 / -1)
        for (var i = 0; i < buckets.Count; i++)
        {
            if (resolved[i] is not null)
                continue;

            var bucket = buckets[i];
            PfVisibleRow? best = null;

            // Prefer candidate that equals (nextRow.LogicalIndex - 1)
            if (i + 1 < buckets.Count && resolved[i + 1] is { } nextRow)
                best = bucket.FirstOrDefault(r => r.LogicalIndex == nextRow.LogicalIndex - 1);

            // Or candidate that equals (prevRow.LogicalIndex + 1)
            if (best is null && i - 1 >= 0 && resolved[i - 1] is { } prevRow)
                best = bucket.FirstOrDefault(r => r.LogicalIndex == prevRow.LogicalIndex + 1);

            // Fallback: check any candidate in next/prev bucket that forms a consecutive pair
            if (best is null && i + 1 < buckets.Count)
                best = bucket.FirstOrDefault(r => buckets[i + 1].Any(n => n.LogicalIndex == r.LogicalIndex + 1));

            if (best is null && i - 1 >= 0)
                best = bucket.FirstOrDefault(r => buckets[i - 1].Any(p => p.LogicalIndex == r.LogicalIndex - 1));

            resolved[i] = best ?? bucket[0];
        }

        var result = new List<PfVisibleRow>(buckets.Count);
        foreach (var row in resolved)
        {
            if (row is not null)
                result.Add(row);
        }

        return result;
    }

    private void PruneOldListings()
    {
        var now = DateTimeOffset.UtcNow;
        lock (pruneLock)
        {
            if ((now - lastPruneUtc).TotalSeconds < 30 && byListingId.Count < MaxCachedListings + 150)
                return;
            lastPruneUtc = now;
        }

        var cutoff = now.AddMinutes(-20);
        foreach (var (key, value) in byListingId)
        {
            if (value.SeenUtc < cutoff)
                byListingId.TryRemove(key, out _);
        }

        // Hard-cap eviction on busy data centers so dictionaries never grow unbounded or thrash
        if (byListingId.Count > MaxCachedListings)
        {
            var excess = byListingId.Count - MaxCachedListings;
            foreach (var oldest in byListingId.OrderBy(kv => kv.Value.SeenUtc).Take(excess).ToList())
                byListingId.TryRemove(oldest.Key, out _);
        }

        foreach (var (key, value) in byContentId)
        {
            if (value.SeenUtc < cutoff || !byListingId.ContainsKey(value.ListingId))
                byContentId.TryRemove(key, out _);
        }

        foreach (var (key, value) in byLeaderName)
        {
            if (value.SeenUtc < cutoff || !byListingId.ContainsKey(value.ListingId))
                byLeaderName.TryRemove(key, out _);
        }
    }

    private static readonly ActivePfDetailState ClosedDetailState = new(
        IsOpen: false,
        ListingId: 0,
        LeaderName: string.Empty,
        DutyName: string.Empty,
        Description: string.Empty,
        HasJapanese: false,
        AddonPos: Vector2.Zero,
        AddonSize: Vector2.Zero);

    private static readonly ActivePfListState ClosedListState = new(
        IsOpen: false,
        IsCompactView: false,
        AddonPos: Vector2.Zero,
        AddonSize: Vector2.Zero,
        ListTop: 0,
        ListBottom: 0,
        TotalDisplayedCount: 0,
        VisibleRows: []);

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        partyFinderGui.ReceiveListing -= OnReceiveListing;
        byListingId.Clear();
        byContentId.Clear();
        byLeaderName.Clear();
    }
}
