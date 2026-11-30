using System.Text;
using System.Xml.Linq;
using FrostTak.Api.Events;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Options;
using FrostTak.Domain.DataPackages;
using FrostTak.Domain.Video;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// Video streams: registration and editing (<c>/api/videos</c>, an operator
/// surface like markers — not admin-gated), the Marti video connection manager
/// (<c>/Marti/vcm</c>) that feeds ATAK's video list a <c>&lt;videoConnections&gt;</c>
/// document (and, for mTLS clients, ingests feeds ATAK publishes back), and the
/// recordings directory (MediaMTX or any external recorder writes segments
/// there). Streams are stored in a JSON repo (no migration).
///
/// A positioned, active feed is also published as a <c>b-i-v</c> CoT event whose
/// <c>__video/ConnectionEntry</c> detail registers the feed in ATAK's video
/// manager — that persisted uid is what the generic broadcast
/// (<c>/api/cot/{uid}/send</c>) and mission-attach flows operate on.
/// </summary>
public static class VideoEndpoints
{
    public static void MapVideoEndpoints(this WebApplication app, FtTakOptions options)
    {
        var api = app.MapGroup("/api");
        // Shared with TypedCotProjectionService — one instance, one write lock.
        var repo = app.Services.GetRequiredService<JsonFileRepository<VideoStream>>();
        var recordingsDir = Path.Combine(options.DataDir, "videos", "recordings");

        api.MapGet("/videos", () => Results.Ok(repo.List().OrderBy(v => v.Alias).Select(ToDto)));

        api.MapPost("/videos", async (
            VideoRequest req, ISystemClock clock,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Alias) || string.IsNullOrWhiteSpace(req.Address))
            {
                return Results.BadRequest(new { error = "alias and address are required" });
            }

            if (!ValidPosition(req.Lat, req.Lon, out var posError))
            {
                return Results.BadRequest(new { error = posError });
            }

            // Accept a whole URL pasted into the address box: split any scheme
            // off so Address stores a bare host (ConnectionEntry/url stay sane).
            var (address, protocol, port, path) = VideoStream.NormalizeAddress(
                req.Address.Trim(),
                string.IsNullOrWhiteSpace(req.Protocol) ? "rtsp" : req.Protocol!.Trim().ToLowerInvariant(),
                req.Port ?? 8554,
                (req.Path ?? "").Trim().TrimStart('/'));

            var stream = new VideoStream
            {
                Id = Guid.NewGuid().ToString("N"),
                Uid = string.IsNullOrWhiteSpace(req.Uid) ? Guid.NewGuid().ToString() : req.Uid!,
                Alias = req.Alias.Trim(),
                Protocol = protocol,
                Address = address,
                Port = port,
                Path = path,
                RoverPort = req.RoverPort is { } rp && rp >= 0 ? rp : null,
                RtspReliable = req.RtspReliable ?? false,
                NetworkTimeout = req.NetworkTimeout ?? 10000,
                BufferTime = req.BufferTime ?? -1,
                Active = req.Active ?? true,
                Lat = req.Lat,
                Lon = req.Lon,
                CreatedAt = clock.UtcNow,
            };
            repo.Add(stream);

            if (IsOnMap(stream))
            {
                await PublishFeedCotAsync(stream, ingest, clock, ct);
            }

            return Results.Ok(ToDto(stream));
        });

        // Edit in place. Position/active transitions keep the CoT marker in
        // sync: on-map → re-issued under the same uid (newest-wins everywhere),
        // off-map → t-x-d-d so devices and the web drop the stale pin.
        api.MapPut("/videos/{id}", async (
            string id, VideoRequest req, ISystemClock clock, Application.Ports.ICotStore cotStore,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            var existing = repo.List().FirstOrDefault(v => v.Id == id);
            if (existing is null)
            {
                return Results.NotFound();
            }

            if (!ValidPosition(req.Lat, req.Lon, out var posError))
            {
                return Results.BadRequest(new { error = posError });
            }

            var wasOnMap = IsOnMap(existing);
            // Normalize here too: a pasted URL in the address box is split, and
            // any legacy scheme-polluted existing.Address self-heals on edit.
            var (address, protocol, port, path) = VideoStream.NormalizeAddress(
                string.IsNullOrWhiteSpace(req.Address) ? existing.Address : req.Address.Trim(),
                string.IsNullOrWhiteSpace(req.Protocol) ? existing.Protocol : req.Protocol!.Trim().ToLowerInvariant(),
                req.Port ?? existing.Port,
                req.Path is null ? existing.Path : req.Path.Trim().TrimStart('/'));

            var updated = new VideoStream
            {
                Id = existing.Id,
                Uid = existing.Uid,
                Alias = string.IsNullOrWhiteSpace(req.Alias) ? existing.Alias : req.Alias.Trim(),
                Protocol = protocol,
                Address = address,
                Port = port,
                Path = path,
                // A negative rover port clears it (TAK wire convention: -1 =
                // unset) — null-means-unchanged leaves no other way to unset.
                RoverPort = req.RoverPort is { } rp ? (rp >= 0 ? rp : null) : existing.RoverPort,
                RtspReliable = req.RtspReliable ?? existing.RtspReliable,
                NetworkTimeout = req.NetworkTimeout ?? existing.NetworkTimeout,
                BufferTime = req.BufferTime ?? existing.BufferTime,
                Active = req.Active ?? existing.Active,
                // ClearPosition takes the feed off the map; otherwise lat/lon
                // merge like every other field (null = unchanged).
                Lat = req.ClearPosition == true ? null : req.Lat ?? existing.Lat,
                Lon = req.ClearPosition == true ? null : req.Lon ?? existing.Lon,
                CreatedAt = existing.CreatedAt,
            };

            if (!repo.Update(v => v.Id == id, _ => updated))
            {
                return Results.NotFound();
            }

            if (IsOnMap(updated))
            {
                await PublishFeedCotAsync(updated, ingest, clock, ct);
            }
            else
            {
                // Retire whenever the feed is off-map now — not just when the
                // position was removed: a feed shared via /send or a mission
                // attach has a persisted CoT even without ever being on-map,
                // and this is the only edit-path cleanup for it. Harmless when
                // no CoT exists.
                await RetireFeedCotAsync(updated.Uid, ingest, cotStore, clock, ct);
            }

            return Results.Ok(ToDto(updated));
        });

        api.MapDelete("/videos/{id}", async (
            string id, ISystemClock clock, Application.Ports.ICotStore cotStore,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            var existing = repo.List().FirstOrDefault(v => v.Id == id);
            if (existing is null || !repo.Remove(v => v.Id == id))
            {
                return Results.NotFound();
            }

            // Retire unconditionally: a feed may have been shared (send/mission)
            // even without a map position, and the retire is harmless otherwise.
            await RetireFeedCotAsync(existing.Uid, ingest, cotStore, clock, ct);
            return Results.Ok(new { deleted = id });
        });

        // Share the feed over CoT: to every TAK client (no body), to one contact
        // (callsign), or into specific channels. Unpositioned feeds are sent at
        // 0/0 — ATAK still registers the ConnectionEntry in its video manager.
        api.MapPost("/videos/{id}/send", async (
            string id, VideoSendRequest? req, ISystemClock clock, AuditLog audit, HttpContext ctx,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            var stream = repo.List().FirstOrDefault(v => v.Id == id);
            if (stream is null)
            {
                return Results.NotFound();
            }

            var xml = BuildFeedCot(stream, clock.UtcNow);
            if (!string.IsNullOrWhiteSpace(req?.Callsign))
            {
                xml = CotFactory.Retarget(xml, clock.UtcNow, req!.Callsign);
            }

            var channels = (req?.Channels ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
            var result = await ingest.HandleAsync(
                new IngestCotCommand(xml, "web:video", channels.Count > 0 ? channels : null), ct);
            if (!result.Accepted)
            {
                return Results.BadRequest(new { error = result.Reason });
            }

            var sentTo = !string.IsNullOrWhiteSpace(req?.Callsign) ? req!.Callsign!
                : channels.Count > 0 ? string.Join(",", channels)
                : "broadcast";
            audit.Record(Actor(ctx), "video.send", stream.Alias, $"→ {sentTo}");
            return Results.Ok(new { uid = stream.Uid, sentTo });
        });

        // Attach the feed to a mission (name or id). The CoT is persisted first
        // so the change feed and mission detail resolve the uid — otherwise
        // subscribers see an unresolvable item.
        api.MapPost("/videos/{id}/mission", async (
            string id, VideoMissionRequest req, ISystemClock clock, AuditLog audit, HttpContext ctx,
            IAdminStore<Domain.Missions.Mission> missions, MissionDataService missionData,
            Application.Messaging.ICotBroker broker, Application.Ports.ICotStore cotStore,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            var stream = repo.List().FirstOrDefault(v => v.Id == id);
            if (stream is null)
            {
                return Results.NotFound();
            }

            var wanted = (req.Mission ?? "").Trim();
            if (wanted.Length == 0)
            {
                return Results.BadRequest(new { error = "mission is required" });
            }

            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m =>
                string.Equals(m.Name, wanted, StringComparison.OrdinalIgnoreCase) || m.Id == wanted);
            if (mission is null)
            {
                return Results.NotFound(new { error = $"mission '{wanted}' not found" });
            }

            await PublishFeedCotAsync(stream, ingest, clock, ct);

            var added = missionData.AddUid(mission.Name, stream.Uid, clock.UtcNow, Actor(ctx));
            if (added)
            {
                missionData.RecordChange(new MissionChangeEntry(
                    "ADD_CONTENT", mission.Name, mission.Id, clock.UtcNow, Actor(ctx), stream.Uid, null));
                missionData.SnapshotCot(stream.Uid, BuildFeedCot(stream, clock.UtcNow), null);
                await MissionChangeBroadcaster.PushAsync(
                    broker, cotStore, clock, mission, "ADD_CONTENT", stream.Uid, Actor(ctx), ct);
            }

            audit.Record(Actor(ctx), "video.mission.attach", stream.Alias, $"→ mission {mission.Name}");
            return Results.Ok(new { mission = mission.Name, uid = stream.Uid, added });
        });

        // Package the feed as a data package: an ATAK video-manager
        // <videoConnections> XML inside a MissionPackage zip, registered like any
        // other data package so it can be downloaded or synced. ATAK imports it
        // straight into its video manager.
        api.MapPost("/videos/{id}/package", async (
            string id, FtTakOptions options, IAdminStore<DataPackage> packages,
            ISystemClock clock, AuditLog audit, HttpContext ctx, CancellationToken ct) =>
        {
            var stream = repo.List().FirstOrDefault(v => v.Id == id);
            if (stream is null)
            {
                return Results.NotFound();
            }

            var pkg = await PublishVideoPackageAsync(stream, options, packages, clock, ct);
            audit.Record(Actor(ctx), "video.package", stream.Alias, pkg.Name);
            return Results.Ok(new { package = pkg });
        });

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
            ResolveRecording(recordingsDir, path) is { } rooted
                ? Results.File(rooted, "video/mp4", enableRangeProcessing: true)
                : Results.NotFound());

        api.MapDelete("/videos/recordings/{**path}", (string path, AuditLog audit, HttpContext ctx) =>
        {
            if (ResolveRecording(recordingsDir, path) is not { } rooted)
            {
                return Results.NotFound();
            }

            File.Delete(rooted);
            audit.Record(Actor(ctx), "video.recording.delete", path);
            return Results.Ok(new { deleted = path });
        });

        // ATAK video connection manager: the client GETs its feed list here, and
        // "Add → send to server" POSTs a <videoConnections> document back. The
        // POST body is honoured only when the client certificate chains to the
        // FT-TAK CA (an enrolled device) — this route sits outside the /api
        // bearer gate, and the client-cert listeners accept ANY presented cert
        // at the handshake (ClientCertificateValidation is permissive), so mere
        // cert presence would let a self-signed cert register or hijack feeds.
        app.MapMethods("/Marti/vcm", ["GET", "POST"], async (
            HttpContext ctx, ISystemClock clock, FrostTak.Infrastructure.Pki.DevCertificateAuthority ca) =>
        {
            if (HttpMethods.IsPost(ctx.Request.Method)
                && ctx.Connection.ClientCertificate is { } clientCert
                && IssuedByFtTakCa(clientCert, ca.CaCertificate))
            {
                // Bounded read: feed documents are a few KB; anything larger is abuse.
                using var reader = new StreamReader(ctx.Request.Body);
                var buffer = new char[64 * 1024];
                var read = await reader.ReadBlockAsync(buffer, ctx.RequestAborted);
                UpsertPostedFeeds(repo, new string(buffer, 0, read), clock.UtcNow);
            }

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

    /// <summary>A feed shows on maps when it is active and has a position.</summary>
    private static bool IsOnMap(VideoStream v) => v.Active && v.Lat is not null && v.Lon is not null;

    /// <summary>
    /// True when the presented client certificate chains to the FT-TAK CA.
    /// Revocation is NOT checked here — the mTLS revocation middleware already
    /// rejected revoked serials before the request reached the endpoint.
    /// </summary>
    private static bool IssuedByFtTakCa(
        System.Security.Cryptography.X509Certificates.X509Certificate2 client,
        System.Security.Cryptography.X509Certificates.X509Certificate2 ca)
    {
        using var chain = new System.Security.Cryptography.X509Certificates.X509Chain();
        chain.ChainPolicy.TrustMode = System.Security.Cryptography.X509Certificates.X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(ca);
        chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
        return chain.Build(client);
    }

    internal static string BuildFeedCot(VideoStream v, DateTimeOffset now)
    {
        // ATAK's ConnectionEntry protocol enum has no "hls" member — HLS feeds
        // are conventionally shared as https with an .m3u8 path. The stored
        // protocol stays "hls" for the web player; only the CoT translates.
        var protocol = v.Protocol == "hls" ? "https" : v.Protocol;
        // Strip any scheme a legacy row stored in Address so neither the url
        // (no "rtsp://rtsp://…") nor the ConnectionEntry address (a host, not a
        // URL — iTAK parses its host/port/path form from it) comes out malformed.
        var address = VideoStream.HostOf(v.Address);
        var url = $"{protocol}://{address}:{v.Port}/{v.Path}";
        return CotFactory.BuildVideoFeed(
            v.Uid, v.Alias, v.Lat ?? 0, v.Lon ?? 0, url,
            protocol, address, v.Port, v.Path,
            v.RoverPort, v.RtspReliable, v.NetworkTimeout, v.BufferTime, now);
    }

    private static string Esc(string? s) => System.Security.SecurityElement.Escape(s ?? "") ?? "";

    private static string VideoSlug(string? name)
    {
        var s = new string((name ?? "video").Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        return s.Length == 0 ? "video" : s.ToLowerInvariant();
    }

    // ATAK video-manager <videoConnections> XML (what its data-package import
    // reads). Same protocol/host normalisation as the CoT feed (hls → https).
    private static string BuildVideoFeedXml(VideoStream v)
    {
        var protocol = v.Protocol == "hls" ? "https" : v.Protocol;
        var address = VideoStream.HostOf(v.Address);
        var path = (v.Path ?? "").TrimStart('/');
        return
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n"
            + "<videoConnections>\n  <feed>\n    <active>true</active>\n"
            + $"    <alias>{Esc(v.Alias)}</alias>\n    <uid>{Esc(v.Uid)}</uid>\n"
            + $"    <address>{Esc(address)}</address>\n    <port>{v.Port}</port>\n"
            + $"    <roverPort>{v.RoverPort ?? -1}</roverPort>\n    <ignoreEmbeddedKLV>false</ignoreEmbeddedKLV>\n"
            + $"    <protocol>{Esc(protocol)}</protocol>\n    <path>/{Esc(path)}</path>\n"
            + $"    <buffer>{v.BufferTime}</buffer>\n    <timeout>{v.NetworkTimeout}</timeout>\n"
            + $"    <rtspReliable>{(v.RtspReliable ? 1 : 0)}</rtspReliable>\n  </feed>\n</videoConnections>\n";
    }

    private static async Task<DataPackage> PublishVideoPackageAsync(
        VideoStream v, FtTakOptions options, IAdminStore<DataPackage> packages,
        ISystemClock clock, CancellationToken ct)
    {
        var safe = VideoSlug(v.Alias);
        var dir = System.IO.Path.Combine(options.DataDir, "datapackages");
        System.IO.Directory.CreateDirectory(dir);
        var tmp = System.IO.Path.Combine(dir, $".tmp-{Guid.NewGuid():N}");

        var feed = BuildVideoFeedXml(v);
        var manifest =
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<MissionPackageManifest version=\"2\">\n"
            + $"   <Configuration>\n      <Parameter name=\"uid\" value=\"{Guid.NewGuid()}\"/>\n"
            + $"      <Parameter name=\"name\" value=\"{Esc(v.Alias)}\"/>\n"
            + "      <Parameter name=\"remarks\" value=\"FT-TAK video feed\"/>\n   </Configuration>\n"
            + $"   <Contents>\n      <Content ignore=\"false\" zipEntry=\"video/{safe}.xml\">\n"
            + $"         <Parameter name=\"name\" value=\"{Esc(v.Alias)}\"/>\n"
            + "         <Parameter name=\"contentType\" value=\"Video\"/>\n      </Content>\n   </Contents>\n</MissionPackageManifest>\n";

        await using (var fs = System.IO.File.Create(tmp))
        using (var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create))
        {
            var mEntry = zip.CreateEntry("MANIFEST/manifest.xml");
            await using (var w = mEntry.Open()) { await w.WriteAsync(Encoding.UTF8.GetBytes(manifest), ct); }
            var fEntry = zip.CreateEntry($"video/{safe}.xml");
            await using (var w = fEntry.Open()) { await w.WriteAsync(Encoding.UTF8.GetBytes(feed), ct); }
        }

        string hash;
        await using (var fs = System.IO.File.OpenRead(tmp))
        {
            hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
        }

        var finalPath = System.IO.Path.Combine(dir, hash);
        if (System.IO.File.Exists(finalPath)) { System.IO.File.Delete(tmp); }
        else { System.IO.File.Move(tmp, finalPath); }

        var pkg = new DataPackage
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = $"{safe}-video.zip",
            Hash = hash,
            SizeBytes = new System.IO.FileInfo(finalPath).Length,
            MimeType = "application/zip",
            CreatedAt = clock.UtcNow,
        };
        await packages.AddAsync(pkg, ct);
        return pkg;
    }

    internal static async Task PublishFeedCotAsync(
        VideoStream v, ICommandHandler<IngestCotCommand, IngestResult> ingest, ISystemClock clock, CancellationToken ct) =>
        await ingest.HandleAsync(new IngestCotCommand(BuildFeedCot(v, clock.UtcNow), "web:video"), ct);

    // The standard delete choreography: t-x-d-d removes it from devices; the
    // store must forget it too, or the pin resurrects on web backfill.
    private static async Task RetireFeedCotAsync(
        string uid, ICommandHandler<IngestCotCommand, IngestResult> ingest,
        Application.Ports.ICotStore cotStore, ISystemClock clock, CancellationToken ct)
    {
        // Resolve callsign/type BEFORE the journal forgets the uid below — the
        // EVENTS feed needs it and can't safely look it up afterward.
        var deleted = await cotStore.GetLatestByUidAsync(uid, ct);
        await ingest.HandleAsync(
            new IngestCotCommand(CotFactory.BuildDelete(uid, clock.UtcNow, deleted?.Callsign, deleted?.Type), "web:video"), ct);
        await cotStore.DeleteByUidAsync(uid, ct);
    }

    private static bool ValidPosition(double? lat, double? lon, out string error)
    {
        error = "";
        if (lat is null != lon is null)
        {
            error = "lat and lon must be set together";
            return false;
        }

        if (lat is < -90 or > 90 || lon is < -180 or > 180)
        {
            error = "lat/lon out of range";
            return false;
        }

        return true;
    }

    /// <summary>
    /// Upsert feeds from an ATAK-posted <c>&lt;videoConnections&gt;</c> (or bare
    /// <c>&lt;feed&gt;</c>) document, keyed on uid. Malformed bodies are ignored —
    /// the response is the feed list either way, matching TAK Server behaviour.
    /// </summary>
    private static void UpsertPostedFeeds(JsonFileRepository<VideoStream> repo, string body, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return;
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(body);
        }
        catch (System.Xml.XmlException)
        {
            return;
        }

        foreach (var feed in doc.Descendants("feed").Take(50))
        {
            string El(string name) => feed.Element(name)?.Value?.Trim() ?? "";
            var uid = El("uid");
            var alias = El("alias");
            var address = El("address");
            if (uid.Length == 0 || alias.Length == 0 || address.Length == 0)
            {
                continue;
            }

            // Older ATAK feed documents carry <timeout>/<buffer> instead of
            // the networkTimeout/bufferTime names this server emits.
            var timeoutText = El("networkTimeout") is { Length: > 0 } nt ? nt : El("timeout");
            var bufferText = El("bufferTime") is { Length: > 0 } bt ? bt : El("buffer");

            // An ATAK feed doc can carry a URL in <address>; store a bare host.
            var (normAddress, normProtocol, normPort, normPath) = VideoStream.NormalizeAddress(
                address,
                El("protocol") is { Length: > 0 } proto ? proto.ToLowerInvariant() : "rtsp",
                int.TryParse(El("port"), out var port) ? port : 8554,
                El("path").TrimStart('/'));

            var incoming = new VideoStream
            {
                Uid = uid,
                Alias = alias,
                Address = normAddress,
                Protocol = normProtocol,
                Port = normPort,
                Path = normPath,
                RoverPort = int.TryParse(El("roverPort"), out var rover) && rover >= 0 ? rover : null,
                RtspReliable = El("rtspReliable") is "1" or "true",
                NetworkTimeout = int.TryParse(timeoutText, out var timeout) ? timeout : 10000,
                BufferTime = int.TryParse(bufferText, out var buffer) ? buffer : -1,
                Active = true,
            };

            var updated = repo.Update(v => v.Uid == uid, v =>
            {
                incoming.Id = v.Id;
                incoming.Lat = v.Lat;   // vcm documents carry no position
                incoming.Lon = v.Lon;
                incoming.Active = v.Active; // never reactivate an idled feed
                incoming.CreatedAt = v.CreatedAt;
                return incoming;
            });
            if (!updated)
            {
                incoming.Id = Guid.NewGuid().ToString("N");
                incoming.CreatedAt = now;
                repo.Add(incoming);
            }
        }
    }

    private static string? ResolveRecording(string recordingsDir, string path)
    {
        var full = System.IO.Path.Combine(recordingsDir, path);
        var rooted = System.IO.Path.GetFullPath(full);
        // Anchor the prefix to a trailing separator so a sibling directory
        // like "recordings-x" can't satisfy the containment check.
        var baseDir = System.IO.Path.GetFullPath(recordingsDir)
            .TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        return rooted.StartsWith(baseDir, StringComparison.Ordinal) && File.Exists(rooted) ? rooted : null;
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
        networkTimeout = v.NetworkTimeout,
        bufferTime = v.BufferTime,
        active = v.Active,
        lat = v.Lat,
        lon = v.Lon,
        url = v.Url,
        createdAt = v.CreatedAt,
    };

    private static string Actor(HttpContext ctx) => ctx.Items["username"] as string ?? "system";

    private static string X(string value) => System.Security.SecurityElement.Escape(value) ?? value;
}

internal sealed record VideoRequest(
    string? Alias, string? Uid, string? Protocol, string? Address, int? Port, string? Path,
    int? RoverPort, bool? RtspReliable, int? NetworkTimeout, int? BufferTime,
    double? Lat = null, double? Lon = null, bool? Active = null, bool? ClearPosition = null);

internal sealed record VideoSendRequest(string? Callsign, List<string>? Channels);

internal sealed record VideoMissionRequest(string? Mission);
