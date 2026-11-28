using System.Text.Json;
using System.Text.Json.Nodes;
using FrostTak.Application.Options;

namespace FrostTak.Api;

/// <summary>
/// Server settings editable from the web console. Changes mutate the live
/// <see cref="FtTakOptions"/> singleton (so they take effect immediately) and
/// are persisted to <c>{DataDir}/settings.json</c> under the <c>FtTak</c>
/// section, which the config layering re-applies on the next boot.
/// </summary>
public static class SettingsEndpoints
{
    public static void MapSettingsEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/settings", (
            FtTakOptions options, HostedServices.RetentionService retention,
            Security.PublicServerCertificate publicCert) => Results.Ok(new
        {
            baseHostname = options.BaseHostname,
            certValidityDays = options.CertValidityDays,
            // Enrollment (:8446) HTTPS cert: 'letsencrypt' (a custom PEM, e.g.
            // Let's Encrypt — phones trust the TLS during enrollment with no
            // truststore) or 'selfsigned' (the FT-TAK CA cert). Active = what
            // Kestrel actually loaded at startup; changes need a restart.
            enrollmentCertType = string.IsNullOrWhiteSpace(options.PublicCert.CertPemFile) ? "selfsigned" : "letsencrypt",
            enrollmentCertFile = options.PublicCert.CertPemFile,
            enrollmentKeyFile = options.PublicCert.KeyPemFile,
            enrollmentCertActive = publicCert.Certificate is not null,
            enrollmentCertSubject = publicCert.Certificate?.Subject,
            enrollmentCertExpires = publicCert.Certificate?.NotAfter,
            retentionEnabled = options.Retention.Enabled,
            retentionCotMaxAgeDays = options.Retention.CotMaxAgeDays,
            retentionKeepLatestPerUid = options.Retention.KeepLatestPerUid,
            retentionMaxPointsPerUid = options.Retention.MaxPointsPerUid,
            retentionSweepMinutes = options.Retention.SweepMinutes,
            retentionLastSweepAt = retention.LastSweepAt,
            retentionLastSweepDeleted = retention.LastSweepDeleted,
            // read-only context so the UI can show the effective connection params
            tlsPort = options.Tls.Port,
            tcpPort = options.Tcp.Port,
            enrollPort = options.Enrollment.EnrollPort,
            secureApiPort = options.Enrollment.SecureApiPort,
            httpPort = options.HttpPort,
        }));

        api.MapPut("/settings", (UpdateSettingsRequest req, FtTakOptions options) =>
        {
            if (req.BaseHostname is not null)
            {
                options.BaseHostname = NormalizeHost(req.BaseHostname);
                Persist(options, "BaseHostname", options.BaseHostname);
            }

            if (req.CertValidityDays is { } days)
            {
                options.CertValidityDays = Math.Clamp(days, 1, 7300);
                Persist(options, "CertValidityDays", options.CertValidityDays);
            }

            // Enrollment HTTPS certificate type. 'selfsigned' clears the PEM
            // paths (Kestrel falls back to the FT-TAK CA cert on :8446);
            // 'letsencrypt' points at a cert+key PEM pair. Applies on restart.
            if (req.EnrollmentCertType is not null)
            {
                if (string.Equals(req.EnrollmentCertType, "selfsigned", StringComparison.OrdinalIgnoreCase))
                {
                    options.PublicCert.CertPemFile = "";
                    options.PublicCert.KeyPemFile = "";
                }
                else
                {
                    options.PublicCert.CertPemFile = req.EnrollmentCertFile?.Trim() ?? options.PublicCert.CertPemFile;
                    options.PublicCert.KeyPemFile = req.EnrollmentKeyFile?.Trim() ?? options.PublicCert.KeyPemFile;
                }

                Persist(options, "PublicCert", JsonSerializer.SerializeToNode(options.PublicCert));
            }

            var retentionTouched = false;
            if (req.RetentionEnabled is { } enabled)
            {
                options.Retention.Enabled = enabled;
                retentionTouched = true;
            }

            if (req.RetentionCotMaxAgeDays is { } maxAge)
            {
                options.Retention.CotMaxAgeDays = Math.Clamp(maxAge, 1, 3650);
                retentionTouched = true;
            }

            if (req.RetentionKeepLatestPerUid is { } keepLatest)
            {
                options.Retention.KeepLatestPerUid = keepLatest;
                retentionTouched = true;
            }

            if (req.RetentionSweepMinutes is { } sweep)
            {
                options.Retention.SweepMinutes = Math.Clamp(sweep, 5, 24 * 60);
                retentionTouched = true;
            }

            if (req.RetentionMaxPointsPerUid is { } maxPts)
            {
                options.Retention.MaxPointsPerUid = Math.Clamp(maxPts, 0, 100000);
                retentionTouched = true;
            }

            if (retentionTouched)
            {
                Persist(options, "Retention", JsonSerializer.SerializeToNode(options.Retention));
            }

            return Results.Ok(new { baseHostname = options.BaseHostname, certValidityDays = options.CertValidityDays });
        });

        // Immediate retention sweep ("clean up now"); returns rows deleted.
        api.MapPost("/settings/retention/sweep", async (
            HostedServices.RetentionService retention, CancellationToken ct) =>
            Results.Ok(new { deleted = await retention.SweepNowAsync(ct) }));
    }

    /// <summary>Strip any scheme/port/path a user might paste, leaving the bare host.</summary>
    private static string NormalizeHost(string raw)
    {
        var value = raw.Trim();
        if (value.Length == 0)
        {
            return "";
        }

        var schemeIdx = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            value = value[(schemeIdx + 3)..];
        }

        value = value.Split('/')[0];        // drop any path
        // drop a trailing :port but keep IPv6 literals ([::1]) intact
        if (!value.StartsWith('[') && value.Contains(':'))
        {
            value = value.Split(':')[0];
        }

        return value.Trim();
    }

    private static void Persist(FtTakOptions options, string key, JsonNode? value)
    {
        try
        {
            var path = Path.Combine(options.DataDir, "settings.json");
            JsonObject root;
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing)
            {
                root = existing;
            }
            else
            {
                root = new JsonObject();
            }

            if (root[FtTakOptions.SectionName] is not JsonObject section)
            {
                section = new JsonObject();
                root[FtTakOptions.SectionName] = section;
            }

            section[key] = value;
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception)
        {
            // Persistence is best-effort; the in-memory change already took effect.
        }
    }
}

internal sealed record UpdateSettingsRequest(
    string? BaseHostname, int? CertValidityDays,
    bool? RetentionEnabled, int? RetentionCotMaxAgeDays,
    bool? RetentionKeepLatestPerUid, int? RetentionSweepMinutes, int? RetentionMaxPointsPerUid,
    string? EnrollmentCertType, string? EnrollmentCertFile, string? EnrollmentKeyFile);
