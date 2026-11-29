namespace FrostTak.Application.Ports;

/// <summary>
/// Persists the EUD↔user↔certificate bindings observed on live streaming
/// connections: a <c>&lt;auth&gt;</c> frame pairs a verified username with the
/// device uid it carries, and an mTLS connection pairs its client-cert
/// serial/CN with the uid of the presence reports it sends (CN == username by
/// the enrollment invariant). Implementations upsert the EUD owner column and
/// the issued-certificate EudUid/Username columns.
/// </summary>
public interface IEudBindingRecorder
{
    /// <summary>Bind a device uid to the account that authenticated it.</summary>
    Task RecordUserEudAsync(string username, string eudUid, CancellationToken ct, string? remoteIp = null);

    /// <summary>
    /// Bind a device uid to the client certificate it presented (matched by
    /// normalized serial); <paramref name="commonName"/> doubles as the owner
    /// username when known. A serial with no ledger row self-registers using
    /// the presented cert's validity window (certs issued before the ledger
    /// tracked serials would otherwise never bind).
    /// </summary>
    Task RecordCertEudAsync(
        string certSerial, string? commonName, string eudUid, CancellationToken ct,
        DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null, string? remoteIp = null);

    /// <summary>
    /// The device uid last bound to a client certificate (matched by normalized
    /// serial), or null if that cert has no uid binding yet. Lets an mTLS
    /// connection identify its device from the enrollment cert at connect —
    /// before (or without) any self-SA — so per-device channel routing applies
    /// even to a receive-only client that never beacons its position.
    /// </summary>
    Task<string?> UidForCertSerialAsync(string certSerial, CancellationToken ct);
}
