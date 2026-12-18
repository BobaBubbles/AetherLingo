using System.Collections.Concurrent;
using AetherLingo.Caching;
using AetherLingo.Chat;
using AetherLingo.Models;
using AetherLingo.Providers;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;

namespace AetherLingo.Services;

/// <summary>
/// Central orchestrator for AetherLingo:
/// - Maintains bounded in-memory party chat history
/// - Coordinates 3-layer TranslationCache + active ITranslationProvider
/// - Prints translated lines safely to FFXIV chat without triggering translation loops
/// </summary>
public sealed class TranslationCoordinator : IDisposable
{
    private const int MaxHistoryRecords = 200;

    private readonly Configuration config;
    private readonly IChatGui chatGui;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly string cacheFilePath;
    private readonly string usageFilePath;

    private readonly HttpClient httpClient;
    private readonly OpenAiCompatibleProvider openAiProvider;
    private readonly AzureTranslatorProvider azureProvider;
    private readonly DeepLProvider deepLProvider;

    private readonly object historyLock = new();
    private readonly List<ChatRecord> history = [];
    private readonly Dictionary<uint, ChatRecord> historyById = new();
    private uint nextRecordId;

    private readonly ConcurrentDictionary<string, byte> inFlightPfKeys = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource disposeCts = new();
    private bool disposed;

    public TranslationCache Cache { get; }
    public UsageTracker Usage { get; }

    public TranslationCoordinator(
        Configuration config,
        IChatGui chatGui,
        IFramework framework,
        IPluginLog log,
        string configDirectoryPath)
    {
        this.config = config;
        this.chatGui = chatGui;
        this.framework = framework;
        this.log = log;
        cacheFilePath = Path.Combine(configDirectoryPath, "translation_cache.json");
        usageFilePath = Path.Combine(configDirectoryPath, "usage_stats.json");

        // Rely on per-request CancellationTokenSource so changing RequestTimeoutSeconds in Settings takes effect live
        httpClient = new HttpClient
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        openAiProvider = new OpenAiCompatibleProvider(httpClient, () => this.config);
        azureProvider = new AzureTranslatorProvider(httpClient, () => this.config);
        deepLProvider = new DeepLProvider(httpClient, () => this.config);

        Cache = new TranslationCache(config.MaxMemoryCacheEntries, config.UseBuiltinPhrasebook);
        Usage = new UsageTracker();

        try
        {
            Usage.LoadFromFile(usageFilePath);
        }
        catch (Exception ex)
        {
            log.Warning($"Failed to load usage stats from disk: {ex.Message}");
        }

        if (config.PersistCacheToDisk)
        {
            try
            {
                var loaded = Cache.LoadFromFile(cacheFilePath);
                if (loaded > 0)
                    log.Info($"Loaded {loaded} cached translations from disk.");
            }
            catch (Exception ex)
            {
                log.Warning($"Failed to load translation cache from disk: {ex.Message}");
            }
        }
    }

    public ITranslationProvider ActiveProvider => config.ProviderKind switch
    {
        ProviderKind.AzureTranslator => azureProvider,
        ProviderKind.DeepL => deepLProvider,
        _ => openAiProvider,
    };

    public void SyncCacheSettings()
    {
        Cache.MaxEntries = Math.Max(100, config.MaxMemoryCacheEntries);
        Cache.UseBuiltinPhrasebook = config.UseBuiltinPhrasebook;
    }

    public ChatRecord AddIncomingRecord(
        XivChatType chatType,
        string senderName,
        string senderKey,
        string originalText,
        bool hasJapanese)
    {
        lock (historyLock)
        {
            var id = ++nextRecordId;
            var record = new ChatRecord
            {
                Id = id,
                Timestamp = DateTimeOffset.Now,
                ChatType = chatType,
                SenderName = senderName,
                SenderKey = senderKey,
                OriginalText = originalText,
                HasJapanese = hasJapanese,
            };

            history.Add(record);
            historyById[id] = record;

            while (history.Count > MaxHistoryRecords)
            {
                var oldest = history[0];
                history.RemoveAt(0);
                historyById.Remove(oldest.Id);
            }

            return record;
        }
    }

    public ChatRecord? GetRecordById(uint id)
    {
        lock (historyLock)
        {
            return historyById.TryGetValue(id, out var record) ? record : null;
        }
    }

    public ChatRecord? GetLatestRecordForPlayer(string playerName)
    {
        if (string.IsNullOrWhiteSpace(playerName))
            return null;

        lock (historyLock)
        {
            for (var i = history.Count - 1; i >= 0; i--)
            {
                var rec = history[i];
                if (string.Equals(rec.SenderName, playerName, StringComparison.OrdinalIgnoreCase)
                    || rec.SenderKey.StartsWith(playerName + "@", StringComparison.OrdinalIgnoreCase))
                {
                    return rec;
                }
            }

            return null;
        }
    }

    public List<ChatRecord> GetHistorySnapshot()
    {
        lock (historyLock)
        {
            return [.. history];
        }
    }

    public void ClearHistory()
    {
        lock (historyLock)
        {
            history.Clear();
            historyById.Clear();
        }
    }

    public List<TranslationContextMessage> GetRecentContext(uint beforeRecordId, int maxLines)
    {
        if (maxLines <= 0)
            return [];

        lock (historyLock)
        {
            var result = new List<TranslationContextMessage>(maxLines);
            for (var i = history.Count - 1; i >= 0 && result.Count < maxLines; i--)
            {
                var rec = history[i];
                if (rec.Id >= beforeRecordId)
                    continue;
                if (rec.IsMacroGroup || string.IsNullOrWhiteSpace(rec.OriginalText))
                    continue;

                result.Add(new TranslationContextMessage(rec.SenderName, rec.OriginalText));
            }

            result.Reverse();
            return result;
        }
    }

    public async Task<TranslationResult> TranslateRecordAsync(
        ChatRecord record,
        bool bypassCache = false,
        bool printToChat = true)
    {
        if (disposed)
            return TranslationResult.Failure("Plugin is shutting down.");

        lock (historyLock)
        {
            if (!bypassCache && record.Status == TranslationStatus.Translated && !string.IsNullOrWhiteSpace(record.TranslatedText))
            {
                if (printToChat && config.PrintTranslationToChat)
                    PrintTranslatedRecord(record);

                return new TranslationResult(
                    record.TranslatedText,
                    null,
                    FromCache: true,
                    CacheSource: string.IsNullOrEmpty(record.CacheSource) ? "Memory Cache" : record.CacheSource,
                    ProviderName: ActiveProvider.Name,
                    ElapsedMs: 0);
            }

            if (record.Status == TranslationStatus.Pending)
                return TranslationResult.Failure("Translation already in progress.");

            record.Status = TranslationStatus.Pending;
            record.ErrorMessage = string.Empty;
        }

        SyncCacheSettings();

        var context = GetRecentContext(record.Id, config.ContextWindowSize);
        var request = new TranslationRequest(
            Text: record.OriginalText,
            SourceLanguage: config.ServerLanguage,
            TargetLanguage: config.UserLanguage,
            Direction: TranslationDirection.Incoming,
            Tone: ReplyTone.Polite,
            ContextLines: context,
            BypassCache: bypassCache,
            IncludeBackTranslation: false);

        var provider = ActiveProvider;
        var providerKey = config.ActiveProviderKey;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 5, 60)));

            var result = await Cache.GetOrTranslateAsync(
                request,
                providerKey,
                ct => provider.TranslateAsync(request, ct),
                timeoutCts.Token,
                disposeCts.Token).ConfigureAwait(false);

            RecordSingleResultUsage(result, record.OriginalText.Length);

            if (result.IsSuccess)
            {
                lock (historyLock)
                {
                    record.TranslatedText = result.TranslatedText;
                    record.FromCache = result.FromCache;
                    record.CacheSource = result.CacheSource;
                    record.ElapsedMs = result.ElapsedMs;
                    record.ErrorMessage = string.Empty;
                    record.Status = TranslationStatus.Translated;
                }

                if (printToChat && config.PrintTranslationToChat)
                    PrintTranslatedRecord(record);
            }
            else
            {
                var errMsg = result.ErrorMessage ?? "Translation failed.";
                lock (historyLock)
                {
                    record.ErrorMessage = errMsg;
                    record.Status = TranslationStatus.Failed;
                }
                log.Warning($"AetherLingo translation failed: {errMsg}");

                if (printToChat && config.PrintTranslationToChat)
                    PrintErrorNotice(errMsg);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            const string cancelMsg = "Translation cancelled or timed out.";
            lock (historyLock)
            {
                record.ErrorMessage = cancelMsg;
                record.Status = TranslationStatus.Failed;
            }
            return TranslationResult.Failure(cancelMsg, provider.Name);
        }
        catch (Exception ex)
        {
            var safeErr = TextFilterHelper.SanitizeAndRedactError(ex.Message, 180, config.LlmApiKey, config.AzureApiKey, config.DeepLApiKey);
            lock (historyLock)
            {
                record.ErrorMessage = safeErr;
                record.Status = TranslationStatus.Failed;
            }
            log.Error(ex, "Unexpected error translating chat record.");
            return TranslationResult.Failure(safeErr, provider.Name);
        }
    }

    public bool TryGetCachedPfTranslation(string description, out TranslationResult result)
    {
        var cleaned = description.Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            result = default!;
            return false;
        }

        SyncCacheSettings();
        var request = new TranslationRequest(
            Text: cleaned,
            SourceLanguage: config.ServerLanguage,
            TargetLanguage: config.UserLanguage,
            Direction: TranslationDirection.Incoming,
            Tone: ReplyTone.Polite,
            ContextLines: null,
            BypassCache: false,
            IncludeBackTranslation: false);

        return Cache.TryGet(request, config.ActiveProviderKey, out result);
    }

    public async Task<TranslationResult> TranslatePfDescriptionAsync(
        string description,
        string? dutyName = null,
        string? leaderName = null,
        bool bypassCache = false,
        bool printToChat = false,
        CancellationToken cancellationToken = default)
    {
        if (disposed)
            return TranslationResult.Failure("Plugin is shutting down.");

        var cleaned = description.Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            return TranslationResult.Failure("PF description is empty.");

        SyncCacheSettings();

        IReadOnlyList<TranslationContextMessage>? context = string.IsNullOrWhiteSpace(dutyName)
            ? [new TranslationContextMessage("Context", "FFXIV Party Finder (PF) recruitment listing description")]
            : [new TranslationContextMessage("PF Duty", dutyName.Trim())];

        var request = new TranslationRequest(
            Text: cleaned,
            SourceLanguage: config.ServerLanguage,
            TargetLanguage: config.UserLanguage,
            Direction: TranslationDirection.Incoming,
            Tone: ReplyTone.Polite,
            ContextLines: context,
            BypassCache: bypassCache,
            IncludeBackTranslation: false);

        var provider = ActiveProvider;
        var providerKey = config.ActiveProviderKey;
        var normKey = BuiltinPhrasebook.NormalizeForCache(cleaned);
        var addedInFlight = !string.IsNullOrEmpty(normKey) && inFlightPfKeys.TryAdd(normKey, 0);

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token, cancellationToken);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 5, 60)));

            var result = await Cache.GetOrTranslateAsync(
                request,
                providerKey,
                ct => provider.TranslateAsync(request, ct),
                linkedCts.Token,
                disposeCts.Token).ConfigureAwait(false);

            RecordSingleResultUsage(result, cleaned.Length);

            if (result.IsSuccess && printToChat)
            {
                var label = !string.IsNullOrWhiteSpace(dutyName)
                    ? $"PF ({dutyName})"
                    : !string.IsNullOrWhiteSpace(leaderName) ? $"PF ({leaderName})" : "PF";
                PrintPfTranslation(label, result.TranslatedText, result.FromCache);
            }
            else if (!result.IsSuccess && printToChat)
            {
                PrintErrorNotice(result.ErrorMessage ?? "PF translation failed.");
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            return TranslationResult.Failure("PF translation cancelled or timed out.", provider.Name);
        }
        catch (Exception ex)
        {
            log.Error(ex, "Unexpected error translating PF description.");
            return TranslationResult.Failure(
                TextFilterHelper.SanitizeAndRedactError(ex.Message, 180, config.LlmApiKey, config.AzureApiKey, config.DeepLApiKey),
                provider.Name);
        }
        finally
        {
            if (addedInFlight)
                inFlightPfKeys.TryRemove(normKey, out _);
        }
    }

    public bool IsPfDescriptionInFlight(string description)
    {
        var norm = BuiltinPhrasebook.NormalizeForCache(description);
        return !string.IsNullOrEmpty(norm) && inFlightPfKeys.ContainsKey(norm);
    }

    public async Task<(int TranslatedCount, string? ErrorMessage)> TranslatePfBatchAsync(
        IReadOnlyList<string> descriptions,
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        if (disposed || descriptions.Count == 0)
            return (0, null);

        SyncCacheSettings();

        var provider = ActiveProvider;
        var providerKey = config.ActiveProviderKey;

        // Deduplicate, skip cached (unless bypassCache), and skip already in-flight descriptions
        var uniqueToTranslate = new List<string>();
        var claimedNormKeys = new List<string>();

        foreach (var raw in descriptions)
        {
            var cleaned = raw.Trim();
            if (string.IsNullOrWhiteSpace(cleaned))
                continue;

            var norm = BuiltinPhrasebook.NormalizeForCache(cleaned);
            if (string.IsNullOrEmpty(norm))
                continue;

            if (!bypassCache && TryGetCachedPfTranslation(cleaned, out _))
                continue;

            if (!inFlightPfKeys.TryAdd(norm, 0))
                continue;

            claimedNormKeys.Add(norm);
            uniqueToTranslate.Add(cleaned);
        }

        if (uniqueToTranslate.Count == 0)
            return (0, null);

        var translatedCount = 0;
        string? lastError = null;

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token, cancellationToken);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds + 10, 15, 60)));

            // Chunk into at most 20 listings per batch call (covers an entire Compact View screen in 1 call!)
            const int maxBatchSize = 20;
            for (var offset = 0; offset < uniqueToTranslate.Count; offset += maxBatchSize)
            {
                var slice = uniqueToTranslate.GetRange(offset, Math.Min(maxBatchSize, uniqueToTranslate.Count - offset));
                var batchMap = await provider.TranslateBatchAsync(
                    slice,
                    config.ServerLanguage,
                    config.UserLanguage,
                    linkedCts.Token).ConfigureAwait(false);

                var sliceSuccessCount = 0;
                var sliceInTokens = 0;
                var sliceOutTokens = 0;
                var sliceChars = 0;

                for (var i = 0; i < slice.Count; i++)
                {
                    if (batchMap.TryGetValue(i, out var res))
                    {
                        sliceInTokens += res.InputTokens;
                        sliceOutTokens += res.OutputTokens;
                        sliceChars += res.CharactersSent > 0 ? res.CharactersSent : slice[i].Length;

                        if (res.IsSuccess)
                        {
                            var keyReq = new TranslationRequest(
                                slice[i],
                                config.ServerLanguage,
                                config.UserLanguage,
                                TranslationDirection.Incoming);
                            Cache.Store(TranslationCache.BuildKey(keyReq, providerKey), res.TranslatedText);
                            translatedCount++;
                            sliceSuccessCount++;
                        }
                        else if (!string.IsNullOrWhiteSpace(res.ErrorMessage))
                        {
                            lastError = res.ErrorMessage;
                        }
                    }
                }

                Usage.RecordApiCall(
                    itemsTranslated: sliceSuccessCount,
                    charactersSent: sliceChars,
                    inputTokens: sliceInTokens,
                    outputTokens: sliceOutTokens,
                    success: sliceSuccessCount > 0);
            }
        }
        catch (OperationCanceledException)
        {
            lastError = "Batch PF translation timed out.";
        }
        catch (Exception ex)
        {
            lastError = TextFilterHelper.SanitizeAndRedactError(ex.Message, 180, config.LlmApiKey, config.AzureApiKey, config.DeepLApiKey);
            log.Error(ex, "Unexpected error during batch PF translation.");
        }
        finally
        {
            foreach (var norm in claimedNormKeys)
                inFlightPfKeys.TryRemove(norm, out _);
        }

        return (translatedCount, lastError);
    }

    public async Task<TranslationResult> TranslateOutgoingAsync(
        string text,
        ReplyTone tone,
        bool includeBackTranslation,
        bool bypassCache = false,
        CancellationToken cancellationToken = default)
    {
        if (disposed)
            return TranslationResult.Failure("Plugin is shutting down.");

        var cleaned = text.Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            return TranslationResult.Failure("Enter a message to translate.");

        SyncCacheSettings();

        // Security: NEVER pass untrusted party chat context into outgoing user replies
        // (prevents indirect prompt injection from hijacking the user's outgoing message or back-translation).
        var request = new TranslationRequest(
            Text: cleaned,
            SourceLanguage: config.UserLanguage,
            TargetLanguage: config.ServerLanguage,
            Direction: TranslationDirection.Outgoing,
            Tone: tone,
            ContextLines: null,
            BypassCache: bypassCache,
            IncludeBackTranslation: includeBackTranslation);

        var provider = ActiveProvider;
        var providerKey = config.ActiveProviderKey;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token, cancellationToken);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 5, 60)));

        var outgoingResult = await Cache.GetOrTranslateAsync(
            request,
            providerKey,
            ct => provider.TranslateAsync(request, ct),
            linkedCts.Token,
            disposeCts.Token).ConfigureAwait(false);

        RecordSingleResultUsage(outgoingResult, cleaned.Length);
        return outgoingResult;
    }

    public async Task<(bool Success, string Message)> CheckDeepLQuotaAsync(CancellationToken cancellationToken = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token, cancellationToken);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(10));
        return await deepLProvider.GetLiveUsageAsync(linkedCts.Token).ConfigureAwait(false);
    }

    public void ResetUsageStats()
    {
        Usage.ResetAll();
        SaveUsageStats();
    }

    private void RecordSingleResultUsage(TranslationResult result, int fallbackChars)
    {
        if (result.FromCache)
        {
            Usage.RecordCacheHit(1);
            return;
        }

        Usage.RecordApiCall(
            itemsTranslated: result.IsSuccess ? 1 : 0,
            charactersSent: result.CharactersSent > 0 ? result.CharactersSent : fallbackChars,
            inputTokens: result.InputTokens,
            outputTokens: result.OutputTokens,
            success: result.IsSuccess);
    }

    private void SaveUsageStats()
    {
        try
        {
            Usage.SaveToFile(usageFilePath);
        }
        catch (Exception ex)
        {
            log.Warning($"Failed to persist usage stats: {ex.Message}");
        }
    }

    public async Task<(bool Success, string Message)> TestActiveProviderAsync(CancellationToken cancellationToken = default)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token, cancellationToken);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.RequestTimeoutSeconds, 5, 60)));
        return await ActiveProvider.TestConnectionAsync(linkedCts.Token).ConfigureAwait(false);
    }

    public void SaveCacheIfEnabled()
    {
        if (!config.PersistCacheToDisk)
            return;

        try
        {
            Cache.SaveToFile(cacheFilePath);
        }
        catch (Exception ex)
        {
            log.Warning($"Failed to persist translation cache: {ex.Message}");
        }
    }

    public void ClearCacheAndDisk()
    {
        Cache.Clear();
        try
        {
            if (File.Exists(cacheFilePath))
                File.Delete(cacheFilePath);
        }
        catch (Exception ex)
        {
            log.Warning($"Failed to delete cache file: {ex.Message}");
        }
    }

    private void PrintTranslatedRecord(ChatRecord record)
    {
        var prefix = string.IsNullOrWhiteSpace(config.ChatOutputPrefix) ? "[AL]" : config.ChatOutputPrefix.Trim();
        var cacheTag = record.FromCache ? " (cached)" : string.Empty;
        var sender = string.IsNullOrWhiteSpace(record.SenderName) ? "Party" : record.SenderName;
        var safeText = TextFilterHelper.SanitizeProviderOutput(record.TranslatedText, record.OriginalText.Length, isOutgoing: false);
        var colorKey = config.ChatOutputColorKey;

        PrintEchoOnFrameworkThread(() => new SeStringBuilder()
            .AddUiForeground(colorKey)
            .AddText($"{prefix} ")
            .AddText(sender)
            .AddText($"{cacheTag}: ")
            .AddText(safeText)
            .AddUiForegroundOff()
            .Build());
    }

    private void PrintPfTranslation(string label, string translatedText, bool fromCache)
    {
        var prefix = string.IsNullOrWhiteSpace(config.ChatOutputPrefix) ? "[AL]" : config.ChatOutputPrefix.Trim();
        var cacheTag = fromCache ? " (cached)" : string.Empty;
        var safeText = TextFilterHelper.SanitizeProviderOutput(translatedText, translatedText.Length, isOutgoing: false);
        var colorKey = config.ChatOutputColorKey;

        PrintEchoOnFrameworkThread(() => new SeStringBuilder()
            .AddUiForeground(colorKey)
            .AddText($"{prefix} {label}{cacheTag}: ")
            .AddText(safeText)
            .AddUiForegroundOff()
            .Build());
    }

    private void PrintErrorNotice(string errorMessage)
    {
        var prefix = string.IsNullOrWhiteSpace(config.ChatOutputPrefix) ? "[AL]" : config.ChatOutputPrefix.Trim();
        var safeErr = TextFilterHelper.SanitizeAndRedactError(
            errorMessage,
            180,
            config.LlmApiKey,
            config.AzureApiKey,
            config.DeepLApiKey);

        if (disposed)
            return;

        _ = framework.RunOnFrameworkThread(() =>
        {
            if (!disposed)
                chatGui.PrintError($"{prefix} {safeErr}");
        });
    }

    private void PrintEchoOnFrameworkThread(Func<SeString> messageFactory)
    {
        if (disposed)
            return;

        _ = framework.RunOnFrameworkThread(() =>
        {
            if (disposed)
                return;

            chatGui.Print(new XivChatEntry
            {
                Type = XivChatType.Echo,
                Message = messageFactory(),
            });
        });
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        SaveCacheIfEnabled();
        SaveUsageStats();
        disposeCts.Cancel();
        disposeCts.Dispose();
        httpClient.Dispose();
    }
}
