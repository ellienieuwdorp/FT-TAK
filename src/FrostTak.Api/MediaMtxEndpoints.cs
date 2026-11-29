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

        static bool IsAdmin(HttpContext ctx) =>
            ctx.Items["AuthToken"] is AuthToken { Role: "administrator" };

        // nginx auth_request target for /hls/ playback: reached only when the
        // bearer resolved (the auth middleware 401s anonymous callers), so a
        // bare 200 means "this FT-TAK session may watch". Any signed-in user.
        api.MapGet("/validate", () => Results.Ok());

        // Per-feed recording — authed operators can record a single stream from
        // the Video tool or the wall (independent of the admin "record all").
        api.MapGet("/recording", async (HttpContext ctx, MediaMtxClient client, CancellationToken ct) =>
        {
            if (ctx.Items["username"] is not string)
            {
                return Results.StatusCode(401);
            }

            var (all, paths) = await client.RecordingStateAsync(ct);
            return Results.Ok(new { all, paths });
        });

        api.MapPut("/record/{path}", async (string path, HttpContext ctx, MediaMtxRecordRequest body,
            MediaMtxClient client, AuditLog audit, CancellationToken ct) =>
        {
            if (ctx.Items["username"] is not string user)
            {
                return Results.StatusCode(401);
            }

            var ok = await client.SetPathRecordAsync(path, body.On, ct);
            audit.Record(user, "video.record", path, body.On ? "started" : "stopped", Security.ClientIp.From(ctx), "web");
            return ok ? Results.Ok(new { path, recording = body.On }) : Results.StatusCode(502);
        });

        // Live streams on the gateway (admin MediaMTX Manager).
        api.MapGet("/paths", async (HttpContext ctx, MediaMtxClient client, CancellationToken ct) =>
            IsAdmin(ctx) ? Results.Ok(await client.PathsAsync(ct)) : Results.StatusCode(403));

        // Manager settings: enable sync, auto-publish new feeds to a channel.
        api.MapGet("/settings", (HttpContext ctx, FtTakOptions opts) =>
            IsAdmin(ctx) ? Results.Ok(MediaMtxSettings.Read(opts)) : Results.StatusCode(403));

        api.MapPut("/settings", async (HttpContext ctx, MediaMtxSettings body, FtTakOptions opts,
            MediaMtxClient client, AuditLog audit, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            body.Write(opts);
            // Recording is a gateway config toggle — push it live via the control API.
            var recordApplied = await client.SetRecordAsync(body.Record, ct);
            audit.Record(ctx.Items["username"] as string ?? "admin", "mediamtx.settings", "mediamtx",
                $"enabled={body.Enabled} autoPublish={body.AutoPublish} channel={body.Channel ?? "-"} record={body.Record}",
                Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { settings = body, recordApplied });
        });

        // Authorize a publish or read. MediaMTX treats 2xx as allow, anything
        // else as deny. Every action needs a valid, enabled FT-TAK account whose
        // password matches — the same credentials the operator logs in with.
        // On a successful PUBLISH we also register the feed here (the minimal
        // MediaMTX image has no curl, so the runOnReady webhook can't call
        // /notify — doing it in the auth hook is curl-free and reliable).
        api.MapPost("/auth", async (MediaMtxAuthRequest body, IAdminStore<User> users, ISystemClock clock,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, AuditLog audit, CancellationToken ct) =>
        {
            var user = (await users.ListAsync(ct)).FirstOrDefault(u =>
                string.Equals(u.Username, body.User, StringComparison.OrdinalIgnoreCase));
            var ok = user is { Enabled: true }
                     && !string.IsNullOrEmpty(user.PasswordHash)
                     && !string.IsNullOrEmpty(body.Password)
                     && PasswordHasher.Verify(body.Password!, user.PasswordHash!);
            if (!ok)
            {
                return Results.Unauthorized();
            }

            if (string.Equals(body.Action, "publish", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(body.Path))
            {
                await RegisterFeedAsync(repo, ingest, clock, audit, options, body.Path!, user!.Username, ct);
            }

            return Results.Ok();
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

            if (string.Equals(action, "notReady", StringComparison.OrdinalIgnoreCase))
            {
                audit.Record("mediamtx", "video.offline", path, null, null, "mediamtx");
                return Results.Ok();
            }

            await RegisterFeedAsync(repo, ingest, clock, audit, options, path, "mediamtx", ct);
            return Results.Ok();
        });
    }

    /// <summary>
    /// Upsert the feed for a live gateway path — web URL = the gateway's LL-HLS
    /// output — and refresh its map pin. Idempotent (Remove+Add by uid; the repo
    /// has no Update), so it is safe to call on every publish-auth.
    /// </summary>
    private static async Task RegisterFeedAsync(
        JsonFileRepository<VideoStream> repo, ICommandHandler<IngestCotCommand, IngestResult> ingest,
        ISystemClock clock, AuditLog audit, FtTakOptions options, string rawPath, string actor, CancellationToken ct)
    {
        var path = rawPath.Trim('/');
        if (path.Length == 0)
        {
            return;
        }

        var host = string.IsNullOrWhiteSpace(options.BaseHostname) ? "localhost" : options.BaseHostname;
        var uid = "mtx-" + path.Replace('/', '-');
        var existing = repo.List().FirstOrDefault(v => string.Equals(v.Uid, uid, StringComparison.OrdinalIgnoreCase));
        // Already registered and unchanged — don't re-emit on every auth call.
        if (existing is { Active: true } && string.Equals(existing.Address, host, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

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
        if (v.Lat is not null && v.Lon is not null)
        {
            await VideoEndpoints.PublishFeedCotAsync(v, ingest, clock, ct);
        }

        audit.Record(actor, "video.online", path, "published via gateway", null, "mediamtx");
    }
}

/// <summary>MediaMTX <c>authMethod: http</c> request body (JSON).</summary>
/// <summary>Per-feed record toggle body.</summary>
public sealed record MediaMtxRecordRequest(bool On);

public sealed record MediaMtxAuthRequest(
    string? User, string? Password, string? Ip, string? Action, string? Path, string? Protocol, string? Id, string? Query);
