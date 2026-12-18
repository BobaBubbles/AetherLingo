using AetherLingo.Models;

namespace AetherLingo.Chat;

/// <summary>
/// Groups rapid consecutive party chat lines from the same sender (e.g., 10-15 line raid strat macros)
/// into a single ChatRecord with strict line, character, and duration caps to prevent spam amplification.
/// </summary>
public sealed class MacroBurstBuffer
{
    public const int MaxBurstLines = 20;
    public const int MaxBurstChars = 1500;
    public const int MaxBurstDurationMs = 2500;

    private sealed class PendingBurst
    {
        public required ChatRecord Record { get; init; }
        public required bool ShouldAutoTranslate { get; set; }
        public required DateTimeOffset StartedUtc { get; init; }
        public required DateTimeOffset LastUpdatedUtc { get; set; }
    }

    private readonly object gate = new();
    private readonly Dictionary<string, PendingBurst> activeBursts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Attempts to merge a newly arrived line into an active burst from the same sender.
    /// Enforces max line count, max char length, and max total burst duration caps.
    /// </summary>
    public bool TryMergeIntoExisting(
        string senderKey,
        string lineText,
        bool shouldAutoTranslate,
        int windowMs,
        DateTimeOffset nowUtc,
        out ChatRecord? mergedInto)
    {
        mergedInto = null;
        if (windowMs <= 0 || string.IsNullOrWhiteSpace(senderKey))
            return false;

        lock (gate)
        {
            if (activeBursts.TryGetValue(senderKey, out var existing))
            {
                var elapsedSinceLast = (nowUtc - existing.LastUpdatedUtc).TotalMilliseconds;
                var totalDuration = (nowUtc - existing.StartedUtc).TotalMilliseconds;
                var projectedLength = existing.Record.OriginalText.Length + 1 + lineText.Length;

                if (elapsedSinceLast <= windowMs
                    && totalDuration <= MaxBurstDurationMs
                    && existing.Record.LineCount < MaxBurstLines
                    && projectedLength <= MaxBurstChars
                    && existing.Record.Status == TranslationStatus.None)
                {
                    existing.Record.OriginalText = $"{existing.Record.OriginalText}\n{lineText}";
                    existing.Record.LineCount++;
                    existing.Record.IsMacroGroup = true;
                    existing.ShouldAutoTranslate |= shouldAutoTranslate;
                    existing.LastUpdatedUtc = nowUtc;
                    mergedInto = existing.Record;
                    return true;
                }

                activeBursts.Remove(senderKey);
            }

            return false;
        }
    }

    /// <summary>
    /// Starts tracking a newly created ChatRecord as the head of a potential macro burst for its sender.
    /// </summary>
    public void StartBurst(ChatRecord record, bool shouldAutoTranslate, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(record.SenderKey))
            return;

        lock (gate)
        {
            activeBursts[record.SenderKey] = new PendingBurst
            {
                Record = record,
                ShouldAutoTranslate = shouldAutoTranslate,
                StartedUtc = nowUtc,
                LastUpdatedUtc = nowUtc,
            };
        }
    }

    /// <summary>
    /// Returns any bursts that have been quiet for at least windowMs (or exceeded MaxBurstDurationMs)
    /// and removes them from the pending buffer.
    /// </summary>
    public List<(ChatRecord Record, bool ShouldAutoTranslate)> FlushSettled(int windowMs, DateTimeOffset nowUtc)
    {
        var ready = new List<(ChatRecord, bool)>();
        lock (gate)
        {
            if (activeBursts.Count == 0)
                return ready;

            List<string>? toRemove = null;
            foreach (var (senderKey, burst) in activeBursts)
            {
                var quietMs = (nowUtc - burst.LastUpdatedUtc).TotalMilliseconds;
                var totalMs = (nowUtc - burst.StartedUtc).TotalMilliseconds;
                if (quietMs >= windowMs || totalMs >= MaxBurstDurationMs)
                {
                    ready.Add((burst.Record, burst.ShouldAutoTranslate));
                    toRemove ??= [];
                    toRemove.Add(senderKey);
                }
            }

            if (toRemove is not null)
            {
                foreach (var key in toRemove)
                    activeBursts.Remove(key);
            }
        }

        return ready;
    }

    public void Clear()
    {
        lock (gate)
        {
            activeBursts.Clear();
        }
    }
}
