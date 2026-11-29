using System.Text.Json;
using FrostTak.Api.Events;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Options;
using FrostTak.Domain.Video;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// MediaMTX Manager settings (<c>{DataDir}/mediamtx-settings.json</c>):
/// <c>Enabled</c> gates the whole gateway sync; <c>AutoPublish</c> broadcasts a
/// newly-live stream's feed to <c>Channel</c> so every client gets it.
/// </summary>
public sealed record MediaMtxSettings(bool Enabled = true, bool AutoPublish = false, string? Channel = null, bool Record = false)
{
    private static string PathOf(FtTakOptions o) => Path.Combine(o.DataDir, "mediamtx-settings.json");

    public static MediaMtxSettings Read(FtTakOptions options)
    {
        try
        {
            var p = PathOf(options);
            return File.Exists(p) ? JsonSerializer.Deserialize<MediaMtxSettings>(File.ReadAllText(p)) ?? new() : new();
        }
        catch
        {
            return new();
        }
    }

    public void Write(FtTakOptions options)
    {
        Directory.CreateDirectory(options.DataDir);
        File.WriteAllText(PathOf(options), JsonSerializer.Serialize(this));
    }
}

/// <summary>A live path on the gateway (projection of the control API's v3/paths/list).</summary>
public sealed record MediaMtxPath(string Name, bool Ready, int Readers, long BytesReceived, string? SourceType);

/// <summary>Thin client for the MediaMTX control API (internal mediamtx:9997).</summary>
public sealed class MediaMtxClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly string _base = Environment.GetEnvironmentVariable("MEDIAMTX_API") ?? "http://mediamtx:9997";

    /// <summary>Toggle recording for all paths (control API patch of pathDefaults.record).
    /// Segments land in the recordings dir the Recordings tab already lists.</summary>
    public async Task<bool> SetRecordAsync(bool on, CancellationToken ct)
    {
        try
        {
            using var body = new StringContent($"{{\"record\": {(on ? "true" : "false")}}}",
                System.Text.Encoding.UTF8, "application/json");
            // Patch the catch-all PATH (all_others), not pathDefaults — an
            // explicitly-defined path shadows pathDefaults for the record flag.
            var resp = await _http.PatchAsync($"{_base}/v3/config/paths/patch/all_others", body, ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Record a single path on/off (add-or-patch its config; record
    /// options inherit pathDefaults). Independent of the global record toggle.</summary>
    public async Task<bool> SetPathRecordAsync(string path, bool on, CancellationToken ct)
    {
        var json = $"{{\"record\": {(on ? "true" : "false")}}}";
        var url = $"{_base}/v3/config/paths";
        var enc = Uri.EscapeDataString(path);
        try
        {
            using var patch = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            var resp = await _http.PatchAsync($"{url}/patch/{enc}", patch, ct);
            if (resp.IsSuccessStatusCode)
            {
                return true;
            }

            // Path has no explicit config yet (it matches all_others) — add one.
            using var add = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            var resp2 = await _http.PostAsync($"{url}/add/{enc}", add, ct);
            return resp2.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>(allRecording, explicitly-recording path names) from the gateway config.</summary>
    public async Task<(bool All, HashSet<string> Paths)> RecordingStateAsync(CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = false;
        try
        {
            using var doc = JsonDocument.Parse(await _http.GetStringAsync($"{_base}/v3/config/paths/list", ct));
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in items.EnumerateArray())
                {
                    if (!it.TryGetProperty("record", out var r) || r.ValueKind != JsonValueKind.True)
                    {
                        continue;
                    }

                    var name = it.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    if (name is "all" or "all_others")
                    {
                        all = true;
                    }
                    else if (name.Length > 0)
                    {
                        set.Add(name);
                    }
                }
            }
        }
        catch
        {
            // gateway unreachable — report nothing recording
        }

        return (all, set);
    }

    public async Task<IReadOnlyList<MediaMtxPath>> PathsAsync(CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await _http.GetStringAsync($"{_base}/v3/paths/list", ct));
            if (!doc.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<MediaMtxPath>();
            foreach (var it in items.EnumerateArray())
            {
                var name = it.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                if (name.Length == 0)
                {
                    continue;
                }

                var ready = it.TryGetProperty("ready", out var r) && r.ValueKind == JsonValueKind.True;
                var readers = it.TryGetProperty("readers", out var rd) && rd.ValueKind == JsonValueKind.Array ? rd.GetArrayLength() : 0;
                var bytes = it.TryGetProperty("bytesReceived", out var b) && b.TryGetInt64(out var bl) ? bl : 0;
                string? src = it.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.Object
                    && s.TryGetProperty("type", out var st) ? st.GetString() : null;
                list.Add(new MediaMtxPath(name, ready, readers, bytes, src));
            }

            return list;
        }
        catch
        {
            return [];
        }
    }
}

/// <summary>
/// Polls the gateway control API and keeps the video-feed list in sync with
/// what is actually streaming: a newly-live path becomes an <c>hls</c> feed
/// (web player → the gateway's LL-HLS) and, when <c>AutoPublish</c> is on and
/// the feed carries a position, its <c>b-i-v</c> CoT is broadcast to the
/// configured channel. A path that goes dark is marked inactive and its pin
/// removed. Control-API sync is more reliable than the publish webhook (the
/// minimal MediaMTX image has no curl) and also powers the admin manager.
/// </summary>
public sealed class MediaMtxSyncService(
    MediaMtxClient client,
    JsonFileRepository<VideoStream> repo,
    ICommandHandler<IngestCotCommand, IngestResult> ingest,
    ISystemClock clock,
    FtTakOptions options,
    AuditLog audit,
    ILogger<MediaMtxSyncService> logger) : BackgroundService
{
    private const string Prefix = "mtx-";
    private const string HlsSuffix = "/index.m3u8";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SyncAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogDebug(ex, "MediaMTX sync tick failed");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(8), ct); } catch { break; }
        }
    }

    private async Task SyncAsync(CancellationToken ct)
    {
        var settings = MediaMtxSettings.Read(options);
        if (!settings.Enabled)
        {
            return;
        }

        var paths = await client.PathsAsync(ct);
        var live = paths.Where(p => p.Ready).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var host = string.IsNullOrWhiteSpace(options.BaseHostname) ? "localhost" : options.BaseHostname;

        foreach (var name in live)
        {
            var uid = Prefix + name.Replace('/', '-');
            var existing = repo.List().FirstOrDefault(v => string.Equals(v.Uid, uid, StringComparison.OrdinalIgnoreCase));
            if (existing is { Active: true })
            {
                continue; // already registered and live
            }

            var v = new VideoStream
            {
                Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                Uid = uid,
                Alias = existing?.Alias is { Length: > 0 } a ? a : name,
                Protocol = "hls",
                Address = host,
                Port = 8888,
                Path = name + HlsSuffix,
                Active = true,
                Lat = existing?.Lat,
                Lon = existing?.Lon,
                CreatedAt = existing?.CreatedAt ?? clock.UtcNow,
            };
            if (existing is not null)
            {
                repo.Remove(x => string.Equals(x.Uid, uid, StringComparison.OrdinalIgnoreCase));
            }

            repo.Add(v);

            // A pin needs a position; auto-publish tags it to the channel so the
            // whole team gets the feed, otherwise it broadcasts on the default lane.
            if (v.Lat is not null && v.Lon is not null)
            {
                var channels = settings.AutoPublish && !string.IsNullOrWhiteSpace(settings.Channel)
                    ? new List<string> { settings.Channel! }
                    : null;
                await ingest.HandleAsync(new IngestCotCommand(
                    VideoEndpoints.BuildFeedCot(v, clock.UtcNow), "mediamtx:sync", channels), ct);
            }

            audit.Record("mediamtx", "video.online", name,
                settings.AutoPublish ? $"auto-published to {settings.Channel ?? "all"}" : "registered", null, "mediamtx");
        }

        // Paths that went dark: DELETE the auto-registered feed (self-cleaning
        // list — it re-registers the moment it is live again) and drop its pin.
        // Only mtx- feeds are managed here; operator-created feeds are untouched.
        foreach (var v in repo.List().Where(v => v.Uid.StartsWith(Prefix, StringComparison.Ordinal)).ToList())
        {
            var pathName = v.Path.EndsWith(HlsSuffix, StringComparison.Ordinal)
                ? v.Path[..^HlsSuffix.Length]
                : v.Path;
            if (live.Contains(pathName))
            {
                continue;
            }

            // An operator who placed this camera on the map wants it to stay —
            // keep positioned feeds (last-known location; re-links when live
            // again). Only the unpositioned auto-feeds self-clean.
            if (v.Lat is not null && v.Lon is not null)
            {
                continue;
            }

            repo.Remove(x => string.Equals(x.Uid, v.Uid, StringComparison.OrdinalIgnoreCase));
            audit.Record("mediamtx", "video.offline", pathName, "removed (stream ended)", null, "mediamtx");
        }
    }
}
