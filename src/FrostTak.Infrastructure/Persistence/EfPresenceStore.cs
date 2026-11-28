using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Ports;
using FrostTak.Domain.Cot;
using FrostTak.Domain.Presence;

namespace FrostTak.Infrastructure.Persistence;

public sealed class EfPresenceStore(IDbContextFactory<TakDbContext> factory) : IPresenceStore
{
    public async Task<Eud> UpsertFromReportAsync(CotEvent report, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.Euds.FirstOrDefaultAsync(x => x.Uid == report.Uid, ct);
        var folded = (row is null ? null : Map(row))?.WithReport(report) ?? Eud.FromReport(report);

        if (row is null)
        {
            db.Euds.Add(ToRow(folded));
        }
        else
        {
            Apply(folded, row);
        }

        await db.SaveChangesAsync(ct);
        return folded;
    }

    public async Task<bool> DeleteAsync(string uid, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Euds.Where(x => x.Uid == uid).ExecuteDeleteAsync(ct) > 0;
    }

    public async Task<IReadOnlyList<Eud>> GetOnlineAsync(DateTimeOffset since, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.Euds
            .AsNoTracking()
            .Where(x => x.LastSeen >= since)
            .OrderByDescending(x => x.LastSeen)
            .ToListAsync(ct);
        return rows.Select(Map).ToList();
    }

    private static Eud Map(StoredEud r) => new()
    {
        Uid = r.Uid,
        Callsign = r.Callsign,
        TeamName = r.TeamName,
        TeamRole = r.TeamRole,
        Platform = r.Platform,
        TakVersion = r.TakVersion,
        Device = r.Device,
        Os = r.Os,
        LastPoint = new CotPoint(r.Lat, r.Lon, r.Hae, r.Ce, r.Le),
        LastSeen = r.LastSeen,
    };

    private static StoredEud ToRow(Eud e)
    {
        var r = new StoredEud { Uid = e.Uid };
        Apply(e, r);
        return r;
    }

    private static void Apply(Eud e, StoredEud r)
    {
        r.Callsign = e.Callsign;
        r.TeamName = e.TeamName;
        r.TeamRole = e.TeamRole;
        r.Platform = e.Platform;
        r.TakVersion = e.TakVersion;
        r.Device = e.Device;
        r.Os = e.Os;
        r.Lat = e.LastPoint.Lat;
        r.Lon = e.LastPoint.Lon;
        r.Hae = e.LastPoint.Hae;
        r.Ce = e.LastPoint.Ce;
        r.Le = e.LastPoint.Le;
        r.LastSeen = e.LastSeen;
    }
}
