using FrostTak.Api.Events;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Options;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Video;
using FrostTak.Infrastructure.Identity;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// MediaMTX gateway hooks (see docker/mediamtx.yml). <c>authMethod: http</c>
/// calls <c>/auth</c> for every publish/read — FT-TAK accounts ARE the video
/// accounts, so there is no separate user list to keep in sync. The stream
/// lifecycle hooks (<c>runOnReady</c>/<c>runOnNotReady</c>) call <c>/notify</c>
/// so a live stream auto-appears as a <c>b-i-v</c> map feed pointing the web
/// player at the gateway's HLS output. Both routes are allowlisted in
/// <see cref="AuthMiddleware"/>: <c>/auth</c> validates the posted credentials
/// itself, <c>/notify</c> requires the shared <c>X-MediaMTX-Hook</c> secret.
/// </summary>
public static class MediaMtxEndpoints
{
    public static void MapMediaMtxEndpoints(this WebApplication app, FtTakOptions options)
    {
        var api = app.MapGroup("/api/mediamtx");
        var secret = Environment.GetEnvironmentVariable("MEDIAMTX_HOOK_SECRET");
        var repo = app.Services.GetRequiredService<JsonFileRepository<VideoStream>>();

        // Authorize a publish or read. MediaMTX treats 2xx as allow, anything
        // else as deny. Every action needs a valid, enabled FT-TAK account whose
        // password matches — the same credentials the operator logs in with.
        api.MapPost("/auth", async (MediaMtxAuthRequest body, IAdminStore<User> users, CancellationToken ct) =>
        {
            var user = (await users.ListAsync(ct)).FirstOrDefault(u =>
                string.Equals(u.Username, body.User, StringComparison.OrdinalIgnoreCase));
            var ok = user is { Enabled: true }
                     && !string.IsNullOrEmpty(user.PasswordHash)
                     && !string.IsNullOrEmpty(body.Password)
                     && PasswordHasher.Verify(body.Password!, user.PasswordHash!);
            return ok ? Results.Ok() : Results.Unauthorized();
        });

        // Stream lifecycle. runOnReady → register/refresh a feed whose web
        // player URL is the gateway's LL-HLS output; runOnNotReady → mark it
        // offline. Secret-guarded because it mutates the live map.
        api.MapPost("/notify", async (HttpContext ctx, ISystemClock clock,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, AuditLog audit, CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(secret) ||
                !string.Equals(ctx.Request.Headers["X-MediaMTX-Hook"], secret, StringComparison.Ordinal))
            {
                return Results.StatusCode(403);
            }

            var form = await ctx.Request.ReadFormAsync(ct);
            var path = form["path"].ToString().Trim('/');
            var action = form["action"].ToString();
            if (string.IsNullOrWhiteSpace(path))
            {
                return Results.BadRequest();
            }

            var host = string.IsNullOrWhiteSpace(options.BaseHostname) ? "localhost" : options.BaseHostname;
            var uid = "mtx-" + path.Replace('/', '-');

            if (string.Equals(action, "notReady", StringComparison.OrdinalIgnoreCase))
            {
                // The publisher dropped — leave the registration (an operator may
                // want the pin) but note it went dark in the audit trail.
                audit.Record("mediamtx", "video.offline", path, null, null, "mediamtx");
                return Results.Ok();
            }

            // ready: upsert the feed (Remove+Add — the repo has no Update) so the
            // web player points at the gateway's HLS and the pin refreshes.
            var existing = repo.List().FirstOrDefault(v => string.Equals(v.Uid, uid, StringComparison.OrdinalIgnoreCase));
            var v = new VideoStream
            {
                Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                Uid = uid,
                Alias = existing?.Alias is { Length: > 0 } a ? a : path,
                Protocol = "hls",
                Address = host,
                Port = 8888,                 // gateway LL-HLS (nginx fronts it)
                Path = $"{path}/index.m3u8",
                Active = true,
                Lat = existing?.Lat,         // keep any operator-set position
                Lon = existing?.Lon,
                CreatedAt = existing?.CreatedAt ?? clock.UtcNow,
            };
            if (existing is not null)
            {
                repo.Remove(x => string.Equals(x.Uid, uid, StringComparison.OrdinalIgnoreCase));
            }

            repo.Add(v);
            // Only draw a pin once it has a position; a placeless feed still
            // lists in the Video tool and is viewable.
            if (v.Active && v.Lat is not null && v.Lon is not null)
            {
                await VideoEndpoints.PublishFeedCotAsync(v, ingest, clock, ct);
            }

            audit.Record("mediamtx", "video.online", path, "published via gateway", null, "mediamtx");
            return Results.Ok();
        });
    }
}

/// <summary>MediaMTX <c>authMethod: http</c> request body (JSON).</summary>
public sealed record MediaMtxAuthRequest(
    string? User, string? Password, string? Ip, string? Action, string? Path, string? Protocol, string? Id, string? Query);
