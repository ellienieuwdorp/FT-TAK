using FrostTak.Api.Events;
using FrostTak.Api.Security;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Admin control of the tile-access token (Map Studio → Tile security). When set,
/// the otherwise-public Map Studio tile + descriptor routes require it as
/// <c>?key=…</c> (or a logged-in web session); when empty, those routes are open.
/// The token is minted here and embedded in the ATAK import link so a device that
/// scanned the QR streams fine and nobody else can.
/// </summary>
public static class TileSecurityEndpoints
{
    public static void MapTileSecurityEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/mapstudio/tiletoken");

        api.MapGet("", (HttpContext ctx, TileTokenService tokens) =>
            !IsAdmin(ctx) ? Forbidden() : Results.Ok(new { token = tokens.Current, enabled = tokens.Enabled }));

        api.MapPost("/regenerate", async (HttpContext ctx, TileTokenService tokens, AuditLog audit, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var token = await tokens.RegenerateAsync(ct);
            audit.Record(Actor(ctx), "mapstudio.tiletoken.set", "tile access token", "regenerated — tiles now locked to the token");
            return Results.Ok(new { token, enabled = true });
        });

        api.MapDelete("", async (HttpContext ctx, TileTokenService tokens, AuditLog audit, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            await tokens.ClearAsync(ct);
            audit.Record(Actor(ctx), "mapstudio.tiletoken.clear", "tile access token", "cleared — tiles open again");
            return Results.Ok(new { token = "", enabled = false });
        });
    }

    private static bool IsAdmin(HttpContext ctx) =>
        ctx.Items["AuthToken"] is AuthToken { Role: "administrator" };

    private static string Actor(HttpContext ctx) => ctx.Items["username"] as string ?? "system";

    private static IResult Forbidden() =>
        Results.Json(new { error = "administrator required" }, statusCode: 403);
}
