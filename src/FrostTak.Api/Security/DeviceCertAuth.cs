namespace FrostTak.Api.Security;

/// <summary>
/// Shared check for routes that optionally gate on the caller's existing
/// per-device mTLS client certificate instead of a bearer token or a new
/// secret — reuses the same identity the secure Marti API (:8443) already
/// trusts: a certificate issued by the FT-TAK CA (validated at the TLS
/// handshake) that hasn't been revoked.
/// </summary>
public static class DeviceCertAuth
{
    public static bool Ok(HttpContext ctx, ICertificateRevocationService revocation) =>
        ctx.Connection.ClientCertificate is { } cert && !revocation.IsRevoked(cert.SerialNumber);
}
