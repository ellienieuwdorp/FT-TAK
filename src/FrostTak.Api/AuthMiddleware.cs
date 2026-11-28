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
    ];

    // Interactive API documentation (Swagger UI + the OpenAPI document).
    private static readonly string[] PublicPrefixes =
    [
        "/api/docs",
        "/api/openapi",
        // Basemap tile proxy: MapLibre fetches tiles as plain <img> requests
        // that carry no bearer token, so the map would go black behind a 401.
        // Tiles are non-sensitive raster imagery.
        "/api/tiles/",
    ];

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

    // ATAK's app-management sync fetches product.infz / APKs with its client
    // certificate, not a web bearer token — those sub-paths are public while the
    // management surface (/api/packages exact, /upload, /manage/…) stays gated.
    private static bool IsDeviceFacingPackagePath(string path) =>
        path.StartsWith("/api/packages/", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith("/api/packages/upload", StringComparison.OrdinalIgnoreCase)
        && !path.StartsWith("/api/packages/manage", StringComparison.OrdinalIgnoreCase);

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
            if (!path.StartsWith("/api/", StringComparison.Ordinal)
                || PublicPaths.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase))
                || PublicPrefixes.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                || IsDeviceFacingPackagePath(path))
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
                    // Make the caller available to endpoints that audit who acted.
                    ctx.Items["AuthToken"] = found;
                    ctx.Items["username"] = found.Username;
                    await next();
                    return;
                }
            }

            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { error = "authentication required" });
        });
    }
}
