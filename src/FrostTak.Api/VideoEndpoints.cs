using System.Text;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Options;
using FrostTak.Domain.Video;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// Video streams: admin registration (<c>/api/videos</c>) and the Marti video
/// connection manager (<c>/Marti/vcm</c>) that feeds ATAK's video list a
/// <c>&lt;videoConnections&gt;</c> document. Streams are stored in a JSON repo
/// (no migration). A MediaMTX service can host the actual RTSP/HLS; FT-TAK just
/// needs the connection metadata to point clients at it. Recordings are listed
/// from a recordings directory when present.
/// </summary>
public static class VideoEndpoints
{
    public static void MapVideoEndpoints(this WebApplication app, FtTakOptions options)
    {
        var api = app.MapGroup("/api");
        var repo = new JsonFileRepository<VideoStream>(Path.Combine(options.DataDir, "videos", "streams.json"));
        var recordingsDir = Path.Combine(options.DataDir, "videos", "recordings");

        api.MapGet("/videos", () => Results.Ok(repo.List().OrderBy(v => v.Alias).Select(ToDto)));

        api.MapPost("/videos", (VideoRequest req, ISystemClock clock) =>
        {
            if (string.IsNullOrWhiteSpace(req.Alias) || string.IsNullOrWhiteSpace(req.Address))
            {
                return Results.BadRequest(new { error = "alias and address are required" });
            }

            var stream = new VideoStream
            {
                Id = Guid.NewGuid().ToString("N"),
                Uid = string.IsNullOrWhiteSpace(req.Uid) ? Guid.NewGuid().ToString() : req.Uid!,
                Alias = req.Alias.Trim(),
                Protocol = string.IsNullOrWhiteSpace(req.Protocol) ? "rtsp" : req.Protocol!.Trim().ToLowerInvariant(),
                Address = req.Address.Trim(),
                Port = req.Port ?? 8554,
                Path = (req.Path ?? "").Trim().TrimStart('/'),
                RoverPort = req.RoverPort,
                RtspReliable = req.RtspReliable ?? false,
                NetworkTimeout = req.NetworkTimeout ?? 10000,
                BufferTime = req.BufferTime ?? -1,
                Active = true,
                CreatedAt = clock.UtcNow,
            };
            repo.Add(stream);
            return Results.Ok(ToDto(stream));
        });

        api.MapDelete("/videos/{id}", (string id) =>
            repo.Remove(v => v.Id == id) ? Results.Ok(new { deleted = id }) : Results.NotFound());

        // Saved recordings (MediaMTX writes segments here); listed for the web player.
        api.MapGet("/videos/recordings", () =>
        {
            if (!Directory.Exists(recordingsDir))
            {
                return Results.Ok(Array.Empty<object>());
            }

            var files = new DirectoryInfo(recordingsDir)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Where(f => f.Extension is ".mp4" or ".ts" or ".mkv")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => new
                {
                    name = f.Name,
                    path = System.IO.Path.GetRelativePath(recordingsDir, f.FullName),
                    sizeBytes = f.Length,
                    recordedAt = new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero),
                });
            return Results.Ok(files);
        });

        api.MapGet("/videos/recordings/{**path}", (string path) =>
        {
            var full = System.IO.Path.Combine(recordingsDir, path);
            var rooted = System.IO.Path.GetFullPath(full);
            // Anchor the prefix to a trailing separator so a sibling directory
            // like "recordings-x" can't satisfy the containment check.
            var baseDir = System.IO.Path.GetFullPath(recordingsDir)
                .TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
            if (!rooted.StartsWith(baseDir, StringComparison.Ordinal) || !File.Exists(rooted))
            {
                return Results.NotFound();
            }

            return Results.File(rooted, "video/mp4", enableRangeProcessing: true);
        });

        // ATAK video connection manager: the client GETs its feed list here.
        app.MapMethods("/Marti/vcm", ["GET", "POST"], () =>
        {
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><videoConnections>");
            foreach (var v in repo.List().Where(v => v.Active))
            {
                sb.Append("<feed>")
                  .Append($"<uid>{X(v.Uid)}</uid>")
                  .Append($"<active>{(v.Active ? "true" : "false")}</active>")
                  .Append($"<alias>{X(v.Alias)}</alias>")
                  .Append($"<address>{X(v.Address)}</address>")
                  .Append($"<path>/{X(v.Path)}</path>")
                  .Append($"<protocol>{X(v.Protocol)}</protocol>")
                  .Append($"<port>{v.Port}</port>")
                  .Append($"<roverPort>{v.RoverPort?.ToString() ?? "-1"}</roverPort>")
                  .Append($"<rtspReliable>{(v.RtspReliable ? "1" : "0")}</rtspReliable>")
                  .Append("<ignoreEmbeddedKLV>false</ignoreEmbeddedKLV>")
                  .Append("<preferredMacAddress/>")
                  .Append("<source/>")
                  .Append($"<networkTimeout>{v.NetworkTimeout}</networkTimeout>")
                  .Append($"<bufferTime>{v.BufferTime}</bufferTime>")
                  .Append("</feed>");
            }

            sb.Append("</videoConnections>");
            return Results.Content(sb.ToString(), "application/xml");
        });
    }

    private static object ToDto(VideoStream v) => new
    {
        id = v.Id,
        uid = v.Uid,
        alias = v.Alias,
        protocol = v.Protocol,
        address = v.Address,
        port = v.Port,
        path = v.Path,
        roverPort = v.RoverPort,
        rtspReliable = v.RtspReliable,
        active = v.Active,
        url = v.Url,
        createdAt = v.CreatedAt,
    };

    private static string X(string value) => System.Security.SecurityElement.Escape(value) ?? value;
}

internal sealed record VideoRequest(
    string? Alias, string? Uid, string? Protocol, string? Address, int? Port, string? Path,
    int? RoverPort, bool? RtspReliable, int? NetworkTimeout, int? BufferTime);
