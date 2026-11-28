using FrostTak.Api.Transports;
using FrostTak.Application.Admin;
using FrostTak.Domain.Pki;

namespace FrostTak.Api.Security;

/// <summary>
/// The set of revoked certificate serials, cached in memory so the mTLS
/// handshake callback can reject a revoked client without a DB round-trip on
/// every connection. Refreshed from the <c>issued_certificates</c> table at
/// startup and whenever a certificate is revoked or un-revoked.
/// </summary>
public interface ICertificateRevocationService
{
    bool IsRevoked(string? serial);

    Task RefreshAsync(CancellationToken ct = default);
}

public sealed class CertificateRevocationService(IAdminStore<IssuedCertificate> certs) : ICertificateRevocationService
{
    private volatile HashSet<string> _revoked = new();

    public bool IsRevoked(string? serial)
    {
        var norm = ConnectionRegistry.Normalize(serial);
        return norm is not null && _revoked.Contains(norm);
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var all = await certs.ListAsync(ct);
        _revoked = all
            .Where(c => c.Revoked)
            .Select(c => ConnectionRegistry.Normalize(c.SerialNumber))
            .Where(s => s is not null)
            .Select(s => s!)
            .ToHashSet();
    }
}
