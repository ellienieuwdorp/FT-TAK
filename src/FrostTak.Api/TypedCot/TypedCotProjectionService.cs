using System.Xml.Linq;
using FrostTak.Application.Messaging;
using FrostTak.Application.Options;
using FrostTak.Domain.Cot;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api.TypedCot;

/// <summary>
/// Subscribes to the CoT fan-out bus and projects the typed events the operator
/// console surfaces separately — CasEvac/MEDEVAC (<c>b-r-f-h-c</c>) and emergency
/// beacons (<c>b-a-*</c>) — into their own stores. Runs off the broker (not the
/// ingest handler) so the write path stays transport-agnostic and the Application
/// layer stays pure. Records are JSON-file backed (no migration), keyed by uid.
/// </summary>
public sealed class TypedCotProjectionService(
    ICotBroker broker,
    FtTakOptions options,
    FrostTak.Application.Abstractions.ISystemClock clock,
    JsonFileRepository<Domain.Video.VideoStream> videos,
    ILogger<TypedCotProjectionService> logger) : BackgroundService
{
    private readonly JsonFileRepository<CasEvacReport> _casevac =
        new(Path.Combine(options.DataDir, "typedcot", "casevac.json"));

    private readonly JsonFileRepository<AlertRecord> _alerts =
        new(Path.Combine(options.DataDir, "typedcot", "alerts.json"));

    // The same instance VideoEndpoints uses — one write lock over streams.json.
    private readonly JsonFileRepository<Domain.Video.VideoStream> _videos = videos;

    public JsonFileRepository<CasEvacReport> CasEvac => _casevac;

    public JsonFileRepository<AlertRecord> Alerts => _alerts;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var sub = broker.Subscribe();
        try
        {
            await foreach (var env in sub.ReadAllAsync(stoppingToken))
            {
                try
                {
                    Project(env.Event, env.SourceId);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "typed-CoT projection skipped {Uid}", env.Event.Uid);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    private void Project(CotEvent evt, string sourceId)
    {
        // Match OTS: a CasEvac is ANY event carrying a <_medevac_> detail, not
        // just the b-r-f-h-c type — ATAK's exact type varies by version, but the
        // 9-line detail element is the reliable marker.
        var hasMedevac = evt.DetailXml?.Contains("_medevac_", StringComparison.OrdinalIgnoreCase) ?? false;
        if (CotType.IsCasEvac(evt.Type) || hasMedevac)
        {
            ProjectCasEvac(evt);
        }
        else if (CotType.IsAlert(evt.Type))
        {
            ProjectAlert(evt);
        }
        else if (!sourceId.StartsWith("web:", StringComparison.Ordinal)
                 && (evt.DetailXml?.Contains("__video", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            // web:* video CoT is the server's own BuildVideoFeed output — the
            // endpoints already wrote the registry, and looping it back here
            // would force-reactivate idled feeds and revert concurrent edits.
            ProjectVideoFeed(evt);
        }
    }

    /// <summary>
    /// A CoT carrying a <c>__video/ConnectionEntry</c> detail is a shared video
    /// feed (ATAK's video-share, UAS tools, or our own <c>web:video</c> emits).
    /// Project it into the stream registry so device-shared feeds appear in
    /// /api/videos and /Marti/vcm, and carry the event point as the position.
    /// </summary>
    private void ProjectVideoFeed(CotEvent evt)
    {
        var detail = ParseDetail(evt);
        var video = detail?.Element("__video");
        if (video is null)
        {
            return;
        }

        // ATAK emits both shapes: attributes on a ConnectionEntry child, or
        // (legacy) just uid/url attributes directly on __video.
        var entry = video.Element("ConnectionEntry");
        string? A(string name) => entry?.Attribute(name)?.Value ?? video.Attribute(name)?.Value;

        var uid = A("uid") ?? evt.Uid;
        var alias = A("alias") ?? evt.Callsign ?? "Shared feed";
        var address = A("address");
        string? urlProtocol = null, urlPath = null;
        int? urlPort = null;
        if (string.IsNullOrWhiteSpace(address))
        {
            // Legacy url= form: split the URL into the fields we store.
            var url = video.Attribute("url")?.Value;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var parsed))
            {
                return;
            }

            address = parsed.Host;
            urlProtocol = parsed.Scheme;
            urlPort = parsed.IsDefaultPort ? null : parsed.Port;
            urlPath = parsed.AbsolutePath.TrimStart('/');
        }

        // A 0/0 point means "no position" (feed shared without a map placement).
        var positioned = Math.Abs(evt.Point.Lat) > 0.000001 || Math.Abs(evt.Point.Lon) > 0.000001;
        // A ConnectionEntry address= can itself be a URL (not a bare host) when a
        // peer shares a scheme-polluted feed; normalize so the registry stays clean.
        var (normAddress, normProtocol, normPort, normPath) = Domain.Video.VideoStream.NormalizeAddress(
            address!,
            (A("protocol") ?? urlProtocol ?? "rtsp").ToLowerInvariant(),
            int.TryParse(A("port"), out var port) ? port : urlPort ?? 8554,
            (A("path") ?? urlPath ?? "").TrimStart('/'));

        var incoming = new Domain.Video.VideoStream
        {
            Uid = uid,
            Alias = alias,
            Address = normAddress,
            Protocol = normProtocol,
            Port = normPort,
            Path = normPath,
            RoverPort = int.TryParse(A("roverPort"), out var rover) && rover >= 0 ? rover : null,
            RtspReliable = A("rtspReliable") is "1" or "true",
            NetworkTimeout = int.TryParse(A("networkTimeout"), out var timeout) ? timeout : 10000,
            BufferTime = int.TryParse(A("bufferTime"), out var buffer) ? buffer : -1,
            Active = true,
            Lat = positioned ? evt.Point.Lat : null,
            Lon = positioned ? evt.Point.Lon : null,
        };

        // UAS tracks carry __video on every 1–2 Hz position report — skip the
        // whole-file rewrite when nothing material changed (position jitter
        // under ~1 m included), and never flip an operator-idled feed back on.
        var existing = _videos.List().FirstOrDefault(v => v.Uid == uid);
        if (existing is not null)
        {
            incoming.Id = existing.Id;
            incoming.CreatedAt = existing.CreatedAt;
            incoming.Active = existing.Active;
            incoming.Lat ??= existing.Lat;
            incoming.Lon ??= existing.Lon;
            if (SameFeed(existing, incoming))
            {
                return;
            }

            _videos.Update(v => v.Uid == uid, _ => incoming);
            return;
        }

        incoming.Id = Guid.NewGuid().ToString("N");
        incoming.CreatedAt = clock.UtcNow;
        _videos.Add(incoming);
        logger.LogInformation("Video feed {Uid} ({Alias}) registered from CoT", uid, alias);
    }

    private static bool SameFeed(Domain.Video.VideoStream a, Domain.Video.VideoStream b) =>
        a.Alias == b.Alias && a.Address == b.Address && a.Protocol == b.Protocol
        && a.Port == b.Port && a.Path == b.Path && a.RoverPort == b.RoverPort
        && a.RtspReliable == b.RtspReliable && a.NetworkTimeout == b.NetworkTimeout
        && a.BufferTime == b.BufferTime && a.Active == b.Active
        && NearlySame(a.Lat, b.Lat) && NearlySame(a.Lon, b.Lon);

    private static bool NearlySame(double? a, double? b) =>
        a is null == b is null && (a is null || Math.Abs(a.Value - b!.Value) < 0.00001);

    private void ProjectCasEvac(CotEvent evt)
    {
        var detail = ParseDetail(evt);
        var medevac = detail?.Element("_medevac_");
        if (medevac is null)
        {
            return;
        }

        var fields = medevac.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value);
        var zmist = medevac.Element("zMist")?.Attributes().ToDictionary(a => a.Name.LocalName, a => a.Value);

        var report = new CasEvacReport(
            evt.Uid,
            SenderUid: detail?.Element("link")?.Attribute("uid")?.Value,
            Callsign: evt.Callsign ?? fields.GetValueOrDefault("title"),
            evt.Point.Lat, evt.Point.Lon,
            evt.Start,
            fields.GetValueOrDefault("title"),
            fields,
            zmist,
            clock.UtcNow);

        _casevac.Remove(c => c.Uid == evt.Uid);
        _casevac.Add(report);
        logger.LogInformation("CasEvac {Uid} ({Title})", evt.Uid, report.Title ?? "medevac");
    }

    private void ProjectAlert(CotEvent evt)
    {
        // b-a-o-can cancels the referenced emergency; other b-a-* raise one.
        var cancel = evt.Type.StartsWith("b-a-o-can", StringComparison.Ordinal);
        _alerts.Remove(a => a.Uid == evt.Uid);
        _alerts.Add(new AlertRecord(
            evt.Uid, evt.Type, evt.Callsign, evt.Point.Lat, evt.Point.Lon,
            Active: !cancel, evt.Time, clock.UtcNow));
        logger.LogInformation("Alert {Uid} {Type} active={Active}", evt.Uid, evt.Type, !cancel);
    }

    private static XElement? ParseDetail(CotEvent evt)
    {
        if (string.IsNullOrEmpty(evt.DetailXml))
        {
            return null;
        }

        try
        {
            return XElement.Parse($"<detail>{evt.DetailXml}</detail>");
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }
}
