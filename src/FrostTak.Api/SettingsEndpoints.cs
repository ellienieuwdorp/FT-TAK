using System.Text.Json;
using System.Text.Json.Nodes;
using FrostTak.Application.Options;
using FrostTak.Domain.Identity;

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
            enrollmentDeployMapSources = options.Enrollment.DeployMapSources,
            enrollmentDeployNewMapSourcesByDefault = options.Enrollment.DeployNewMapSourcesByDefault,
            // Experimental: gate the update server + Map Studio tiles on the
            // caller's existing device certificate instead of being public.
            requireDeviceCert = options.RequireDeviceCert,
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

            var enrollmentTouched = false;
            if (req.EnrollmentDeployMapSources is { } deployMaps)
            {
                options.Enrollment.DeployMapSources = deployMaps;
                enrollmentTouched = true;
            }

            if (req.EnrollmentDeployNewMapSourcesByDefault is { } deployNewByDefault)
            {
                options.Enrollment.DeployNewMapSourcesByDefault = deployNewByDefault;
                enrollmentTouched = true;
            }

            if (enrollmentTouched)
            {
                Persist(options, "Enrollment", JsonSerializer.SerializeToNode(options.Enrollment));
            }

            if (req.RequireDeviceCert is { } requireDeviceCert)
            {
                options.RequireDeviceCert = requireDeviceCert;
                Persist(options, "RequireDeviceCert", options.RequireDeviceCert);
            }

            return Results.Ok(new { baseHostname = options.BaseHostname, certValidityDays = options.CertValidityDays });
        });

        // Immediate retention sweep ("clean up now"); returns rows deleted.
        api.MapPost("/settings/retention/sweep", async (
            HostedServices.RetentionService retention, CancellationToken ct) =>
            Results.Ok(new { deleted = await retention.SweepNowAsync(ct) }));

        // ---- operator map defaults ------------------------------------------
        // Server-wide defaults for the operator map settings (basemap, fill
        // opacity, labels, …). A flat key→value JSON object stored as its own
        // {DataDir}/map-defaults.json — arbitrary typed values don't survive
        // the IConfiguration layering the FtTak settings.json section uses,
        // and a request-time read means changes apply with no restart.
        // Browsers apply these for every setting the user hasn't overridden
        // locally; keys are opaque to the server (the frontend owns the set).

        // Any authenticated user (the auth middleware already 401s anonymous
        // /api callers). {} when no defaults have been saved yet.
        api.MapGet("/map-defaults", (FtTakOptions options) =>
            Results.Text(ReadMapDefaults(options).ToJsonString(), "application/json"));

        api.MapPut("/map-defaults", (JsonNode? body, HttpContext ctx,
            FtTakOptions options, Events.AuditLog audit) =>
        {
            if (ctx.Items["AuthToken"] is not AuthToken token || token.Role != "administrator")
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            if (body is not JsonObject obj)
            {
                return Results.BadRequest(new { error = "body must be a JSON object of setting key → value" });
            }

            if (obj.Count > 100)
            {
                return Results.BadRequest(new { error = "too many keys (max 100)" });
            }

            foreach (var (key, value) in obj)
            {
                if (string.IsNullOrWhiteSpace(key) || key.Length > 100)
                {
                    return Results.BadRequest(new { error = "setting keys must be non-empty strings (max 100 chars)" });
                }

                if (value is JsonObject or JsonArray)
                {
                    return Results.BadRequest(new { error = $"'{key}': values must be flat (string, number, boolean or null)" });
                }
            }

            try
            {
                Directory.CreateDirectory(options.DataDir);
                File.WriteAllText(MapDefaultsPath(options),
                    obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = $"could not persist map defaults: {ex.Message}" }, statusCode: 500);
            }

            audit.Record(ctx.Items["username"] as string ?? "system",
                "settings.mapdefaults", "map-defaults", obj.ToJsonString());
            return Results.Text(obj.ToJsonString(), "application/json");
        });
    }

    private static string MapDefaultsPath(FtTakOptions options) =>
        Path.Combine(options.DataDir, "map-defaults.json");

    private static JsonObject ReadMapDefaults(FtTakOptions options)
    {
        try
        {
            var path = MapDefaultsPath(options);
            if (File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject stored)
            {
                return stored;
            }
        }
        catch (Exception)
        {
            // Unreadable/corrupt file — behave as "no defaults set".
        }

        return new JsonObject();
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
    string? EnrollmentCertType, string? EnrollmentCertFile, string? EnrollmentKeyFile,
    bool? EnrollmentDeployMapSources, bool? EnrollmentDeployNewMapSourcesByDefault, bool? RequireDeviceCert);
