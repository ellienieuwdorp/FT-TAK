using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Opaque bearer-token auth gate for the HTTP API. Everything under <c>/api/</c>
/// requires a valid, unexpired token except the public allowlist (health,
/// login, truststore, and the first-run setup endpoints). OTS-compat paths are
/// never short-circuited here: the resolved token is stashed in
/// <c>HttpContext.Items["OtsAuthToken"]</c> and each OTS route enforces its own
/// gate, so role-gated routes can answer anonymous callers with 403 instead of
/// 401 (matching Flask-Security). The TCP/TLS CoT listeners and the SignalR
/// hub are outside this gate.
/// </summary>
public static class AuthMiddleware
{
    private static readonly string[] PublicPaths =
    [
        "/api/health",
        "/api/auth/login",
        "/api/login",
        "/api/truststore",
        "/api/setup/status",
        "/api/setup/ca",
        "/api/setup/admin",
        "/api/setup/publiccert",
        // Device-facing connection-profile alias (mirrors the anonymous
        // /Marti/api/device/profile/connection); ATAK calls it with a client
        // cert or clientUid, never a web bearer, so it must bypass the gate.
        "/api/connection",
        // MediaMTX gateway hooks only — they self-authenticate (/auth validates
        // the posted stream credentials, /notify checks the shared secret). The
        // manager routes (/paths, /settings) are NOT here — they take the normal
        // admin bearer gate, so they must keep their AuthToken stash.
        "/api/mediamtx/auth",
        "/api/mediamtx/notify",
    ];

    // Interactive API documentation (Swagger UI + the OpenAPI document).
    private static readonly string[] PublicPrefixes =
    [
        "/api/docs",
        "/api/openapi",
        // Basemap tile proxy: MapLibre fetches tiles as plain <img> requests
        // that carry no bearer token, so the map would go black behind a 401.
        // Tiles are non-sensitive upstream raster imagery (OSM/Esri).
        "/api/tiles/",
        // NOTE: the Map Studio vector tiles (/api/mapstudio/tiles/) and the ATAK
        // descriptor (/api/mapstudio/atak/) are NOT here — they go through the
        // conditional tile-token gate (IsSecuredTileRoute) so an admin can lock
        // them to our devices. Open when no token is configured.
        //
        // Screenshots embedded in the shipped docs: the admin Docs reader loads
        // them as plain <img> requests with no bearer token. The handler only
        // ever returns an image file resolving within the docs root (the doc
        // list + content themselves stay behind the admin bearer gate).
        "/api/manual/asset",
    ];

    // The otherwise-public Map Studio routes that the tile-access token guards.
    private static bool IsSecuredTileRoute(string path) =>
        path.StartsWith("/api/mapstudio/tiles/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/api/mapstudio/atak/", StringComparison.OrdinalIgnoreCase);

    // OTS-compat surface: auth is resolved but never enforced here.
    private static readonly string[] OtsExactPaths =
    [
        "/api/me",
        "/api/status",
        "/api/users",
        "/api/eud",
        "/api/certificate",
        "/api/atak_qr_string",
        "/api/itak_qr_string",
    ];

    private static readonly string[] OtsPrefixPaths =
    [
        "/api/user/",
        "/api/groups",
        "/api/meshtastic/",
    ];

    // Native management surfaces that mutate admin-controlled state. Unsafe
    // methods (POST/PUT/DELETE/PATCH) on these require the administrator role;
    // GET stays available to any authenticated caller (the map and console read
    // these). Operator surfaces — markers, missions, casevac, geofences, cot,
    // chat — are deliberately NOT here: authenticated is the right bar there.
    // Two admin-writes guard themselves in-handler instead, because they can't
    // be matched here: /api/setup/ca is a public first-run path, and the OTS
    // pass-through POST /api/users short-circuits before this gate runs.
    private static readonly string[] AdminWritePrefixes =
    [
        "/api/users",
        "/api/certs",
        "/api/settings",
        "/api/mapsources",
        "/api/jobs",
        "/api/roles",
        "/api/network",
        "/api/offlinemaps",
        "/api/datapackages",
        "/api/profiles",
        // Channel/team mutations define who sees which feeds — admin-only,
        // or any operator could grant themselves (or destroy) channels.
        "/api/channels",
        "/api/teams",
        // Gateway CRUD is admin-only. The gateway-facing telemetry subpaths
        // (register/heartbeat/config) authenticate with the gateway's own
        // operator-role API key and are exempted below.
        "/api/gateways",
    ];

    private static readonly string[] UnsafeMethods = ["POST", "PUT", "DELETE", "PATCH"];

    /// <summary>True when the caller stashed in ctx.Items holds the administrator role.</summary>
    public static bool IsAdmin(HttpContext ctx) =>
        ctx.Items["AuthToken"] is AuthToken t
        && string.Equals(t.Role, "administrator", StringComparison.OrdinalIgnoreCase);

    private static bool IsAdminWritePath(HttpContext ctx)
    {
        if (!UnsafeMethods.Contains(ctx.Request.Method, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var path = ctx.Request.Path.Value ?? "";

        // Self-service channel tuning (/api/channels/mine…) mutates only the
        // CALLER's own per-user mute flags — authenticated is the right bar
        // there, not administrator, so it is exempt from the /api/channels
        // admin-write prefix. The handler resolves the user from the token;
        // it can never touch anyone else's grants.
        if (path.Equals("/api/channels/mine", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/channels/mine/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Gateway-facing telemetry (register/heartbeat/config/logs) is authenticated
        // by the gateway's own operator-role API key — authenticated is the bar,
        // not administrator, so these are exempt from the /api/gateways admin
        // write prefix. The handler resolves WHICH gateway from the key; a key
        // can only ever touch its own gateway row.
        if (path.Equals("/api/gateways/register", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/gateways/heartbeat", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/gateways/config", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/gateways/logs", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/gateways/inbound", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/gateways/chat/ack", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/gateways/chat/delivery", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return AdminWritePrefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    // Returns true if the request may proceed; writes 403 and returns false when
    // a non-admin principal attempts an admin-only write.
    private static async Task<bool> EnforceAdminWriteAsync(HttpContext ctx, AuthToken principal)
    {
        if (!IsAdminWritePath(ctx)
            || string.Equals(principal.Role, "administrator", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        ctx.Response.StatusCode = 403;
        await ctx.Response.WriteAsJsonAsync(new { error = "administrator role required" });
        return false;
    }

    // ATAK's app-management sync fetches product.infz / APKs with its client
    // certificate, not a web bearer token — those sub-paths are public while the
    // management surface (/api/packages exact, /upload, /manage/…) stays gated.
    private static bool IsDeviceFacingPackagePath(string path) =>
        path.StartsWith("/api/packages/", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith("/api/packages/upload", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith("/api/packages/manage", StringComparison.OrdinalIgnoreCase);

    // The gateway installer (GET /api/gateways/{id}/install.sh) runs on a bare
    // Pi with no session — it is public and self-gates on the per-gateway
    // install token. ONLY this exact leaf is public; the admin /api/gateways
    // CRUD and the telemetry subpaths keep their auth.
    private static bool IsGatewayInstallPath(string path) =>
        path.StartsWith("/api/gateways/", StringComparison.OrdinalIgnoreCase)
        && path.EndsWith("/install.sh", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Device-facing, session-less <c>/api</c> endpoints that ATAK/iTAK, MapLibre
    /// or a field gateway fetch WITHOUT a web login. The web-console IP firewall
    /// exempts these (like it exempts <c>/Marti</c> enrollment) so restricting the
    /// admin console by IP never breaks device onboarding, basemaps, ATAK vector
    /// descriptors/tiles, data-package pulls, or the gateway one-shot installer.
    /// Deliberately excludes login/setup/health so a non-allowed IP still cannot
    /// reach or use the console itself.
    /// </summary>
    public static bool IsDeviceFacingPublic(string path) =>
        path.Equals("/api/truststore", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/connection", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/api/tiles/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/api/mapstudio/tiles/", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("/api/mapstudio/atak/", StringComparison.OrdinalIgnoreCase)
        // MediaMTX's container-to-container hooks (sidecar → api, and nginx's HLS
        // auth_request → api): no nginx client hop / no XFF, so their source is the
        // docker-bridge IP — never an allowlisted client. They self-auth (stream
        // creds / hook secret / the viewer's forwarded bearer), so the web firewall
        // must not gate them or video publish + HLS playback break. The manager
        // routes (/paths, /settings, …) come from the browser WITH an XFF and stay
        // IP-gated like the rest of the console.
        || path.Equals("/api/mediamtx/auth", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/mediamtx/notify", StringComparison.OrdinalIgnoreCase)
        || path.Equals("/api/mediamtx/validate", StringComparison.OrdinalIgnoreCase)
        || IsDeviceFacingPackagePath(path)
        || IsGatewayInstallPath(path);

    private static bool IsOtsPath(string path) =>
        OtsExactPaths.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase))
        || OtsPrefixPaths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    public static string? ExtractBearer(HttpContext ctx)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? header["Bearer ".Length..].Trim()
            : null;
    }

    /// <summary>
    /// OTS token placement, in precedence order: <c>auth_token</c> query param,
    /// <c>Authentication-Token</c> header, then the FT-TAK bearer header.
    /// </summary>
    public static string? ExtractOtsToken(HttpContext ctx)
    {
        var query = ctx.Request.Query["auth_token"].ToString();
        if (query.Length != 0)
        {
            return query;
        }

        var header = ctx.Request.Headers["Authentication-Token"].ToString();
        return header.Length != 0 ? header : ExtractBearer(ctx);
    }

    public static void UseFtTakAuth(this WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";

            // Tile-token gate: the Map Studio tile + descriptor routes are public
            // unless an admin set a tile-access token, in which case a device must
            // present it as ?key=… (embedded in the ATAK import link). A request
            // with the right key — or none required — passes straight through;
            // otherwise we fall through to the normal bearer check so a logged-in
            // web session still renders the operator map.
            if (IsSecuredTileRoute(path))
            {
                var tileToken = ctx.RequestServices.GetRequiredService<Security.TileTokenService>().Current;
                if (tileToken.Length == 0
                    || string.Equals(ctx.Request.Query["key"].ToString(), tileToken, StringComparison.Ordinal))
                {
                    await next();
                    return;
                }
            }

            // Case-INSENSITIVE: ASP.NET endpoint routing matches /api/… regardless
            // of case, so an Ordinal (case-sensitive) check here let "/API/…" skip
            // the gate entirely and still hit the endpoint — an auth bypass. Match
            // routing's casing so every /api route is gated the same way.
            if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
                || PublicPaths.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase))
                || PublicPrefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                || IsDeviceFacingPackagePath(path)
                || IsGatewayInstallPath(path))
            {
                await next();
                return;
            }

            // An API key (X-API-Key or an ftk_-prefixed bearer/Authentication-Token)
            // is an alternative credential on every gated surface, native and OTS
            // alike. The synthetic token carries the user's CURRENT role.
            var apiKeyValue = ApiKeyAuth.Extract(ctx);
            var apiKeyPrincipal = apiKeyValue is null
                ? null
                : await ApiKeyAuth.ResolveAsync(ctx.RequestServices, apiKeyValue, CancellationToken.None);

            if (IsOtsPath(path))
            {
                if (apiKeyPrincipal is not null)
                {
                    ctx.Items["OtsAuthToken"] = apiKeyPrincipal;
                    ctx.Items["AuthToken"] = apiKeyPrincipal;
                    ctx.Items["username"] = apiKeyPrincipal.Username;
                    await next();
                    return;
                }

                var otsToken = ExtractOtsToken(ctx);
                if (otsToken is not null)
                {
                    var tokens = ctx.RequestServices.GetRequiredService<IAdminStore<AuthToken>>();
                    var clock = ctx.RequestServices.GetRequiredService<ISystemClock>();
                    var found = await tokens.GetAsync(otsToken, CancellationToken.None);
                    if (found is not null && found.ExpiresAt > clock.UtcNow)
                    {
                        // Flask-Security re-checks user.active and the CURRENT
                        // role on every request — a deactivated user's token is
                        // dead immediately, and role edits apply to live tokens.
                        var users = ctx.RequestServices.GetRequiredService<IAdminStore<User>>();
                        var user = await users.GetAsync(found.UserId, CancellationToken.None);
                        if (user is { Enabled: true })
                        {
                            found.Role = user.Role;
                            ctx.Items["OtsAuthToken"] = found;
                            ctx.Items["AuthToken"] = found;
                            ctx.Items["username"] = found.Username;
                        }
                    }
                }

                await next();
                return;
            }

            if (apiKeyPrincipal is not null)
            {
                ctx.Items["AuthToken"] = apiKeyPrincipal;
                ctx.Items["username"] = apiKeyPrincipal.Username;
                if (!await EnforceAdminWriteAsync(ctx, apiKeyPrincipal)) return;
                await next();
                return;
            }

            var token = ExtractBearer(ctx);
            if (token is not null)
            {
                var tokens = ctx.RequestServices.GetRequiredService<IAdminStore<AuthToken>>();
                var clock = ctx.RequestServices.GetRequiredService<ISystemClock>();
                var found = await tokens.GetAsync(token, CancellationToken.None);
                if (found is not null && found.ExpiresAt > clock.UtcNow)
                {
                    // Re-check the account on every request, exactly as the OTS
                    // branch does: a disabled user's live token is dead
                    // immediately (not only when it expires), and a role change
                    // applies to tokens already issued. Make the caller
                    // available to endpoints that audit who acted.
                    var users = ctx.RequestServices.GetRequiredService<IAdminStore<User>>();
                    var user = await users.GetAsync(found.UserId, CancellationToken.None);
                    if (user is { Enabled: true })
                    {
                        found.Role = user.Role;
                        ctx.Items["AuthToken"] = found;
                        ctx.Items["username"] = found.Username;
                        if (!await EnforceAdminWriteAsync(ctx, found)) return;
                        await next();
                        return;
                    }
                }
            }

            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { error = "authentication required" });
        });
    }
}
