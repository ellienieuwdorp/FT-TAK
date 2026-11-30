using Microsoft.EntityFrameworkCore;
using FrostTak.Api.Events;
using FrostTak.Api.Security;
using FrostTak.Api.Transports;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Ports;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Pki;
using FrostTak.Infrastructure.Persistence;
using FrostTak.Infrastructure.Pki;

namespace FrostTak.Api.Ots;

/// <summary>
/// OTS EUD surface (GET /api/eud) plus the native DELETE /api/eud (moved here
/// from SecurityEndpoints because the path is on the auth middleware's OTS
/// pass-through list and must carry its own gate). GET is @auth_required()
/// with NO role check and NO per-user filter in OTS: every authenticated user
/// sees every EUD on the server.
/// </summary>
public static class OtsEudEndpoints
{
    // paginate(query, EUD): sort_by must be an EUD model attribute — including
    // the meshtastic columns and int id FT-TAK does not store (they sort as
    // all-null). "username" is a User attribute, so it is the 400 path.
    private static readonly Dictionary<string, Func<EudRow, object?>> SortColumns = new(StringComparer.Ordinal)
    {
        ["id"] = r => null,
        ["uid"] = r => r.Eud.Uid,
        ["callsign"] = r => r.Eud.Callsign,
        ["device"] = r => r.Eud.Device,
        ["os"] = r => r.Eud.Os,
        ["platform"] = r => r.Eud.Platform,
        ["version"] = r => r.Eud.TakVersion,
        ["phone_number"] = r => r.Eud.PhoneNumber is not null && long.TryParse(r.Eud.PhoneNumber, out var n) ? n : null,
        ["last_event_time"] = r => r.Eud.LastSeen,
        ["last_status"] = r => r.LastStatus,
        ["user_id"] = r => r.Owner is null ? null : (object)r.Owner.IntId,
        ["team_id"] = r => null,
        ["team_role"] = r => r.Eud.TeamRole,
        ["meshtastic_id"] = r => null,
        ["meshtastic_macaddr"] = r => null,
        ["last_meshtastic_publish"] = r => null,
    };

    public static void MapOtsEudEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/eud", async (
            HttpContext ctx, IDbContextFactory<TakDbContext> factory, IAdminStore<User> users,
            ISystemClock clock, CancellationToken ct) =>
        {
            // @auth_required() — any active token; admins and non-admins get
            // the identical, unfiltered result set.
            if (OtsAuth.Token(ctx) is null)
            {
                return OtsJson.Unauthenticated();
            }

            await using var db = await factory.CreateDbContextAsync(ct);
            var euds = await db.Euds.AsNoTracking().ToListAsync(ct);

            // ?all= with ANY non-empty value (even "0") short-circuits before
            // filters and pagination: a bare array of {callsign, uid}, rows
            // with a falsy callsign silently dropped. Flask's request.args.get
            // reads the FIRST value of a repeated param.
            var allVals = ctx.Request.Query["all"];
            if (allVals.Count > 0 && !string.IsNullOrEmpty(allVals[0]))
            {
                return Results.Json(euds
                    .Where(e => e.Uid.Length != 0 && !string.IsNullOrEmpty(e.Callsign))
                    .Select(e => (object?)new Dictionary<string, object?>
                    {
                        ["callsign"] = e.Callsign,
                        ["uid"] = e.Uid,
                    })
                    .ToList());
            }

            // paginate() parses page/per_page before validating sort_by, so a
            // bad page wins over a bad sort column; OtsJson.Paginate re-parses
            // the same first-value semantics at the end.
            var pageVals = ctx.Request.Query["page"];
            var perPageVals = ctx.Request.Query["per_page"];
            var page = 1;
            var perPage = 10;
            if ((pageVals.Count > 0 && !int.TryParse(pageVals[0], out page))
                || (perPageVals.Count > 0 && !int.TryParse(perPageVals[0], out perPage)))
            {
                return OtsJson.SuccessError(400, "Invalid page or per_page number");
            }

            var allUsers = await users.ListAsync(ct);

            // Lazily backfill OTS integer ids for owners created natively, so
            // sort_by=user_id has stable values.
            var owned = euds.Where(e => e.Username is not null).Select(e => e.Username!)
                .ToHashSet(StringComparer.Ordinal);
            var nextId = OtsAuth.NextIntId(allUsers.Select(u => u.IntId));
            foreach (var user in allUsers.Where(u => u.IntId == 0 && owned.Contains(u.Username)))
            {
                user.IntId = nextId++;
                await users.UpdateAsync(user, ct);
            }

            var onlineSince = clock.UtcNow.AddMinutes(-5);
            IEnumerable<EudRow> rows = euds.Select(e => new EudRow(
                e,
                e.Username is null ? null : allUsers.FirstOrDefault(u => u.Username == e.Username),
                e.LastSeen >= onlineSince ? "Connected" : "Disconnected"));

            // search(): the filter VALUE is HTML-escaped, then exact equality.
            var callsign = ctx.Request.Query["callsign"].ToString();
            if (callsign.Length != 0)
            {
                var cleaned = Bleach(callsign);
                rows = rows.Where(r => r.Eud.Callsign == cleaned);
            }

            var uid = ctx.Request.Query["uid"].ToString();
            if (uid.Length != 0)
            {
                var cleaned = Bleach(uid);
                rows = rows.Where(r => r.Eud.Uid == cleaned);
            }

            // username KEY present at all → inner join User: unowned EUDs drop
            // out even when the value is empty (OTS's search() skips the WHERE
            // for falsy values but the join stays).
            if (ctx.Request.Query.ContainsKey("username"))
            {
                rows = rows.Where(r => r.Eud.Username is not null);
                var username = ctx.Request.Query["username"].ToString();
                if (username.Length != 0)
                {
                    var cleaned = Bleach(username);
                    rows = rows.Where(r => r.Eud.Username == cleaned);
                }
            }

            var sortBy = ctx.Request.Query["sort_by"].ToString();
            if (sortBy.Length != 0)
            {
                if (!SortColumns.TryGetValue(sortBy, out var sortKey))
                {
                    return OtsJson.SuccessError(400, $"Invalid sort column: {sortBy}");
                }

                rows = ctx.Request.Query["sort_direction"].ToString() == "desc"
                    ? rows.OrderByDescending(sortKey, SortValueComparer.Instance)
                    : rows.OrderBy(sortKey, SortValueComparer.Instance);
            }

            var list = rows.ToList();

            // KeyError parity: OTS serializes only the SERVED page, so a team
            // name outside Team.colors 500s exactly when its row is on this
            // page (rows beyond the slice never reach to_json). Checked after
            // page parsing (its 400) and before Paginate's past-end 404 — the
            // 404 aborts before serialization in OTS, so an out-of-range page
            // never 500s (the slice is empty here in that case).
            if (page >= 1 && perPage >= 1
                && list.Skip((page - 1) * perPage).Take(perPage)
                    .Any(r => r.Eud.TeamName is not null && !OtsShapes.TeamColors.ContainsKey(r.Eud.TeamName)))
            {
                return ServerErrorHtml();
            }

            return OtsJson.Paginate(ctx, list
                .Select(r => OtsShapes.EudJson(r.Eud, r.Eud.Username, onlineSince))
                .ToList());
        });

        // Native EUD delete (moved from SecurityEndpoints — this path is on
        // the middleware's OTS pass-through set, so the Bearer gate no longer
        // covers it). Native callers keep working: a valid token presented as
        // Authorization: Bearer passes with any role; OTS-style transports
        // (auth_token / Authentication-Token) require the administrator role.
        api.MapDelete("/eud", async (HttpContext ctx, IPresenceStore presence,
            IDbContextFactory<TakDbContext> factory, IAdminStore<IssuedCertificate> certs,
            ICertificateRevocationService revocation, IConnectionRegistry registry,
            DevCertificateAuthority ca, ISystemClock clock, AuditLog audit, CancellationToken ct) =>
        {
            var token = OtsAuth.Token(ctx);
            var uid = ctx.Request.Query["uid"].ToString();
            if (string.IsNullOrWhiteSpace(uid))
            {
                return Results.BadRequest(new { error = "uid is required" });
            }

            // Resolve the device's owner so an operator can delete THEIR OWN
            // device, not just admins (native-bearer = the device deleting itself).
            await using var db = await factory.CreateDbContextAsync(ct);
            var owner = await db.Euds.AsNoTracking()
                .Where(e => e.Uid == uid).Select(e => e.Username).FirstOrDefaultAsync(ct);

            var nativeBearer = token is not null && AuthMiddleware.ExtractBearer(ctx) == token.Id;
            var isOwner = token?.Username is { Length: > 0 } me && string.Equals(me, owner, StringComparison.OrdinalIgnoreCase);
            if (!nativeBearer && !OtsAuth.IsAdmin(token) && !isOwner)
            {
                return Results.Json(new { error = "authentication required" }, statusCode: 401);
            }

            // Auto-revoke every cert issued for this device so a removed device
            // can't reconnect: mark revoked, refresh the in-memory revoked set +
            // CRL, and drop any live mTLS session presenting the cert.
            var all = (await certs.ListAsync(ct)).ToList();
            var deviceCerts = all
                .Where(c => string.Equals(c.EudUid, uid, StringComparison.OrdinalIgnoreCase) && !c.Revoked)
                .ToList();
            var dropped = 0;
            foreach (var cert in deviceCerts)
            {
                cert.Revoked = true;
                cert.RevokedAt = clock.UtcNow;
                await certs.UpdateAsync(cert, ct);
                dropped += registry.DisconnectBySerial(cert.SerialNumber);
            }
            if (deviceCerts.Count > 0)
            {
                await revocation.RefreshAsync(ct);
                ca.BuildCrl(all.Where(c => c.Revoked).Select(c => (c.SerialNumber, clock.UtcNow)), clock.UtcNow);
            }

            var deleted = await presence.DeleteAsync(uid, ct);
            audit.Record(token?.Username ?? "system", "EUD_DELETE", uid,
                $"device removed; revoked {deviceCerts.Count} cert(s), dropped {dropped} session(s)",
                ClientIp.From(ctx), "web");
            return Results.Ok(new { deleted, revoked = deviceCerts.Count, connectionsDropped = dropped });
        });
    }

    /// <summary>
    /// EUD.serialize() rows for one user's bound devices (StoredEud.Username
    /// == username) — the list User.serialize() nests under "euds".
    /// </summary>
    internal static List<Dictionary<string, object?>> SerializeBoundEuds(
        IEnumerable<StoredEud> euds, string username, int? userId, DateTimeOffset onlineSince) =>
        euds.Where(e => e.Username == username)
            .Select(e => OtsShapes.EudSerialize(e, userId, onlineSince))
            .ToList();

    /// <summary>One-user convenience over <see cref="SerializeBoundEuds"/> (used by /api/me).</summary>
    internal static async Task<List<Dictionary<string, object?>>> BoundEudRowsAsync(
        IDbContextFactory<TakDbContext> factory, ISystemClock clock, string username, int? userId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return SerializeBoundEuds(
            await db.Euds.AsNoTracking().Where(e => e.Username == username).ToListAsync(ct),
            username, userId, clock.UtcNow.AddMinutes(-5));
    }

    private sealed record EudRow(StoredEud Eud, User? Owner, string LastStatus);

    /// <summary>bleach.clean()'s observable escaping of the filter value.</summary>
    private static string Bleach(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    private static IResult ServerErrorHtml() =>
        Results.Content(
            "<!doctype html>\n<html lang=en>\n<title>500 Internal Server Error</title>\n<h1>Internal Server Error</h1>\n"
            + "<p>The server encountered an internal error and was unable to complete your request. "
            + "Either the server is overloaded or there is an error in the application.</p>\n",
            "text/html; charset=utf-8",
            statusCode: 500);

    /// <summary>Boxed-value comparer for sort_by: strings per lower(), nulls first, the rest natively.</summary>
    private sealed class SortValueComparer : IComparer<object?>
    {
        public static readonly SortValueComparer Instance = new();

        public int Compare(object? x, object? y)
        {
            if (x is null || y is null)
            {
                return x is null ? (y is null ? 0 : -1) : 1;
            }

            if (x is string a && y is string b)
            {
                return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            }

            return Comparer<object>.Default.Compare(x, y);
        }
    }
}
