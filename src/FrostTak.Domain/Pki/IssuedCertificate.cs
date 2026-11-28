namespace FrostTak.Domain.Pki;

/// <summary>
/// Metadata for a client certificate issued by the FT-TAK CA (for TAK client
/// enrollment / mTLS identity). The key material lives in the PKI store on disk;
/// this record is what the admin console lists and the dashboard counts.
/// </summary>
public sealed class IssuedCertificate
{
    public string Id { get; set; } = "";
    public string CommonName { get; set; } = "";
    public string SerialNumber { get; set; } = "";
    public DateTimeOffset IssuedAt { get; set; }
    public DateTimeOffset NotAfter { get; set; }
    public bool Revoked { get; set; }

    /// <summary>
    /// The account this certificate belongs to. Set at issuance when the
    /// issuer knows the user (Marti CSR enrollment enforces CN == username;
    /// package/portal issuance resolves the signed-in user) and backfilled
    /// from the TLS client-cert CN the first time the device connects.
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// The EUD that presented this certificate — recorded when a TLS
    /// connection with this serial sends its first presence report.
    /// </summary>
    public string? EudUid { get; set; }

    /// <summary>When the certificate was revoked; null while valid or after unrevoke.</summary>
    public DateTimeOffset? RevokedAt { get; set; }
}
