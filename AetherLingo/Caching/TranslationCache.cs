using System.Collections.Concurrent;
using System.Text.Json;
using AetherLingo.Models;

namespace AetherLingo.Caching;

public readonly record struct CacheKey(
    string NormalizedText,
    string SourceLanguage,
    string TargetLanguage,
    TranslationDirection Direction,
    ReplyTone Tone,
    string ProviderKey);

public sealed class PersistedCacheEntry
{
    public string Text { get; set; } = string.Empty;
    public string SourceLanguage { get; set; } = string.Empty;
    public string TargetLanguage { get; set; } = string.Empty;
    public TranslationDirection Direction { get; set; }
    public ReplyTone Tone { get; set; }
    public string ProviderKey { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;
    public string? BackTranslation { get; set; }
    public DateTimeOffset LastUsedUtc { get; set; }
}

/// <summary>
/// Thread-safe 3-layer translation cache:
/// 1) Built-in static FFXIV phrasebook (0 ms)
/// 2) In-memory bounded LRU cache + in-flight request deduplication with cancellation propagation
/// 3) Optional JSON disk persistence with automatic TTL pruning & privacy filtering (excludes outgoing replies)
/// </summary>
public sealed class TranslationCache
{
    public const int DefaultDiskTtlDays = 14;
    private const long MaxCacheFileBytes = 20 * 1024 * 1024;

    private sealed class CacheNodeValue
    {
        public required CacheKey Key { get; init; }
        public required string TranslatedText { get; set; }
        public string? BackTranslation { get; set; }
        public DateTimeOffset LastUsedUtc { get; set; }
    }

    private readonly object lruLock = new();
    private readonly object fileLock = new();
    private readonly Dictionary<CacheKey, LinkedListNode<CacheNodeValue>> map = new();
    private readonly LinkedList<CacheNodeValue> lruList = new();
    private readonly ConcurrentDictionary<CacheKey, Task<TranslationResult>> inFlight = new();

    private long totalLookups;
    private long phrasebookHits;
    private long memoryHits;
    private long misses;

    public int MaxEntries { get; set; }
    public bool UseBuiltinPhrasebook { get; set; }
    public int DiskTtlDays { get; set; } = DefaultDiskTtlDays;

    public TranslationCache(int maxEntries = 3000, bool useBuiltinPhrasebook = true)
    {
        MaxEntries = Math.Max(100, maxEntries);
        UseBuiltinPhrasebook = useBuiltinPhrasebook;
    }

    public int EntryCount
    {
        get
        {
            lock (lruLock)
            {
                return map.Count;
            }
        }
    }

    public long TotalLookups => Interlocked.Read(ref totalLookups);
    public long PhrasebookHits => Interlocked.Read(ref phrasebookHits);
    public long MemoryHits => Interlocked.Read(ref memoryHits);
    public long Misses => Interlocked.Read(ref misses);

    public double HitRate
    {
        get
        {
            var total = TotalLookups;
            if (total == 0) return 0;
            return (double)(PhrasebookHits + MemoryHits) / total * 100.0;
        }
    }

    public static CacheKey BuildKey(TranslationRequest request, string providerKey)
    {
        var normalized = BuiltinPhrasebook.NormalizeForCache(request.Text);
        var tone = request.Direction == TranslationDirection.Outgoing ? request.Tone : ReplyTone.Polite;
        return new CacheKey(
            normalized,
            request.SourceLanguage.ToLowerInvariant(),
            request.TargetLanguage.ToLowerInvariant(),
            request.Direction,
            tone,
            providerKey);
    }

    public bool TryGet(
        TranslationRequest request,
        string providerKey,
        out TranslationResult result)
    {
        result = default!;
        if (request.BypassCache)
            return false;

        Interlocked.Increment(ref totalLookups);

        // Layer 1: Built-in static phrasebook
        if (UseBuiltinPhrasebook
            && !request.IncludeBackTranslation
            && BuiltinPhrasebook.TryLookup(
                request.Text,
                request.SourceLanguage,
                request.TargetLanguage,
                request.Direction,
                out var phraseTranslation))
        {
            Interlocked.Increment(ref phrasebookHits);
            result = new TranslationResult(
                TranslatedText: phraseTranslation,
                BackTranslation: null,
                FromCache: true,
                CacheSource: "Phrasebook",
                ProviderName: "Phrasebook",
                ElapsedMs: 0);
            return true;
        }

        // Layer 2: In-memory LRU cache
        var key = BuildKey(request, providerKey);
        lock (lruLock)
        {
            if (map.TryGetValue(key, out var node))
            {
                if (!request.IncludeBackTranslation || !string.IsNullOrWhiteSpace(node.Value.BackTranslation))
                {
                    node.Value.LastUsedUtc = DateTimeOffset.UtcNow;
                    lruList.Remove(node);
                    lruList.AddFirst(node);
                    Interlocked.Increment(ref memoryHits);

                    result = new TranslationResult(
                        TranslatedText: node.Value.TranslatedText,
                        BackTranslation: node.Value.BackTranslation,
                        FromCache: true,
                        CacheSource: "Memory Cache",
                        ProviderName: providerKey,
                        ElapsedMs: 0);
                    return true;
                }
            }
        }

        Interlocked.Increment(ref misses);
        return false;
    }

    public async Task<TranslationResult> GetOrTranslateAsync(
        TranslationRequest request,
        string providerKey,
        Func<CancellationToken, Task<TranslationResult>> translator,
        CancellationToken cancellationToken = default,
        CancellationToken shutdownToken = default)
    {
        if (TryGet(request, providerKey, out var cached))
            return cached;

        var key = BuildKey(request, providerKey);

        if (request.BypassCache)
        {
            var fresh = await translator(cancellationToken).ConfigureAwait(false);
            if (fresh.IsSuccess)
                Store(key, fresh.TranslatedText, fresh.BackTranslation);
            return fresh;
        }

        // Deduplicate concurrent identical in-flight requests safely using TryAdd + TaskCompletionSource.
        // Using GetOrAdd directly with an async method can leave a failed Task stuck in `inFlight` forever
        // if `translator` completes synchronously (e.g., missing API key) before GetOrAdd inserts the entry.
        while (true)
        {
            if (inFlight.TryGetValue(key, out var existingTask))
                return await existingTask.WaitAsync(cancellationToken).ConfigureAwait(false);

            var tcs = new TaskCompletionSource<TranslationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (inFlight.TryAdd(key, tcs.Task))
            {
                _ = ExecuteAndCompleteAsync(key, translator, shutdownToken, tcs);
                return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task ExecuteAndCompleteAsync(
        CacheKey key,
        Func<CancellationToken, Task<TranslationResult>> translator,
        CancellationToken shutdownToken,
        TaskCompletionSource<TranslationResult> tcs)
    {
        try
        {
            using var sharedCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            sharedCts.CancelAfter(TimeSpan.FromSeconds(60));

            var result = await translator(sharedCts.Token).ConfigureAwait(false);
            if (result.IsSuccess)
                Store(key, result.TranslatedText, result.BackTranslation);

            // Remove from inFlight BEFORE completing tcs so immediate retries never observe a completed failed task
            inFlight.TryRemove(new KeyValuePair<CacheKey, Task<TranslationResult>>(key, tcs.Task));
            tcs.TrySetResult(result);
        }
        catch (OperationCanceledException oce)
        {
            inFlight.TryRemove(new KeyValuePair<CacheKey, Task<TranslationResult>>(key, tcs.Task));
            tcs.TrySetCanceled(oce.CancellationToken);
        }
        catch (Exception ex)
        {
            inFlight.TryRemove(new KeyValuePair<CacheKey, Task<TranslationResult>>(key, tcs.Task));
            tcs.TrySetException(ex);
        }
        finally
        {
            inFlight.TryRemove(new KeyValuePair<CacheKey, Task<TranslationResult>>(key, tcs.Task));
        }
    }

    public void Store(CacheKey key, string translatedText, string? backTranslation = null, DateTimeOffset? lastUsedUtc = null)
    {
        if (string.IsNullOrWhiteSpace(key.NormalizedText) || string.IsNullOrWhiteSpace(translatedText))
            return;

        var stamp = lastUsedUtc ?? DateTimeOffset.UtcNow;

        lock (lruLock)
        {
            if (map.TryGetValue(key, out var existing))
            {
                existing.Value.TranslatedText = translatedText;
                if (!string.IsNullOrWhiteSpace(backTranslation))
                    existing.Value.BackTranslation = backTranslation;
                existing.Value.LastUsedUtc = stamp;
                lruList.Remove(existing);
                lruList.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<CacheNodeValue>(new CacheNodeValue
            {
                Key = key,
                TranslatedText = translatedText,
                BackTranslation = backTranslation,
                LastUsedUtc = stamp,
            });

            lruList.AddFirst(node);
            map[key] = node;

            var limit = Math.Max(100, MaxEntries);
            while (map.Count > limit && lruList.Last is { } oldest)
            {
                map.Remove(oldest.Value.Key);
                lruList.RemoveLast();
            }
        }
    }

    public void Clear()
    {
        lock (lruLock)
        {
            map.Clear();
            lruList.Clear();
        }
    }

    public void SaveToFile(string filePath, DateTimeOffset? nowUtc = null)
    {
        var cutoff = (nowUtc ?? DateTimeOffset.UtcNow).AddDays(-Math.Max(1, DiskTtlDays));
        List<PersistedCacheEntry> snapshot;
        lock (lruLock)
        {
            snapshot = new List<PersistedCacheEntry>(lruList.Count);
            foreach (var item in lruList)
            {
                // Privacy: keep outgoing user replies in session memory only, and prune expired entries on save
                if (item.Key.Direction == TranslationDirection.Outgoing)
                    continue;

                if (item.LastUsedUtc < cutoff)
                    continue;

                snapshot.Add(new PersistedCacheEntry
                {
                    Text = item.Key.NormalizedText,
                    SourceLanguage = item.Key.SourceLanguage,
                    TargetLanguage = item.Key.TargetLanguage,
                    Direction = item.Key.Direction,
                    Tone = item.Key.Tone,
                    ProviderKey = item.Key.ProviderKey,
                    TranslatedText = item.TranslatedText,
                    BackTranslation = item.BackTranslation,
                    LastUsedUtc = item.LastUsedUtc,
                });
            }
        }

        lock (fileLock)
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = false });
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, filePath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                }
                throw;
            }
        }
    }

    public int LoadFromFile(string filePath, DateTimeOffset? nowUtc = null)
    {
        if (!File.Exists(filePath))
            return 0;

        var info = new FileInfo(filePath);
        if (info.Length <= 0 || info.Length > MaxCacheFileBytes)
            return 0;

        var json = File.ReadAllText(filePath);
        var entries = JsonSerializer.Deserialize<List<PersistedCacheEntry?>>(json);
        if (entries is null || entries.Count == 0)
            return 0;

        var cutoff = (nowUtc ?? DateTimeOffset.UtcNow).AddDays(-Math.Max(1, DiskTtlDays));
        var loaded = 0;

        for (var i = entries.Count - 1; i >= 0; i--)
        {
            var e = entries[i];
            if (e is null || string.IsNullOrWhiteSpace(e.Text) || string.IsNullOrWhiteSpace(e.TranslatedText))
                continue;

            if (e.Direction == TranslationDirection.Outgoing)
                continue;

            if (e.LastUsedUtc != default && e.LastUsedUtc < cutoff)
                continue;

            var key = new CacheKey(
                e.Text,
                e.SourceLanguage ?? string.Empty,
                e.TargetLanguage ?? string.Empty,
                e.Direction,
                e.Tone,
                e.ProviderKey ?? string.Empty);

            Store(key, e.TranslatedText, e.BackTranslation, e.LastUsedUtc == default ? DateTimeOffset.UtcNow : e.LastUsedUtc);
            loaded++;
        }

        return loaded;
    }
}
