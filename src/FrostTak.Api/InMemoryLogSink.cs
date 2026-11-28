namespace FrostTak.Api;

/// <summary>
/// A bounded in-memory ring buffer of recent log events, fed by
/// <see cref="InMemoryLogSinkProvider"/> and read by the admin Logs page
/// (GET /api/logs). Every category is captured — the UI filters client-side —
/// except the sink's own, to avoid feedback loops. Thread-safe via a lock;
/// a monotonic sequence number lets pollers cursor past what they've seen.
/// </summary>
public sealed class InMemoryLogSink
{
    public const int Capacity = 2000;

    public sealed record Entry(
        long Seq,
        DateTimeOffset Timestamp,
        LogLevel Level,
        string Category,
        string Message,
        string? Exception);

    private readonly object _gate = new();
    private readonly Queue<Entry> _entries = new(Capacity);
    private long _seq;

    public void Add(DateTimeOffset timestamp, LogLevel level, string category, string message, Exception? exception)
    {
        lock (_gate)
        {
            if (_entries.Count >= Capacity)
            {
                _entries.Dequeue();
            }

            _entries.Enqueue(new Entry(++_seq, timestamp, level, category, message, exception?.ToString()));
        }
    }

    /// <summary>Current cursor — the seq of the newest captured entry (0 when empty).</summary>
    public long LastSeq
    {
        get { lock (_gate) { return _seq; } }
    }

    /// <summary>
    /// Drops buffered entries older than <paramref name="cutoff"/> (entries are
    /// appended in time order, so this pops from the front). Returns the count
    /// removed — used by the scheduled log-cleanup job.
    /// </summary>
    public int PurgeOlderThan(DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            var before = _entries.Count;
            while (_entries.Count > 0 && _entries.Peek().Timestamp < cutoff)
            {
                _entries.Dequeue();
            }

            return before - _entries.Count;
        }
    }

    /// <summary>
    /// Entries with Seq &gt; <paramref name="after"/>, oldest-first, optionally
    /// filtered to a minimum level and a case-insensitive substring over
    /// category + message, capped at <paramref name="limit"/>.
    /// </summary>
    public (IReadOnlyList<Entry> Entries, long LastSeq) Read(long after, int limit, LogLevel? minLevel, string? contains)
    {
        lock (_gate)
        {
            List<Entry> result = [];
            foreach (var e in _entries)
            {
                if (e.Seq <= after) continue;
                if (minLevel is { } min && e.Level < min) continue;
                if (!string.IsNullOrEmpty(contains)
                    && !e.Message.Contains(contains, StringComparison.OrdinalIgnoreCase)
                    && !e.Category.Contains(contains, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add(e);
                if (result.Count >= limit) break;
            }

            return (result, _seq);
        }
    }
}

/// <summary>Routes every logger's events into the shared <see cref="InMemoryLogSink"/>.</summary>
public sealed class InMemoryLogSinkProvider(InMemoryLogSink sink) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new SinkLogger(sink, categoryName);

    public void Dispose()
    {
    }

    private sealed class SinkLogger(InMemoryLogSink sink, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None
            // Never capture our own plumbing — a logger inside the sink's
            // namespace writing about the sink would loop forever.
            && !category.StartsWith(nameof(InMemoryLogSink), StringComparison.Ordinal)
            && !category.StartsWith("FrostTak.Api.InMemoryLogSink", StringComparison.Ordinal);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            sink.Add(DateTimeOffset.UtcNow, logLevel, category, formatter(state, exception), exception);
        }
    }
}
