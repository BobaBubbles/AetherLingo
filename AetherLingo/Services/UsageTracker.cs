using System.Text.Json;

namespace AetherLingo.Services;

public sealed class UsageBucket
{
    public long ApiRequests { get; set; }
    public long ItemsTranslated { get; set; }
    public long CacheSavedCalls { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CharactersSent { get; set; }
    public long FailedRequests { get; set; }

    public long TotalTokens => InputTokens + OutputTokens;

    public UsageBucket Clone() => new()
    {
        ApiRequests = ApiRequests,
        ItemsTranslated = ItemsTranslated,
        CacheSavedCalls = CacheSavedCalls,
        InputTokens = InputTokens,
        OutputTokens = OutputTokens,
        CharactersSent = CharactersSent,
        FailedRequests = FailedRequests,
    };
}

public sealed class PersistedUsageData
{
    public string DayKey { get; set; } = string.Empty;
    public string MonthKey { get; set; } = string.Empty;
    public UsageBucket Today { get; set; } = new();
    public UsageBucket ThisMonth { get; set; } = new();
    public UsageBucket AllTime { get; set; } = new();
}

public sealed record UsageSnapshot(
    string DayKey,
    string MonthKey,
    int RequestsLastMinute,
    UsageBucket Session,
    UsageBucket Today,
    UsageBucket ThisMonth,
    UsageBucket AllTime);

/// <summary>
/// Thread-safe API usage tracker for AetherLingo.
/// Tracks Session, Today, This Month, All-Time requests, tokens, characters, cache savings,
/// and rolling 60-second RPM with lightweight JSON persistence.
/// </summary>
public sealed class UsageTracker
{
    private readonly object gate = new();
    private readonly object fileLock = new();
    private readonly Queue<DateTimeOffset> recentRequestTimestampsUtc = new();

    private string dayKey;
    private string monthKey;
    private UsageBucket session = new();
    private UsageBucket today = new();
    private UsageBucket thisMonth = new();
    private UsageBucket allTime = new();

    public UsageTracker(DateTime? nowLocal = null)
    {
        var now = nowLocal ?? DateTime.Now;
        dayKey = FormatDay(now);
        monthKey = FormatMonth(now);
    }

    public void RecordApiCall(
        int itemsTranslated,
        int charactersSent,
        int inputTokens,
        int outputTokens,
        bool success,
        DateTime? nowLocal = null,
        DateTimeOffset? nowUtc = null)
    {
        var local = nowLocal ?? DateTime.Now;
        var utc = nowUtc ?? DateTimeOffset.UtcNow;

        lock (gate)
        {
            RollOverIfNeededLocked(local);

            recentRequestTimestampsUtc.Enqueue(utc);
            PruneOldTimestampsLocked(utc);

            ApplyApiCall(session, itemsTranslated, charactersSent, inputTokens, outputTokens, success);
            ApplyApiCall(today, itemsTranslated, charactersSent, inputTokens, outputTokens, success);
            ApplyApiCall(thisMonth, itemsTranslated, charactersSent, inputTokens, outputTokens, success);
            ApplyApiCall(allTime, itemsTranslated, charactersSent, inputTokens, outputTokens, success);
        }
    }

    public void RecordCacheHit(int savedItems = 1, DateTime? nowLocal = null)
    {
        if (savedItems <= 0)
            return;

        var local = nowLocal ?? DateTime.Now;
        lock (gate)
        {
            RollOverIfNeededLocked(local);

            session.CacheSavedCalls += savedItems;
            today.CacheSavedCalls += savedItems;
            thisMonth.CacheSavedCalls += savedItems;
            allTime.CacheSavedCalls += savedItems;
        }
    }

    public UsageSnapshot GetSnapshot(DateTime? nowLocal = null, DateTimeOffset? nowUtc = null)
    {
        var local = nowLocal ?? DateTime.Now;
        var utc = nowUtc ?? DateTimeOffset.UtcNow;

        lock (gate)
        {
            RollOverIfNeededLocked(local);
            PruneOldTimestampsLocked(utc);

            return new UsageSnapshot(
                DayKey: dayKey,
                MonthKey: monthKey,
                RequestsLastMinute: recentRequestTimestampsUtc.Count,
                Session: session.Clone(),
                Today: today.Clone(),
                ThisMonth: thisMonth.Clone(),
                AllTime: allTime.Clone());
        }
    }

    public void ResetAll(DateTime? nowLocal = null)
    {
        var local = nowLocal ?? DateTime.Now;
        lock (gate)
        {
            dayKey = FormatDay(local);
            monthKey = FormatMonth(local);
            session = new UsageBucket();
            today = new UsageBucket();
            thisMonth = new UsageBucket();
            allTime = new UsageBucket();
            recentRequestTimestampsUtc.Clear();
        }
    }

    public void SaveToFile(string filePath, DateTime? nowLocal = null)
    {
        PersistedUsageData payload;
        var local = nowLocal ?? DateTime.Now;

        lock (gate)
        {
            RollOverIfNeededLocked(local);
            payload = new PersistedUsageData
            {
                DayKey = dayKey,
                MonthKey = monthKey,
                Today = today.Clone(),
                ThisMonth = thisMonth.Clone(),
                AllTime = allTime.Clone(),
            };
        }

        lock (fileLock)
        {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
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

    public bool LoadFromFile(string filePath, DateTime? nowLocal = null)
    {
        if (!File.Exists(filePath))
            return false;

        var json = File.ReadAllText(filePath);
        var data = JsonSerializer.Deserialize<PersistedUsageData>(json);
        if (data is null)
            return false;

        var local = nowLocal ?? DateTime.Now;
        lock (gate)
        {
            dayKey = string.IsNullOrWhiteSpace(data.DayKey) ? FormatDay(local) : data.DayKey;
            monthKey = string.IsNullOrWhiteSpace(data.MonthKey) ? FormatMonth(local) : data.MonthKey;
            today = data.Today ?? new UsageBucket();
            thisMonth = data.ThisMonth ?? new UsageBucket();
            allTime = data.AllTime ?? new UsageBucket();
            RollOverIfNeededLocked(local);
        }

        return true;
    }

    private void RollOverIfNeededLocked(DateTime localNow)
    {
        var currentDay = FormatDay(localNow);
        if (!string.Equals(dayKey, currentDay, StringComparison.Ordinal))
        {
            dayKey = currentDay;
            today = new UsageBucket();
        }

        var currentMonth = FormatMonth(localNow);
        if (!string.Equals(monthKey, currentMonth, StringComparison.Ordinal))
        {
            monthKey = currentMonth;
            thisMonth = new UsageBucket();
        }
    }

    private void PruneOldTimestampsLocked(DateTimeOffset utcNow)
    {
        var cutoff = utcNow.AddSeconds(-60);
        while (recentRequestTimestampsUtc.Count > 0 && recentRequestTimestampsUtc.Peek() < cutoff)
            recentRequestTimestampsUtc.Dequeue();
    }

    private static void ApplyApiCall(
        UsageBucket bucket,
        int itemsTranslated,
        int charactersSent,
        int inputTokens,
        int outputTokens,
        bool success)
    {
        bucket.ApiRequests++;
        bucket.CharactersSent += Math.Max(0, charactersSent);
        bucket.InputTokens += Math.Max(0, inputTokens);
        bucket.OutputTokens += Math.Max(0, outputTokens);
        if (success)
            bucket.ItemsTranslated += Math.Max(0, itemsTranslated);
        else
            bucket.FailedRequests++;
    }

    private static string FormatDay(DateTime dt) => dt.ToString("yyyy-MM-dd");
    private static string FormatMonth(DateTime dt) => dt.ToString("yyyy-MM");
}
