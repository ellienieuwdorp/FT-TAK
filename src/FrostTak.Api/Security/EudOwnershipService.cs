using Microsoft.EntityFrameworkCore;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api.Security;

/// <summary>
/// Cached EUD → owner-username lookups (from the <c>euds</c> table, which the
/// binding recorder keeps current). Used by the stream fan-out to deliver
/// identity-addressed traffic (chat DMs) to EVERY session the owner has open —
/// all their devices and their web logins — not just the one addressed
/// callsign. Cache refreshes lazily every few seconds; a stale answer only
/// delays multi-device delivery by that window.
/// </summary>
public interface IEudOwnership
{
    string? OwnerOfUid(string? uid);

    string? OwnerOfCallsign(string? callsign);
}

public sealed class EudOwnershipService(IDbContextFactory<TakDbContext> factory) : IEudOwnership
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private Dictionary<string, string> _byUid = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _byCallsign = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _loadedAt = DateTime.MinValue;

    public string? OwnerOfUid(string? uid)
    {
        if (string.IsNullOrEmpty(uid))
        {
            return null;
        }

        EnsureFresh();
        return _byUid.TryGetValue(uid, out var owner) ? owner : null;
    }

    public string? OwnerOfCallsign(string? callsign)
    {
        if (string.IsNullOrEmpty(callsign))
        {
            return null;
        }

        EnsureFresh();
        return _byCallsign.TryGetValue(callsign, out var owner) ? owner : null;
    }

    private void EnsureFresh()
    {
        if (DateTime.UtcNow - _loadedAt < Ttl)
        {
            return;
        }

        lock (_gate)
        {
            if (DateTime.UtcNow - _loadedAt < Ttl)
            {
                return;
            }

            try
            {
                using var db = factory.CreateDbContext();
                var rows = db.Euds.AsNoTracking()
                    .Where(e => e.Username != null && e.Username != "")
                    .Select(e => new { e.Uid, e.Callsign, e.Username })
                    .ToList();

                var byUid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var byCallsign = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in rows)
                {
                    byUid[r.Uid] = r.Username!;
                    if (!string.IsNullOrEmpty(r.Callsign))
                    {
                        byCallsign[r.Callsign] = r.Username!;
                    }
                }

                _byUid = byUid;
                _byCallsign = byCallsign;
            }
            catch (Exception)
            {
                // DB hiccup: keep serving the previous snapshot.
            }

            _loadedAt = DateTime.UtcNow;
        }
    }
}
