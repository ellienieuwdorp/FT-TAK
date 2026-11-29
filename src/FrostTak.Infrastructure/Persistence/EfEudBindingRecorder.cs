using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Ports;

namespace FrostTak.Infrastructure.Persistence;

/// <summary>
/// EF Core <see cref="IEudBindingRecorder"/>: upserts <see cref="StoredEud.Username"/>
/// and backfills <c>IssuedCertificate.EudUid</c> (+ <c>Username</c> from the
/// cert CN when unset — CN == username by the enrollment invariant). An EUD row
/// that has not sent a presence report yet is created as a stub so the binding
/// survives until the first report folds the takv fields in.
/// </summary>
public sealed class EfEudBindingRecorder(IDbContextFactory<TakDbContext> factory, ISystemClock clock)
    : IEudBindingRecorder
{
    public async Task RecordUserEudAsync(string username, string eudUid, CancellationToken ct, string? remoteIp = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        BindEud(db, await db.Euds.FirstOrDefaultAsync(e => e.Uid == eudUid, ct), eudUid, username, remoteIp);
        await db.SaveChangesAsync(ct);
    }

    public async Task RecordCertEudAsync(
        string certSerial, string? commonName, string eudUid, CancellationToken ct,
        DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null, string? remoteIp = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct);

        // Serials differ in case/leading zeros between the handshake and the
        // issuance record, so match on the normalized form in memory.
        var target = Normalize(certSerial);
        var cert = (await db.IssuedCertificates.ToListAsync(ct))
            .FirstOrDefault(c => Normalize(c.SerialNumber) == target);
        if (cert is not null)
        {
            cert.EudUid = eudUid;
            cert.Username ??= commonName;
        }
        else
        {
            // Self-register: this cert was issued before the ledger tracked
            // serials (or by another instance). Recording it from the live
            // handshake keeps the admin view truthful instead of "none".
            db.IssuedCertificates.Add(new Domain.Pki.IssuedCertificate
            {
                Id = certSerial,
                CommonName = commonName ?? "",
                SerialNumber = certSerial,
                IssuedAt = notBefore ?? clock.UtcNow,
                NotAfter = notAfter ?? clock.UtcNow.AddYears(2),
                Username = commonName,
                EudUid = eudUid,
            });
        }

        if (commonName is not null)
        {
            BindEud(db, await db.Euds.FirstOrDefaultAsync(e => e.Uid == eudUid, ct), eudUid, commonName, remoteIp);
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task<string?> UidForCertSerialAsync(string certSerial, CancellationToken ct)
    {
        var target = Normalize(certSerial);
        if (target is null)
        {
            return null;
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        // Serials differ in case/leading zeros between the handshake and the
        // issuance record (same reason RecordCertEudAsync matches in memory);
        // the cert table is one row per enrolled device, so this scan is cheap.
        return (await db.IssuedCertificates.ToListAsync(ct))
            .FirstOrDefault(c => !string.IsNullOrEmpty(c.EudUid) && Normalize(c.SerialNumber) == target)
            ?.EudUid;
    }

    private void BindEud(TakDbContext db, StoredEud? row, string eudUid, string username, string? remoteIp = null)
    {
        if (row is null)
        {
            db.Euds.Add(new StoredEud { Uid = eudUid, Username = username, LastSeen = clock.UtcNow, LastIp = remoteIp });
        }
        else
        {
            row.Username = username;
            if (remoteIp is not null)
            {
                row.LastIp = remoteIp;
            }
        }
    }

    // Same normalization as the connection registry: uppercase hex, no
    // separators, no leading zeros (kept local — Infrastructure cannot see Api).
    private static string? Normalize(string? serial) =>
        string.IsNullOrEmpty(serial)
            ? null
            : serial.Replace(":", "").Replace(" ", "").TrimStart('0').ToUpperInvariant() is { Length: > 0 } s ? s : "0";
}
