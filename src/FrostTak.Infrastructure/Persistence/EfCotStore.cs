using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Ports;
using FrostTak.Domain.Cot;

namespace FrostTak.Infrastructure.Persistence;

public sealed class EfCotStore(IDbContextFactory<TakDbContext> factory, ISystemClock clock) : ICotStore
{
    public async Task SaveAsync(CotEvent evt, string sourceId, IReadOnlyCollection<string>? channels, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.CotEvents.Add(new StoredCotEvent
        {
            Uid = evt.Uid,
            Type = evt.Type,
            How = evt.How,
            Time = evt.Time,
            Start = evt.Start,
            Stale = evt.Stale,
            Lat = evt.Point.Lat,
            Lon = evt.Point.Lon,
            Hae = evt.Point.Hae,
            Ce = evt.Point.Ce,
            Le = evt.Point.Le,
            Callsign = evt.Callsign,
            TeamName = evt.TeamName,
            TeamRole = evt.TeamRole,
            DetailXml = evt.DetailXml,
            RawXml = evt.RawXml,
            SourceId = sourceId,
            // null (untagged, __ANON__ lane) and EMPTY (sender muted every
            // publish channel — visible to nobody) must round-trip distinctly:
            // empty persists as "" so replays/backfills stay silenced.
            Channels = channels is null ? null : string.Join(',', channels),
            ReceivedAt = clock.UtcNow,
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<CotEvent>> GetRecentAsync(int limit, CancellationToken ct)
    {
        // The journal holds every revision of an object (a shape recoloured in
        // ATAK is a new row with the same uid). The map wants current state, so
        // return only the NEWEST event per uid — otherwise a poll can resurrect
        // an older revision over a fresher realtime frame and edits appear to
        // revert. Scan depth is bounded; chatty uids (SA beacons) dominate the
        // tail, so scan generously past the target.
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.CotEvents
            .AsNoTracking()
            .OrderByDescending(x => x.Id)
            .Take(Math.Max(limit * 10, 2000))
            .ToListAsync(ct);

        var seen = new HashSet<string>();
        var latest = new List<StoredCotEvent>();
        foreach (var row in rows) // newest-first: first occurrence wins
        {
            if (seen.Add(row.Uid))
            {
                latest.Add(row);
                if (latest.Count >= limit)
                {
                    break;
                }
            }
        }

        return latest.Select(Map).ToList();
    }

    public async Task<IReadOnlyList<CotEvent>> GetRecentByTypePrefixAsync(string typePrefix, int limit, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.CotEvents
            .AsNoTracking()
            .Where(x => x.Type.StartsWith(typePrefix))
            .OrderByDescending(x => x.Id)
            .Take(limit)
            .ToListAsync(ct);
        return rows.Select(Map).ToList();
    }

    public async Task<CotEvent?> GetLatestByUidAsync(string uid, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.CotEvents
            .AsNoTracking()
            .Where(x => x.Uid == uid)
            .OrderByDescending(x => x.Id)
            .FirstOrDefaultAsync(ct);
        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<(CotEvent Event, DateTimeOffset ReceivedAt)>> SearchLatestAsync(
        string query, int limit, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = query.Trim().ToLowerInvariant();

        // Newest row per matching uid: the same "no newer revision exists" shape
        // the retention sweep uses, so it translates to EXISTS on both providers.
        // ToLower().Contains() is translatable on SQLite and Npgsql alike.
        var rows = await db.CotEvents
            .AsNoTracking()
            .Where(x => (x.Callsign != null && x.Callsign.ToLower().Contains(q))
                        || x.Uid.ToLower().Contains(q))
            .Where(x => !x.Type.StartsWith("b-t-f") && !x.Type.StartsWith("t-x"))
            .Where(x => !db.CotEvents.Any(n => n.Uid == x.Uid && n.Id > x.Id))
            .OrderByDescending(x => x.ReceivedAt)
            .Take(Math.Clamp(limit, 1, 100))
            .ToListAsync(ct);

        return rows.Select(r => (Map(r), r.ReceivedAt)).ToList();
    }

    public async Task DeleteByUidAsync(string uid, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.CotEvents.Where(x => x.Uid == uid).ExecuteDeleteAsync(ct);
    }

    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, bool keepLatestPerUid, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (!keepLatestPerUid)
        {
            return await db.CotEvents.Where(x => x.ReceivedAt < cutoff).ExecuteDeleteAsync(ct);
        }

        // "Old AND a newer revision of the same uid exists" — deletes history but
        // leaves each uid's newest row, translating to a plain EXISTS on both
        // SQLite and Postgres.
        return await db.CotEvents
            .Where(x => x.ReceivedAt < cutoff &&
                        db.CotEvents.Any(n => n.Uid == x.Uid &&
                            (n.ReceivedAt > x.ReceivedAt || (n.ReceivedAt == x.ReceivedAt && n.Id > x.Id))))
            .ExecuteDeleteAsync(ct);
    }

    public async Task<int> TrimToMaxPerUidAsync(int maxPerUid, CancellationToken ct)
    {
        if (maxPerUid <= 0)
        {
            return 0;
        }

        await using var db = await factory.CreateDbContextAsync(ct);

        // Per-uid + indexed, not a correlated COUNT over the whole table (which
        // was O(n²) and timed out): find the uids exceeding the cap, then for
        // each delete everything but its newest N rows.
        var uids = await db.CotEvents
            .GroupBy(x => x.Uid)
            .Where(g => g.Count() > maxPerUid)
            .Select(g => g.Key)
            .ToListAsync(ct);

        var deleted = 0;
        foreach (var uid in uids)
        {
            var keep = await db.CotEvents
                .Where(x => x.Uid == uid)
                .OrderByDescending(x => x.ReceivedAt).ThenByDescending(x => x.Id)
                .Take(maxPerUid)
                .Select(x => x.Id)
                .ToListAsync(ct);

            deleted += await db.CotEvents
                .Where(x => x.Uid == uid && !keep.Contains(x.Id))
                .ExecuteDeleteAsync(ct);
        }

        return deleted;
    }

    public async Task<IReadOnlyList<(CotEvent Event, DateTimeOffset ReceivedAt)>> GetHistoryAsync(
        DateTimeOffset? from, DateTimeOffset? to, string? uid, int limit, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.CotEvents.AsNoTracking().AsQueryable();
        if (from is { } f)
        {
            q = q.Where(x => x.ReceivedAt >= f);
        }

        if (to is { } t)
        {
            q = q.Where(x => x.ReceivedAt <= t);
        }

        if (!string.IsNullOrWhiteSpace(uid))
        {
            q = q.Where(x => x.Uid == uid);
        }

        var rows = await q.OrderBy(x => x.ReceivedAt).ThenBy(x => x.Id).Take(limit).ToListAsync(ct);
        return rows.Select(r => (Map(r), r.ReceivedAt)).ToList();
    }

    private static CotEvent Map(StoredCotEvent r) => new()
    {
        Uid = r.Uid,
        Type = r.Type,
        How = r.How,
        Time = r.Time,
        Start = r.Start,
        Stale = r.Stale,
        Point = new CotPoint(r.Lat, r.Lon, r.Hae, r.Ce, r.Le),
        Callsign = r.Callsign,
        TeamName = r.TeamName,
        TeamRole = r.TeamRole,
        DetailXml = r.DetailXml,
        RawXml = r.RawXml,
        Channels = r.Channels is null ? null : r.Channels.Length == 0 ? [] : r.Channels.Split(','),
    };
}
