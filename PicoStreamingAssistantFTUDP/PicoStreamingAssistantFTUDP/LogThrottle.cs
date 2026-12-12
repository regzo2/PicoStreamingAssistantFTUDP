using Microsoft.Extensions.Logging;

namespace Pico4SAFTExtTrackingModule;

/// <summary>
/// Rate-limits repeated probe/fault messages on a 30-second monotonic window and ensures
/// exception details are materialized into the formatted text for VRCFaceTracking's ProxyLogger.
/// </summary>
internal sealed class LogThrottle
{
    private static readonly TimeSpan s_window = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_pollInterval = TimeSpan.FromSeconds(1);
    private const int MaxEntries = 64;

    private readonly object _gate = new();
    private readonly Func<ILogger?> _sink;
    private readonly TimeProvider _time;
    private readonly Dictionary<EntryKey, EntryState> _entries = [];
    private long? _lastPollAt;

    public LogThrottle(Func<ILogger?> sink, TimeProvider time)
    {
        _sink = sink;
        _time = time;
        Immediate = new Adapter(this, throttled: false);
        Throttled = new Adapter(this, throttled: true);
    }

    public ILogger Immediate { get; }
    public ILogger Throttled { get; }

    public void FlushDueSummaries()
    {
        ILogger? target = _sink();
        if (target is null)
            return;

        long now = _time.GetTimestamp();
        List<(LogLevel Level, string Label, long Count)>? pending = null;

        lock (_gate)
        {
            if (_lastPollAt is { } lastPoll && _time.GetElapsedTime(lastPoll) < s_pollInterval)
                return;

            _lastPollAt = now;
            if (_entries.Count == 0)
                return;

            List<EntryKey>? expiredIdleKeys = null;
            foreach (var (key, entry) in _entries)
            {
                if (_time.GetElapsedTime(entry.WindowStartedAt) < s_window)
                    continue;

                if (entry.Suppressed > 0 && entry.Level >= LogLevel.Warning)
                {
                    pending ??= [];
                    pending.Add((entry.Level, entry.Label, entry.Suppressed));
                }

                entry.Suppressed = 0;
                entry.WindowStartedAt = now;

                if (_time.GetElapsedTime(entry.LastSeenAt) >= s_window)
                {
                    expiredIdleKeys ??= [];
                    expiredIdleKeys.Add(key);
                }
            }

            if (expiredIdleKeys is not null)
            {
                foreach (EntryKey key in expiredIdleKeys)
                    _entries.Remove(key);
            }
        }

        if (pending is not null)
        {
            foreach (var (level, label, count) in pending)
                WriteSummary(target, level, label, count);
        }
    }

    public void FlushAll(bool clear = false)
    {
        ILogger? target = _sink();
        long now = _time.GetTimestamp();
        List<(LogLevel Level, string Label, long Count)>? pending = null;

        lock (_gate)
        {
            foreach (EntryState entry in _entries.Values)
            {
                if (entry.Suppressed > 0 && entry.Level >= LogLevel.Warning)
                {
                    pending ??= [];
                    pending.Add((entry.Level, entry.Label, entry.Suppressed));
                }

                entry.Suppressed = 0;
                entry.WindowStartedAt = now;
            }

            if (clear)
                _entries.Clear();
        }

        if (target is not null && pending is not null)
        {
            foreach (var (level, label, count) in pending)
                WriteSummary(target, level, label, count);
        }
    }

    private void LogCore<TState>(
        bool throttled,
        LogLevel level,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        ILogger? target = _sink();
        if (target is null || !SafeIsEnabled(target, level))
            return;

        if (!throttled)
        {
            SafeWrite(target, level, eventId, state, exception, formatter);
            return;
        }

        long now = _time.GetTimestamp();
        string label = !string.IsNullOrEmpty(eventId.Name)
            ? eventId.Name
            : ExtractTemplate(state) ?? "PICO";
        var key = new EntryKey(level, eventId.Id, label, exception?.GetType());

        (LogLevel Level, string Label, long Count)? summaryToWrite = null;
        bool writeDetail = false;

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out EntryState? existing))
            {
                if (_time.GetElapsedTime(existing.LastSeenAt) < s_window)
                {
                    if (_time.GetElapsedTime(existing.WindowStartedAt) >= s_window)
                    {
                        if (level >= LogLevel.Warning)
                            summaryToWrite = (existing.Level, existing.Label, existing.Suppressed + 1);

                        existing.Suppressed = 0;
                        existing.WindowStartedAt = now;
                        existing.LastSeenAt = now;
                    }
                    else
                    {
                        existing.Suppressed++;
                        existing.LastSeenAt = now;
                    }
                }
                else
                {
                    if (existing.Suppressed > 0 && existing.Level >= LogLevel.Warning)
                        summaryToWrite = (existing.Level, existing.Label, existing.Suppressed);

                    _entries[key] = new EntryState(level, label, now);
                    writeDetail = true;
                }
            }
            else
            {
                if (_entries.Count >= MaxEntries)
                {
                    var oldest = _entries.MinBy(kvp => kvp.Value.LastSeenAt);
                    if (oldest.Value.Suppressed > 0 && oldest.Value.Level >= LogLevel.Warning)
                        summaryToWrite = (oldest.Value.Level, oldest.Value.Label, oldest.Value.Suppressed);

                    _entries.Remove(oldest.Key);
                }

                _entries[key] = new EntryState(level, label, now);
                writeDetail = true;
            }
        }

        if (summaryToWrite is { } summary)
            WriteSummary(target, summary.Level, summary.Label, summary.Count);

        if (writeDetail)
            SafeWrite(target, level, eventId, state, exception, formatter);
    }

    private static bool SafeIsEnabled(ILogger target, LogLevel level)
    {
        try { return target.IsEnabled(level); }
        catch { return false; }
    }

    private static void SafeWrite<TState>(
        ILogger target,
        LogLevel level,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        try
        {
            target.Log(level, eventId, state, exception, (s, ex) =>
            {
                string text = formatter(s, ex);
                if (ex is null)
                    return text;

                string detail = ex.ToString();
                return text.Contains(detail, StringComparison.Ordinal)
                    ? text
                    : $"{text}{Environment.NewLine}{detail}";
            });
        }
        catch
        {
        }
    }

    private static void WriteSummary(ILogger target, LogLevel level, string label, long count)
    {
        string message = $"Previous event '{label}' repeated {count} more time(s).";
        SafeWrite(target, level, new EventId(0, label + "Summary"), message, null, static (msg, _) => msg);
    }

    private static string? ExtractTemplate<TState>(TState state)
    {
        if (state is IReadOnlyList<KeyValuePair<string, object?>> list)
        {
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (list[i].Key == "{OriginalFormat}")
                    return list[i].Value as string;
            }
        }
        return null;
    }

    private readonly record struct EntryKey(LogLevel Level, int EventId, string Label, Type? ExceptionType);

    private sealed class EntryState(LogLevel level, string label, long now)
    {
        public LogLevel Level { get; } = level;
        public string Label { get; } = label;
        public long WindowStartedAt { get; set; } = now;
        public long LastSeenAt { get; set; } = now;
        public long Suppressed { get; set; }
    }

    private sealed class Adapter(LogThrottle owner, bool throttled) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            owner._sink() is { } target && SafeIsEnabled(target, logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            owner.LogCore(throttled, logLevel, eventId, state, exception, formatter);
    }
}
