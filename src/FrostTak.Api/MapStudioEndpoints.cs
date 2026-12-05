using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FrostTak.Api.Events;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Messaging;
using FrostTak.Application.Options;
using FrostTak.Application.Ports;
using FrostTak.Domain.DataPackages;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Missions;
using Microsoft.Data.Sqlite;

namespace FrostTak.Api;

/// <summary>
/// Map Studio: FT-TAK's built-in tile-server surface. Drives the mapbuilder
/// sidecar (Planetiler) over a file queue on the shared /mapdata volume to
/// generate vector MBTiles (OpenMapTiles schema → building footprints +
/// render_height for client-side 3D extrusion), lists the unified sources /
/// generated packages, and serves the vector tiles so the operator map (and
/// ATAK, via the tile proxy) render from them. Management routes are admin;
/// the tile-serving route is public map data (allowlisted in AuthMiddleware).
/// </summary>
public static class MapStudioEndpoints
{
    public static void MapMapStudioEndpoints(this WebApplication app, FtTakOptions options)
    {
        var api = app.MapGroup("/api/mapstudio");
        var root = Path.Combine(options.DataDir, "mapbuilder");
        var jobsDir = Path.Combine(root, "jobs");
        var pkgDir = Path.Combine(root, "packages");
        var pkg3dDir = Path.Combine(root, "packages3d");
        var revocation = app.Services.GetRequiredService<Security.ICertificateRevocationService>();

        static bool IsAdmin(HttpContext ctx) => ctx.Items["AuthToken"] is AuthToken { Role: "administrator" };

        // Experimental: when options.RequireDeviceCert is on, the device-facing
        // tile + descriptor routes below additionally require the caller's
        // existing mTLS client certificate (issued by the FT-TAK CA, not
        // revoked) — same check as the update server. Off by default, so
        // today's fully-public behavior (these routes are allowlisted in
        // AuthMiddleware) is unchanged. NOTE: in production these URLs are
        // served over the plain-HTTP nginx path (see BaseUrl below), which
        // carries no client certificate — this only has effect when reached
        // directly on the mTLS port (:8443), for testing.
        bool DeviceOk(HttpContext ctx) => !options.RequireDeviceCert || Security.DeviceCertAuth.Ok(ctx, revocation);

        // Unified sources view: the tile-proxy aliases + generated vector packages.
        api.MapGet("/sources", (HttpContext ctx) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            var proxy = TileProxyEndpoints.ListSources(options)
                .Select(s => new { id = s.Id, label = s.Label, maxZoom = s.MaxZoom, kind = "proxy" });
            return Results.Ok(proxy);
        });

        // Build jobs from the shared queue (file-backed, read live).
        api.MapGet("/jobs", (HttpContext ctx) =>
            IsAdmin(ctx) ? Results.Ok(ReadJobs(jobsDir)) : Results.StatusCode(403));

        // Build-agent liveness: the last heartbeat the mapbuilder sidecar wrote
        // (agent.status, refreshed every tick whether idle or building), so the
        // admin can show "build agent online · last contact Ns ago" even when no
        // job is running — a clear signal the sidecar itself is up.
        api.MapGet("/agent", (HttpContext ctx, ISystemClock clock) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            object Offline() => new { online = false, lastContact = (string?)null, ageSeconds = (double?)null, building = (string?)null };
            var file = Path.Combine(root, "agent.status");
            if (!File.Exists(file))
            {
                return Results.Ok(Offline());
            }

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var at = doc.RootElement.TryGetProperty("at", out var a) ? a.GetString() : null;
                var building = doc.RootElement.TryGetProperty("building", out var b) && b.ValueKind == JsonValueKind.String
                    ? b.GetString()
                    : null;
                if (!DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                        out var ts))
                {
                    return Results.Ok(Offline());
                }

                var age = Math.Max(0, (clock.UtcNow - ts).TotalSeconds);
                return Results.Ok(new { online = age <= 30, lastContact = at, ageSeconds = age, building });
            }
            catch
            {
                return Results.Ok(Offline());
            }
        });

        api.MapPost("/jobs", async (HttpContext ctx, MapBuildRequest req, AuditLog audit, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "name is required" });
            }

            if (string.IsNullOrWhiteSpace(req.Area) && string.IsNullOrWhiteSpace(req.Bounds))
            {
                return Results.BadRequest(new { error = "area (Geofabrik region) or bounds is required" });
            }

            Directory.CreateDirectory(jobsDir);
            var id = Guid.NewGuid().ToString("N")[..12];
            var slug = Slug(req.Name);
            var job = new
            {
                id,
                name = slug,
                area = req.Area?.Trim(),
                bounds = req.Bounds?.Trim(),
                minzoom = Math.Clamp(req.MinZoom ?? 0, 0, 14),
                maxzoom = Math.Clamp(req.MaxZoom ?? 14, 1, 15),
                // "building" = 3D-buildings overlay only; "all" = full OpenMapTiles
                // map that paints the globe standalone in ATAK (like a Map Room map).
                layers = req.Full == true ? "all" : "building",
                // "vector" = OpenMapTiles pipeline; "3dbuildings" = glTF extrusion.
                format = string.IsNullOrWhiteSpace(req.Format) ? "vector" : req.Format.Trim().ToLowerInvariant(),
                // ATAK base-layer mode stamped into the finished mbtiles (auto|overlay|base).
                overlayMode = req.OverlayMode is "overlay" or "base" ? req.OverlayMode : "auto",
            };
            await File.WriteAllTextAsync(Path.Combine(jobsDir, $"{id}.json"), JsonSerializer.Serialize(job), ct);
            await File.WriteAllTextAsync(Path.Combine(jobsDir, $"{id}.status"), "{\"state\":\"queued\"}", ct);
            audit.Record(ctx.Items["username"] as string ?? "admin", "mapstudio.build", slug,
                req.Area ?? req.Bounds, Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { id, name = slug });
        });

        api.MapDelete("/jobs/{id}", (HttpContext ctx, string id) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            var safe = Path.GetFileName(id);

            // A build still in flight runs as a background process in the
            // mapbuilder sidecar; deleting the bookkeeping files alone doesn't
            // stop it — the sidecar's heartbeat rewrites <id>.status every few
            // seconds while it runs, and writes a finished package on
            // completion, so the "removed" job just comes back. Drop a cancel
            // marker the sidecar polls for so it actually kills the build.
            try { File.WriteAllText(Path.Combine(jobsDir, safe + ".cancel"), ""); } catch { /* best effort */ }

            // .status is what ReadJobs keys off (see below) — if it won't
            // delete (e.g. a permission/ownership mismatch between whatever
            // wrote it and this process), the row just reappears on the next
            // poll with no indication why. Report that instead of a false OK,
            // so "stuck, can't cancel" shows an actual error rather than
            // silently doing nothing.
            string? deleteError = null;
            foreach (var ext in new[] { ".json", ".json.processing", ".status", ".log" })
            {
                var f = Path.Combine(jobsDir, safe + ext);
                if (File.Exists(f))
                {
                    try
                    {
                        File.Delete(f);
                    }
                    catch (Exception ex) when (ext == ".status")
                    {
                        deleteError = ex.Message;
                    }
                    catch
                    {
                        // .json/.json.processing/.log are cosmetic — missing them
                        // doesn't bring the row back, so a failure there is still
                        // best-effort.
                    }
                }
            }

            if (deleteError is not null)
            {
                return Results.Json(
                    new { error = $"cancel marker dropped (the build will stop), but couldn't remove its status file: {deleteError}" },
                    statusCode: StatusCodes.Status500InternalServerError);
            }

            return Results.Ok(new { removed = safe });
        });

        // The sidecar's full build output for one job (jobs/<id>.log). Lets the
        // operator see WHY a build failed (Planetiler/buildings3d stderr) and tail
        // progress live while it runs. Tails the last 256 KB of large logs; reads
        // shared so it works while the sidecar is still writing.
        api.MapGet("/jobs/{id}/log", (HttpContext ctx, string id) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            var safe = Path.GetFileName(id);
            if (safe.Length == 0 || safe.Contains(".."))
            {
                return Results.NotFound();
            }

            var logFile = Path.Combine(jobsDir, safe + ".log");
            if (!File.Exists(logFile))
            {
                return Results.Ok(new { id = safe, exists = false, log = "", bytes = 0L, truncated = false });
            }

            const long maxBytes = 256 * 1024;
            try
            {
                using var fs = new FileStream(
                    logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var total = fs.Length;
                if (total > maxBytes)
                {
                    fs.Seek(-maxBytes, SeekOrigin.End);
                }

                using var reader = new StreamReader(fs);
                var text = reader.ReadToEnd();
                return Results.Ok(new { id = safe, exists = true, log = text, bytes = total, truncated = total > maxBytes });
            }
            catch (IOException)
            {
                // momentary lock while the sidecar rotates/writes — caller retries
                return Results.Ok(new { id = safe, exists = true, log = "", bytes = 0L, truncated = false });
            }
        });

        // Generated vector packages.
        api.MapGet("/packages", (HttpContext ctx) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            if (!Directory.Exists(pkgDir))
            {
                return Results.Ok(Array.Empty<object>());
            }

            var files = new DirectoryInfo(pkgDir).EnumerateFiles("*.mbtiles")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f =>
                {
                    var stats = ReadTileStats(f.FullName);
                    return new
                    {
                        name = Path.GetFileNameWithoutExtension(f.Name),
                        sizeBytes = f.Length,
                        builtAt = new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero),
                        // [west, south, east, north] — from MBTiles metadata, else
                        // derived from the tile coverage (building-only packages often
                        // ship no bounds metadata, which left "Make ATAK map" disabled).
                        bounds = ReadBounds(f.FullName) ?? DeriveBounds(f.FullName),
                        // One tile that actually exists (XYZ): building-only packages
                        // have NO low-zoom tiles, so the UI "tiles" probe must not
                        // hardcode 0/0/0 (that 404s for anything bigger than a city).
                        sample = ReadSampleTile(f.FullName),
                        // Does the package actually hold data (for the web 3D map AND
                        // ATAK streaming), and is it a buildings overlay or a full
                        // standalone map? Drives the UI's data/usability badges and
                        // gates the ATAK import action when there's nothing to stream.
                        tileCount = stats.Count,
                        tileMinZoom = stats.MinZoom,
                        tileMaxZoom = stats.MaxZoom,
                        buildingsOnly = IsBuildingOnly(f.FullName),
                        // Per-set ATAK base-layer control: "auto" (derive from
                        // content), "overlay" (transparent over the device base —
                        // fixes a partial map painting grey), or "base" (standalone).
                        overlayMode = ReadOverlayMode(f.FullName),
                    };
                })
                .ToList();
            return Results.Ok(files);
        });

        api.MapDelete("/packages/{name}", (HttpContext ctx, string name) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            var f = SafePackage(pkgDir, name);
            if (f is null || !File.Exists(f))
            {
                return Results.NotFound();
            }

            try { File.Delete(f); } catch { /* best effort */ }
            return Results.Ok(new { removed = name });
        });

        // Per-set ATAK base-layer control: "auto" (derive from content), "overlay"
        // (transparent over the device's imagery base — fixes a partial map painting
        // grey), or "base" (standalone). Stored in the MBTiles so it travels with the
        // package; the StreamingTiles descriptor reflects it on the next ATAK import.
        api.MapPost("/packages/{name}/overlay", (HttpContext ctx, string name,
            SetOverlayRequest req, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            var f = SafePackage(pkgDir, name);
            if (f is null || !File.Exists(f))
            {
                return Results.NotFound();
            }

            var mode = (req.Mode ?? "").Trim().ToLowerInvariant();
            if (mode is not ("auto" or "overlay" or "base"))
            {
                return Results.BadRequest(new { error = "mode must be auto, overlay, or base" });
            }

            // Distinguish a genuine write failure (locked/read-only package file) from a
            // bad mode — the old code reported both as "invalid mode", which was wrong.
            var writeError = WriteOverlayMode(f, mode);
            if (writeError is not null)
            {
                return Results.Problem($"Could not update \"{name}\": {writeError}");
            }

            audit.Record(ctx.Items["username"] as string ?? "admin", "mapstudio.overlay", name,
                mode, Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { name, overlayMode = mode, overlay = ResolveOverlay(f) });
        });

        // Publish a vector/buildings package as a data package so it can be
        // downloaded or synced like any other: the vector MBTiles (the data) plus
        // the ATAK StreamingTiles descriptor (the streaming source) in one DE26
        // zip, registered in the data-package store.
        api.MapPost("/packages/{name}/package", async (HttpContext ctx, string name,
            IAdminStore<DataPackage> packages, ISystemClock clock, AuditLog audit,
            Security.TileTokenService tokens, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            var f = SafePackage(pkgDir, name);
            if (f is null || !File.Exists(f))
            {
                return Results.NotFound();
            }

            // ATAK's native importer (what reads this once it's a data package on a
            // device) goes by the standard mbtiles `type` key, not the live
            // DescriptorObject(). That key is Planetiler's own default until an
            // admin explicitly flips the per-package BASE dropdown — re-resolve and
            // persist it here so a package that was never touched still ships with
            // the right overlay/baselayer classification.
            WriteOverlayMode(f, ReadOverlayMode(f));

            var descriptor = JsonSerializer.Serialize(DescriptorObject(name, f, BaseUrl(ctx, options), tokens.Current));
            var pkg = await PublishVectorPackageAsync(name, f, descriptor, options, packages, clock, ct);
            audit.Record(ctx.Items["username"] as string ?? "admin", "mapstudio.package", name,
                pkg.Name, Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { package = pkg });
        });

        // Publish (if needed) + attach the package to an EXISTING mission. No blob
        // copy — mission sync resolves the hash, so the ADD_CONTENT change + the
        // mission-change CoT is all subscribed EUDs need to pull it.
        api.MapPost("/packages/{name}/mission", async (HttpContext ctx, string name,
            AttachMapPackageRequest req, IAdminStore<DataPackage> packages,
            IAdminStore<Mission> missions, MissionDataService missionData, ISystemClock clock,
            ICotBroker broker, ICotStore cotStore, AuditLog audit,
            Security.TileTokenService tokens, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            var f = SafePackage(pkgDir, name);
            if (f is null || !File.Exists(f))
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

            // Same re-resolve-and-persist as the plain /package route — see its comment.
            WriteOverlayMode(f, ReadOverlayMode(f));

            var descriptor = JsonSerializer.Serialize(DescriptorObject(name, f, BaseUrl(ctx, options), tokens.Current));
            var pkg = await PublishVectorPackageAsync(name, f, descriptor, options, packages, clock, ct);
            if (pkg.Hash is not { Length: > 0 } hash)
            {
                return Results.StatusCode(500);
            }

            var actor = ctx.Items["username"] as string ?? "admin";
            missionData.RecordChange(new MissionChangeEntry(
                "ADD_CONTENT", mission.Name, mission.Id, clock.UtcNow, actor, null, hash));
            await MissionChangeBroadcaster.PushAsync(broker, cotStore, clock, mission, "ADD_CONTENT", hash, actor, ct);
            audit.Record(actor, "mapstudio.mission.attach", name,
                $"package {pkg.Name} → mission {mission.Name}", Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { mission = mission.Name, package = pkg.Name });
        });

        // 3D-buildings packages: built glTF/3D-Tiles zips, listed/downloaded/published
        // separately from the vector .mbtiles packages above.
        api.MapGet("/packages3d", (HttpContext ctx) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            if (!Directory.Exists(pkg3dDir))
            {
                return Results.Ok(Array.Empty<object>());
            }

            var files = new DirectoryInfo(pkg3dDir).EnumerateFiles("*.zip")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => new
                {
                    name = Path.GetFileNameWithoutExtension(f.Name),
                    sizeBytes = f.Length,
                    builtAt = new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero),
                })
                .ToList();
            return Results.Ok(files);
        });

        api.MapGet("/packages3d/{name}/download", (HttpContext ctx, string name) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            var f = SafePackage3d(pkg3dDir, name);
            if (f is null || !File.Exists(f))
            {
                return Results.NotFound();
            }

            var slug = Path.GetFileNameWithoutExtension(f);
            return Results.File(f, "application/zip", $"{slug}-3dbuildings.zip");
        });

        // Register a built 3D-buildings zip as a data package so it shows up on
        // the Data Packages admin page and syncs to EUDs like any other package.
        api.MapPost("/packages3d/{name}/publish", async (HttpContext ctx, string name,
            IAdminStore<DataPackage> packages, AuditLog audit, ISystemClock clock, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Results.StatusCode(403);
            }

            var f = SafePackage3d(pkg3dDir, name);
            if (f is null || !File.Exists(f))
            {
                return Results.NotFound();
            }

            var slug = Path.GetFileNameWithoutExtension(f);
            var dir = Path.Combine(options.DataDir, "datapackages");
            Directory.CreateDirectory(dir);

            string hash;
            await using (var stream = File.OpenRead(f))
            {
                hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
            }

            var finalPath = Path.Combine(dir, hash);
            if (!File.Exists(finalPath))
            {
                File.Copy(f, finalPath);
            }

            var pkg = new DataPackage
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Name = $"{slug}-3dbuildings.zip",
                Hash = hash,
                SizeBytes = new FileInfo(finalPath).Length,
                MimeType = "application/zip",
                CreatedAt = clock.UtcNow,
            };
            await packages.AddAsync(pkg, ct);
            audit.Record(ctx.Items["username"] as string ?? "admin", "mapstudio.publish3d", slug,
                $"data package {pkg.Name}", Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { id = pkg.Id, name = pkg.Name });
        });

        // Serve vector tiles from a package — XYZ request, TMS row in MBTiles.
        // Public map data (map/ATAK fetch without a bearer); allowlisted in
        // AuthMiddleware like the raster tile proxy.
        api.MapGet("/tiles/{name}/{z:int}/{x:int}/{y:int}.pbf", async (
            HttpContext ctx, string name, int z, int x, int y) =>
        {
            if (!DeviceOk(ctx))
            {
                return Results.StatusCode(403);
            }

            var f = SafePackage(pkgDir, name);
            if (f is null || !File.Exists(f))
            {
                return Results.NotFound();
            }

            byte[]? data = null;
            try
            {
                using var conn = new SqliteConnection($"Data Source={f};Mode=ReadOnly;Cache=Shared");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT tile_data FROM tiles WHERE zoom_level=$z AND tile_column=$x AND tile_row=$y LIMIT 1";
                cmd.Parameters.AddWithValue("$z", z);
                cmd.Parameters.AddWithValue("$x", x);
                cmd.Parameters.AddWithValue("$y", (1 << z) - 1 - y); // XYZ → TMS
                if (cmd.ExecuteScalar() is byte[] bytes && bytes.Length > 0)
                {
                    data = bytes;
                }
            }
            catch
            {
                return Results.StatusCode(500);
            }

            if (data is null)
            {
                return Results.NotFound();
            }

            ctx.Response.ContentType = "application/x-protobuf";
            // MBTiles vector tiles are gzip-compressed by convention — advertise
            // it so the browser inflates before MapLibre parses the protobuf.
            if (data.Length > 2 && data[0] == 0x1f && data[1] == 0x8b)
            {
                ctx.Response.Headers.ContentEncoding = "gzip";
            }

            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            await ctx.Response.Body.WriteAsync(data);
            return Results.Empty;
        });

        // ATAK native vector-streaming descriptor (StreamingTiles schema 4.0.0)
        // for a package. ATAK imports this via
        // tak://com.atakmap.app/import?url=<this>, streams the OpenMapTiles vector
        // tiles above, and renders them — INCLUDING 3D building extrusion from
        // render_height — with its built-in OMT styling. Public so the device can
        // fetch it on import (allowlisted like the tiles). Mirrors map-room's
        // buildAtakVectorDescriptor.
        api.MapGet("/atak/{name}/descriptor.json", (HttpContext ctx, string name, Security.TileTokenService tokens) =>
        {
            if (!DeviceOk(ctx))
            {
                return Results.StatusCode(403);
            }

            var f = SafePackage(pkgDir, name);
            if (f is null || !File.Exists(f))
            {
                return Results.NotFound();
            }

            return Results.Ok(DescriptorObject(name, f, BaseUrl(ctx, options), tokens.Current));
        });
    }

    // The URL ATAK streams the tiles from — it MUST be the public https host, or
    // an off-LAN device can't reach it and the map renders grey. Prefer the
    // explicitly-configured BaseHostname (deterministic). Otherwise: TLS is
    // normally terminated at a reverse proxy, so Kestrel — and often the inner
    // nginx's own $scheme — sees plain http; trust an explicit upstream https,
    // else assume https whenever we're behind a proxy (X-Forwarded-For present).
    // Set FtTak__BaseHostname to remove all guessing.
    private static string BaseUrl(HttpContext ctx, FtTakOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.BaseHostname))
        {
            return $"https://{options.BaseHostname}";
        }

        var host = ctx.Request.Headers["X-Forwarded-Host"].FirstOrDefault() ?? ctx.Request.Host.Value;
        var forwardedProto = ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault();
        var proxied = ctx.Request.Headers.ContainsKey("X-Forwarded-For");
        var proto = string.Equals(forwardedProto, "https", StringComparison.OrdinalIgnoreCase) ? "https"
            : proxied ? "https"
            : ctx.Request.Scheme;
        return $"{proto}://{host}";
    }

    // The ATAK StreamingTiles 4.0.0 descriptor for a vector package — ATAK
    // imports it (via tak://…/import?url=… or bundled in a package) and streams
    // the OpenMapTiles vector tiles, rendering 3D building extrusion from
    // render_height. Bounds fall back to the tile coverage when the MBTiles has
    // no bounds metadata.
    private static object DescriptorObject(string name, string file, string baseUrl, string tileKey)
    {
        var wgs = ReadBounds(file) ?? DeriveBounds(file) ?? [-180.0, -85.0511, 180.0, 85.0511];
        var maxZoom = ReadMaxZoom(file) ?? 14;
        var b = ProjectBounds(wgs); // [minX, minY, maxX, maxY] in EPSG:3857 metres
        // When a tile-access token is set, the device streams tiles with ?key=… —
        // the gate (AuthMiddleware.IsSecuredTileRoute) checks it on every request.
        var key = tileKey.Length > 0 ? $"?key={tileKey}" : "";
        return new
        {
            schema = "4.0.0",
            title = $"FT-TAK — {name}",
            url = $"{baseUrl}/api/mapstudio/tiles/{Uri.EscapeDataString(name)}/{{$z}}/{{$x}}/{{$y}}.pbf{key}",
            attribution = "© OpenStreetMap contributors",
            downloadable = true,
            // Overlay = drawn transparently over the device's imagery base; base =
            // standalone (paints the globe grey outside its coverage). Honors the
            // per-package override set in the UI (ReadOverlayMode), else derives from
            // content (building-only => overlay; a full map => base layer).
            overlay = ResolveOverlay(file),
            srs = "EPSG:3857",
            // Object form (minX/minY/maxX/maxY) — the shape ATAK's StreamingTiles
            // reader (and the reference Map Room descriptor) expects.
            bounds = new { minX = b[0], minY = b[1], maxX = b[2], maxY = b[3] },
            isQuadtree = true,
            numLevels = maxZoom + 1,
            content = "vector",
            mimeType = "application/vnd.mapbox-vector-tile",
            metadata = new { styleSchema = "omt" },
        };
    }

    // Bundle a vector package (the .mbtiles + its StreamingTiles descriptor) into
    // a content-addressed DE26 data package and register it. Mirrors
    // OfflineMapService.PublishPackageAsync.
    private static async Task<DataPackage> PublishVectorPackageAsync(
        string name, string pkgFile, string descriptorJson, FtTakOptions options,
        IAdminStore<DataPackage> packages, ISystemClock clock, CancellationToken ct)
    {
        var safe = Slug(name);
        var dir = Path.Combine(options.DataDir, "datapackages");
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".tmp-{Guid.NewGuid():N}");

        var manifest = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <MissionPackageManifest version="2">
               <Configuration>
                  <Parameter name="uid" value="{Guid.NewGuid()}"/>
                  <Parameter name="name" value="{System.Security.SecurityElement.Escape(name)}"/>
                  <Parameter name="remarks" value="Map Studio 3D buildings (vector tiles)"/>
               </Configuration>
               <Contents>
                  <Content ignore="false" zipEntry="mapstudio/{safe}.mbtiles">
                     <Parameter name="name" value="{System.Security.SecurityElement.Escape(name)}"/>
                     <Parameter name="contentType" value="External Native Data"/>
                  </Content>
                  <Content ignore="false" zipEntry="mapstudio/{safe}.descriptor.json">
                     <Parameter name="name" value="{System.Security.SecurityElement.Escape(name)} descriptor"/>
                  </Content>
               </Contents>
            </MissionPackageManifest>
            """;

        await using (var stream = File.Create(tmp))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            var manifestEntry = zip.CreateEntry("MANIFEST/manifest.xml");
            await using (var writer = manifestEntry.Open())
            {
                await writer.WriteAsync(Encoding.UTF8.GetBytes(manifest), ct);
            }

            // Vector MBTiles is already a sqlite blob — don't recompress it.
            var mbEntry = zip.CreateEntry($"mapstudio/{safe}.mbtiles", CompressionLevel.NoCompression);
            await using (var writer = mbEntry.Open())
            await using (var src = File.OpenRead(pkgFile))
            {
                await src.CopyToAsync(writer, ct);
            }

            var descEntry = zip.CreateEntry($"mapstudio/{safe}.descriptor.json", CompressionLevel.Optimal);
            await using (var writer = descEntry.Open())
            {
                await writer.WriteAsync(Encoding.UTF8.GetBytes(descriptorJson), ct);
            }
        }

        string hash;
        await using (var stream = File.OpenRead(tmp))
        {
            hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
        }

        var finalPath = Path.Combine(dir, hash);
        if (File.Exists(finalPath))
        {
            File.Delete(tmp);
        }
        else
        {
            File.Move(tmp, finalPath);
        }

        var pkg = new DataPackage
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = $"{safe}-3DBuildings.zip",
            Hash = hash,
            SizeBytes = new FileInfo(finalPath).Length,
            MimeType = "application/zip",
            CreatedAt = clock.UtcNow,
        };
        await packages.AddAsync(pkg, ct);
        return pkg;
    }

    // [west, south, east, north] from the package's tile coverage at its highest
    // zoom — the fallback when the MBTiles carries no bounds metadata (so the UI's
    // "Make ATAK map" / area actions aren't stuck disabled).
    private static double[]? DeriveBounds(string file)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Cache=Shared");
            conn.Open();
            using var zc = conn.CreateCommand();
            zc.CommandText = "SELECT MAX(zoom_level) FROM tiles";
            if (zc.ExecuteScalar() is not long zl)
            {
                return null;
            }

            var z = (int)zl;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT MIN(tile_column), MAX(tile_column), MIN(tile_row), MAX(tile_row) FROM tiles WHERE zoom_level=$z";
            cmd.Parameters.AddWithValue("$z", z);
            using var r = cmd.ExecuteReader();
            if (!r.Read() || r.IsDBNull(0))
            {
                return null;
            }

            int minX = r.GetInt32(0), maxX = r.GetInt32(1), minRow = r.GetInt32(2), maxRow = r.GetInt32(3);
            var n = 1 << z;
            // MBTiles rows are TMS; XYZ y = (n-1) - row, so the max row is the north edge.
            int minYxyz = n - 1 - maxRow, maxYxyz = n - 1 - minRow;
            double X(int x) => (double)x / n * 360.0 - 180.0;
            double Y(int y) => Math.Atan(Math.Sinh(Math.PI * (1 - 2.0 * y / n))) * 180.0 / Math.PI;
            return [X(minX), Y(maxYxyz + 1), X(maxX + 1), Y(minYxyz)];
        }
        catch
        {
            return null;
        }
    }

    // True when the package carries ONLY the OpenMapTiles `building` vector layer
    // (the default Map Studio build) — it has no base layers, so in ATAK it must
    // be an overlay, and in the web map it only feeds the 3D Buildings layer.
    private static bool IsBuildingOnly(string file)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Cache=Shared");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM metadata WHERE name='json' LIMIT 1";
            if (cmd.ExecuteScalar() is not string json)
            {
                return false;
            }

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("vector_layers", out var layers) || layers.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var ids = layers.EnumerateArray()
                .Select(l => l.TryGetProperty("id", out var id) ? id.GetString() : null)
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList();
            return ids.Count > 0 && ids.All(id => string.Equals(id, "building", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    // Per-package ATAK base-layer mode, stored in the MBTiles `metadata` table so it
    // travels with the package. "auto" (default/absent) derives from content;
    // "overlay" forces transparent-over-imagery (fixes a partial/full map painting
    // the globe grey); "base" forces a standalone base map.
    private static string ReadOverlayMode(string file)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Cache=Shared");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM metadata WHERE name='fttak_overlay' LIMIT 1";
            var v = cmd.ExecuteScalar() as string;
            return v is "overlay" or "base" ? v : "auto";
        }
        catch
        {
            return "auto";
        }
    }

    // Effective ATAK `overlay` flag: an explicit per-package override wins, else fall
    // back to the content heuristic (building-only => overlay).
    private static bool ResolveOverlay(string file) => ReadOverlayMode(file) switch
    {
        "overlay" => true,
        "base" => false,
        _ => IsBuildingOnly(file),
    };

    // Persist the per-package override into the MBTiles metadata table. Returns false
    // on an invalid mode or a write failure (e.g. a read-only file). DELETE+INSERT so
    // it works whether or not metadata.name has a UNIQUE constraint.
    // Writes the per-set base-layer mode into the MBTiles metadata. Returns null on
    // success, else the failure reason (surfaced to the admin). The caller validates mode.
    private static string? WriteOverlayMode(string file, string mode)
    {
        // ATAK reads the STANDARD mbtiles `type` (overlay|baselayer) to decide whether a
        // bundled/offline map draws over imagery or replaces it; a building-only set has
        // no base, so it must be `overlay` or ATAK paints it grey. Resolve the mode to it.
        var mbType = mode switch
        {
            "overlay" => "overlay",
            "base" => "baselayer",
            _ => IsBuildingOnly(file) ? "overlay" : "baselayer",
        };

        try
        {
            // No shared cache (tile-serving reads use Cache=Shared) + a busy timeout so a
            // concurrent tile read can't fail this metadata write with SQLITE_BUSY.
            using var conn = new SqliteConnection($"Data Source={file};Mode=ReadWrite");
            conn.Open();
            using (var busy = conn.CreateCommand())
            {
                busy.CommandText = "PRAGMA busy_timeout=5000";
                busy.ExecuteNonQuery();
            }

            void Put(string key, string value)
            {
                using var del = conn.CreateCommand();
                del.CommandText = "DELETE FROM metadata WHERE name=$k";
                del.Parameters.AddWithValue("$k", key);
                del.ExecuteNonQuery();
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO metadata(name, value) VALUES($k, $v)";
                ins.Parameters.AddWithValue("$k", key);
                ins.Parameters.AddWithValue("$v", value);
                ins.ExecuteNonQuery();
            }

            Put("type", mbType);
            if (mode is "overlay" or "base")
            {
                Put("fttak_overlay", mode); // explicit override for the stream descriptor
            }
            else
            {
                using var delMode = conn.CreateCommand(); // auto = derive from content
                delMode.CommandText = "DELETE FROM metadata WHERE name='fttak_overlay'";
                delMode.ExecuteNonQuery();
            }

            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    // (tileCount, minZoom, maxZoom) of actual tiles — the "do we have data?" probe.
    // 0/null means the build produced an empty package (nothing to stream/render).
    private static (long Count, int? MinZoom, int? MaxZoom) ReadTileStats(string file)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Cache=Shared");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*), MIN(zoom_level), MAX(zoom_level) FROM tiles";
            using var r = cmd.ExecuteReader();
            if (r.Read() && r.GetInt64(0) > 0)
            {
                return (r.GetInt64(0), r.GetInt32(1), r.GetInt32(2));
            }
        }
        catch
        {
            // empty/locked/old mbtiles — treat as no data
        }

        return (0, null, null);
    }

    // Max zoom present in the package (metadata, else a tiles scan).
    private static int? ReadMaxZoom(string file)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Cache=Shared");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM metadata WHERE name='maxzoom' LIMIT 1";
            if (cmd.ExecuteScalar() is string s && int.TryParse(s, out var z))
            {
                return z;
            }

            using var cmd2 = conn.CreateCommand();
            cmd2.CommandText = "SELECT MAX(zoom_level) FROM tiles";
            if (cmd2.ExecuteScalar() is long mz)
            {
                return (int)mz;
            }
        }
        catch { /* unknown */ }
        return null;
    }

    // WGS84 [w,s,e,n] → EPSG:3857 metres [minX,minY,maxX,maxY] (ATAK descriptor srs).
    private static double[] ProjectBounds(double[] wgs)
    {
        const double R = 6378137.0;
        static double X(double lon) => R * lon * Math.PI / 180.0;
        static double Y(double lat)
        {
            var l = Math.Clamp(lat, -85.05112878, 85.05112878) * Math.PI / 180.0;
            return R * Math.Log(Math.Tan(Math.PI / 4.0 + l / 2.0));
        }

        return [X(wgs[0]), Y(wgs[1]), X(wgs[2]), Y(wgs[3])];
    }

    // Read the [west, south, east, north] bounds from an MBTiles' metadata table.
    private static double[]? ReadBounds(string file)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Cache=Shared");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM metadata WHERE name='bounds' LIMIT 1";
            if (cmd.ExecuteScalar() is string s)
            {
                var parts = s.Split(',');
                if (parts.Length == 4)
                {
                    var b = new double[4];
                    var ok = true;
                    for (var i = 0; i < 4; i++)
                    {
                        ok &= double.TryParse(parts[i], System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out b[i]);
                    }
                    if (ok) return b;
                }
            }
        }
        catch { /* missing/locked/old mbtiles — bounds unknown */ }
        return null;
    }

    // One tile that exists in the package, as XYZ {z,x,y}. Prefers the HIGHEST
    // zoom (where building-only packages actually carry data); converts the
    // stored TMS row to XYZ. Null for an empty/locked package.
    private static object? ReadSampleTile(string file)
    {
        try
        {
            using var conn = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Cache=Shared");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT zoom_level, tile_column, tile_row FROM tiles ORDER BY zoom_level DESC LIMIT 1";
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                var z = r.GetInt32(0);
                var x = r.GetInt32(1);
                var tmsRow = r.GetInt32(2);
                return new { z, x, y = (1 << z) - 1 - tmsRow };
            }
        }
        catch { /* empty/locked/old mbtiles — no sample */ }
        return null;
    }

    private static List<object> ReadJobs(string jobsDir)
    {
        var jobs = new List<object>();
        if (!Directory.Exists(jobsDir))
        {
            return jobs;
        }

        // A job is a <id>.status file; the .json may have been renamed to
        // .processing while the sidecar runs, so key off the status file.
        foreach (var statusFile in Directory.EnumerateFiles(jobsDir, "*.status"))
        {
            var id = Path.GetFileNameWithoutExtension(statusFile);
            string? state = null, detail = null, at = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(statusFile));
                state = doc.RootElement.TryGetProperty("state", out var s) ? s.GetString() : null;
                detail = doc.RootElement.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                at = doc.RootElement.TryGetProperty("at", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            }
            catch { /* mid-write — skip this tick */ }

            string? name = null, area = null, bounds = null, format = null;
            var jobFile = new[] { Path.Combine(jobsDir, id + ".json"), Path.Combine(jobsDir, id + ".json.processing") }
                .FirstOrDefault(File.Exists);
            if (jobFile is not null)
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(jobFile));
                    name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
                    area = doc.RootElement.TryGetProperty("area", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
                    bounds = doc.RootElement.TryGetProperty("bounds", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
                    format = doc.RootElement.TryGetProperty("format", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                }
                catch { /* skip */ }
            }

            // "vector" (OpenMapTiles tiles) vs "3dbuildings" (glTF extrusion) — the
            // two build pipelines share this one job queue, so the UI needs this to
            // tell them apart at a glance instead of guessing from the name.
            jobs.Add(new { id, name = name ?? id, state = state ?? "unknown", detail, at, area, bounds, format = format ?? "vector" });
        }

        return jobs;
    }

    private static string Slug(string s) =>
        new string(s.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray())
            .Trim('-') is { Length: > 0 } slug ? slug : "map";

    private static string? SafePackage(string pkgDir, string name)
    {
        var slug = Path.GetFileName(name); // strip any path parts
        if (slug.Length == 0 || slug.Contains(".."))
        {
            return null;
        }

        return Path.Combine(pkgDir, slug + ".mbtiles");
    }

    private static string? SafePackage3d(string pkg3dDir, string name)
    {
        var slug = Path.GetFileName(name); // strip any path parts
        if (slug.Length == 0 || slug.Contains("..") || slug.Contains('/') || slug.Contains('\\'))
        {
            return null;
        }

        return Path.Combine(pkg3dDir, slug + ".zip");
    }
}

/// <summary>A Map Studio build request: a Geofabrik region OR a bounds box.
/// <paramref name="Full"/> = build the whole OpenMapTiles map (standalone, paints
/// the globe in ATAK) rather than the default 3D-buildings-only overlay.
/// <paramref name="Format"/> = "vector" (OpenMapTiles .mbtiles) or "3dbuildings"
/// (glTF/3D-Tiles extrusion); defaults to "vector".</summary>
public sealed record MapBuildRequest(
    string Name, string? Area, string? Bounds, int? MinZoom, int? MaxZoom, bool? Full = null, string? Format = null,
    string? OverlayMode = null);

/// <summary>Attach a published vector/buildings package to a mission by name or id.</summary>
public sealed record AttachMapPackageRequest(string? Mission);

/// <summary>Set a package's ATAK base-layer mode: "auto", "overlay", or "base".</summary>
public sealed record SetOverlayRequest(string? Mode);
