using FrostTak.Domain.Cot;

namespace FrostTak.Application.Ports;

/// <summary>Durable history of ingested CoT events (the write-side journal).</summary>
public interface ICotStore
{
    Task SaveAsync(CotEvent evt, string sourceId, IReadOnlyCollection<string>? channels, CancellationToken ct);

    Task<IReadOnlyList<CotEvent>> GetRecentAsync(int limit, CancellationToken ct);

    /// <summary>Most recent events whose type starts with <paramref name="typePrefix"/> (e.g. <c>b-t-f</c> for GeoChat).</summary>
    Task<IReadOnlyList<CotEvent>> GetRecentByTypePrefixAsync(string typePrefix, int limit, CancellationToken ct);

    /// <summary>The newest stored event for one UID, or null.</summary>
    Task<CotEvent?> GetLatestByUidAsync(string uid, CancellationToken ct);

    /// <summary>
    /// The newest revision of every uid whose callsign or uid contains
    /// <paramref name="query"/> (case-insensitive) — i.e. "what's on the board
    /// matching this name", regardless of how long ago it was updated. Chat
    /// (<c>b-t-f</c>) and protocol (<c>t-x</c>) events are excluded; newest first,
    /// paired with the server receive time so callers can report staleness.
    /// </summary>
    Task<IReadOnlyList<(CotEvent Event, DateTimeOffset ReceivedAt)>> SearchLatestAsync(
        string query, int limit, CancellationToken ct);

    /// <summary>Remove every stored revision of one UID (a deleted object must not resurrect via the journal).</summary>
    Task DeleteByUidAsync(string uid, CancellationToken ct);

    /// <summary>
    /// Historical events for the timeline/replay, oldest-first, optionally bounded
    /// by received-time window and UID. Each stored revision is returned (so a
    /// moving track replays), paired with its server receive time.
    /// </summary>
    Task<IReadOnlyList<(CotEvent Event, DateTimeOffset ReceivedAt)>> GetHistoryAsync(
        DateTimeOffset? from, DateTimeOffset? to, string? uid, int limit, CancellationToken ct);

    /// <summary>
    /// Retention sweep: delete journal rows received before <paramref name="cutoff"/>.
    /// With <paramref name="keepLatestPerUid"/> each uid's newest row survives even
    /// when old, so long-lived map objects don't vanish. Returns rows deleted.
    /// </summary>
    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, bool keepLatestPerUid, CancellationToken ct);

    /// <summary>Trim each uid's stored events to the newest <paramref name="maxPerUid"/>; returns rows deleted.</summary>
    Task<int> TrimToMaxPerUidAsync(int maxPerUid, CancellationToken ct);
}
