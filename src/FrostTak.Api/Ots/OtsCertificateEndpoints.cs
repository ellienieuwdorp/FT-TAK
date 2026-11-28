using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Pki;
using FrostTak.Infrastructure.Persistence;
using FrostTak.Infrastructure.Pki;

namespace FrostTak.Api.Ots;

/// <summary>
/// OTS certificate surface (GET/POST /api/certificate). Both routes are
/// @auth_required() with NO role check in OTS: any authenticated user lists
/// every certificate row and may issue a certificate for any existing
/// username. Rows map from <see cref="IssuedCertificate"/>; the data-package
/// keys stay null because FT-TAK issues certificates without building the OTS
/// ATAK config zips (the enrollment-package route covers that flow).
/// </summary>
public static class OtsCertificateEndpoints
{
    public static void MapOtsCertificateEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/certificate", async (
            HttpContext ctx, IAdminStore<IssuedCertificate> certs, IDbContextFactory<TakDbContext> factory,
            FtTakOptions options, CancellationToken ct) =>
        {
            if (OtsAuth.Token(ctx) is null)
            {
                return OtsJson.Unauthenticated();
            }

            // The callsign key/filter resolve through the bound EUD (OTS
            // stores a callsign column copied from the EUD at enrollment; the
            // live join is FT-TAK's equivalent).
            await using var db = await factory.CreateDbContextAsync(ct);
            var callsignByUid = await db.Euds.AsNoTracking()
                .ToDictionaryAsync(e => e.Uid, e => e.Callsign, ct);

            IEnumerable<(IssuedCertificate Cert, string? Callsign)> rows = (await certs.ListAsync(ct))
                .Select(c => (c, c.EudUid is not null && callsignByUid.TryGetValue(c.EudUid, out var cs) ? cs : null));

            var callsign = ctx.Request.Query["callsign"].ToString();
            if (callsign.Length != 0)
            {
                var cleaned = Bleach(callsign);
                rows = rows.Where(r => r.Callsign == cleaned);
            }

            var username = ctx.Request.Query["username"].ToString();
            if (username.Length != 0)
            {
                var cleaned = Bleach(username);
                rows = rows.Where(r => r.Cert.Username == cleaned);
            }

            // OTS stores the hostname of the request that CREATED each row and
            // the issuing route's streaming/Marti port; FT-TAK derives both at
            // read time (configured public hostname, else the request host).
            var serverAddress = !string.IsNullOrWhiteSpace(options.BaseHostname)
                ? options.BaseHostname
                : ctx.Request.Host.Host;
            var pkiDir = Path.GetFullPath(Path.Combine(options.DataDir, "pki"));

            // sort_by/sort_direction are SILENTLY ignored: OTS paginates this
            // route without a model, so the sort block (and its 400) never
            // runs; ordering stays insertion order.
            return OtsJson.Paginate(ctx, rows
                .Select(r => CertificateToJson(r.Cert, r.Callsign, serverAddress, options.Tls.Port, pkiDir))
                .ToList());
        });

        api.MapPost("/certificate", async (
            HttpContext ctx, IAdminStore<User> users, IAdminStore<IssuedCertificate> certs,
            DevCertificateAuthority ca, FtTakOptions options, ISystemClock clock, CancellationToken ct) =>
        {
            if (OtsAuth.Token(ctx) is null)
            {
                return OtsJson.Unauthenticated();
            }

            var (body, bodyError) = await ReadJsonObjectAsync(ctx, ct);
            if (bodyError is not null)
            {
                return bodyError;
            }

            // OTS's message really does say "callsign" for the missing
            // username key — reproduced verbatim. A present non-string value
            // is bleach.clean(non-str) → TypeError → werkzeug 500 HTML.
            if (!body.TryGetProperty("username", out var usernameEl))
            {
                return OtsJson.SuccessError(400, "Please specify a callsign");
            }

            if (usernameEl.ValueKind != JsonValueKind.String)
            {
                return ServerErrorHtml();
            }

            var username = Bleach(usernameEl.GetString()!);
            if ((await users.ListAsync(ct)).All(u => u.Username != username))
            {
                return OtsJson.SuccessError(400, $"Invalid username: {username}");
            }

            // The OTS flow shells out to openssl, builds two ATAK config data
            // packages and inserts two certificate rows; FT-TAK's equivalent
            // issues one client certificate (CN = username, the enrollment
            // invariant) and records one bound registry row. The body "uid" is
            // read by OTS only as DataPackage.creator_uid — with no package
            // built there is nothing to attach it to, and OTS itself never
            // sets Certificate.eud_uid on this route.
            try
            {
                var issued = ca.IssueClientCertificate(username, options.CertValidityDays);
                await certs.AddAsync(new IssuedCertificate
                {
                    Id = issued.SerialNumber,
                    CommonName = issued.CommonName,
                    SerialNumber = issued.SerialNumber,
                    IssuedAt = clock.UtcNow,
                    NotAfter = issued.NotAfter,
                    Username = username,
                }, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // OTS serializes any issuance failure as str(e) at 500.
                return OtsJson.SuccessError(500, ex.Message);
            }

            return OtsJson.SuccessTrue();
        });
    }

    /// <summary>
    /// Certificate.to_json(): exactly 9 keys (no id/common_name/username/
    /// cert_password/csr/data_package_id), alphabetical like the contract's
    /// literal rows. The filenames point into FT-TAK's PKI store — the
    /// truststore is materialized on demand, client PFXs live under
    /// pki/clients/&lt;serial&gt;.pfx.
    /// </summary>
    private static Dictionary<string, object?> CertificateToJson(
        IssuedCertificate c, string? callsign, string serverAddress, int serverPort, string pkiDir) => new()
    {
        ["callsign"] = callsign,
        ["data_package_filename"] = null,
        ["data_package_hash"] = null,
        ["eud_uid"] = c.EudUid,
        ["expiration_date"] = OtsJson.Iso8601Z(c.NotAfter),
        ["server_address"] = serverAddress,
        ["server_port"] = serverPort,
        ["truststore_filename"] = Path.Combine(pkiDir, "truststore-root.p12"),
        ["user_cert_filename"] = Path.Combine(pkiDir, "clients", $"{c.SerialNumber}.pfx"),
    };

    /// <summary>bleach.clean()'s observable escaping.</summary>
    private static string Bleach(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>
    /// Flask request.json parity: non-JSON Content-Type is werkzeug's 415
    /// HTML, malformed JSON its 400 HTML, and valid JSON that is not an object
    /// dies in the handler (AttributeError) as a plain 500 HTML.
    /// </summary>
    private static async Task<(JsonElement Body, IResult? Error)> ReadJsonObjectAsync(HttpContext ctx, CancellationToken ct)
    {
        if (!ctx.Request.HasJsonContentType())
        {
            return (default, WerkzeugHtml(415, "Unsupported Media Type",
                "Did not attempt to load JSON data because the request Content-Type was not 'application/json'."));
        }

        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? (doc.RootElement.Clone(), null)
                : (default, ServerErrorHtml());
        }
        catch (JsonException)
        {
            return (default, WerkzeugHtml(400, "Bad Request",
                "The browser (or proxy) sent a request that this server could not understand."));
        }
    }

    private static IResult ServerErrorHtml() =>
        WerkzeugHtml(500, "Internal Server Error",
            "The server encountered an internal error and was unable to complete your request. "
            + "Either the server is overloaded or there is an error in the application.");

    private static IResult WerkzeugHtml(int status, string title, string message) =>
        Results.Content(
            $"<!doctype html>\n<html lang=en>\n<title>{status} {title}</title>\n<h1>{title}</h1>\n<p>{message}</p>\n",
            "text/html; charset=utf-8",
            statusCode: status);
}
