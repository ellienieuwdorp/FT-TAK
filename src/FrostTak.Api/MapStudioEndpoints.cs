using System.Text.Json;
using FrostTak.Api.Events;
using FrostTak.Application.Options;
using FrostTak.Domain.Identity;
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

        static bool IsAdmin(HttpContext ctx) => ctx.Items["AuthToken"] is AuthToken { Role: "administrator" };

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
            foreach (var ext in new[] { ".json", ".json.processing", ".status", ".log" })
            {
                var f = Path.Combine(jobsDir, safe + ext);
                if (File.Exists(f))
                {
                    try { File.Delete(f); } catch { /* best effort */ }
                }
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
                .Select(f => new
                {
                    name = Path.GetFileNameWithoutExtension(f.Name),
                    sizeBytes = f.Length,
                    builtAt = new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero),
                    // [west, south, east, north] from MBTiles metadata — lets the
                    // operator map auto-select the package(s) covering the view.
                    bounds = ReadBounds(f.FullName),
                    // One tile that actually exists (XYZ): building-only packages
                    // have NO low-zoom tiles, so the UI "tiles" probe must not
                    // hardcode 0/0/0 (that 404s for anything bigger than a city).
                    sample = ReadSampleTile(f.FullName),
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

        // Serve vector tiles from a package — XYZ request, TMS row in MBTiles.
        // Public map data (map/ATAK fetch without a bearer); allowlisted in
        // AuthMiddleware like the raster tile proxy.
        api.MapGet("/tiles/{name}/{z:int}/{x:int}/{y:int}.pbf", async (
            HttpContext ctx, string name, int z, int x, int y) =>
        {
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
        api.MapGet("/atak/{name}/descriptor.json", (HttpContext ctx, string name) =>
        {
            var f = SafePackage(pkgDir, name);
            if (f is null || !File.Exists(f))
            {
                return Results.NotFound();
            }

            var wgs = ReadBounds(f) ?? [-180.0, -85.0511, 180.0, 85.0511];
            var maxZoom = ReadMaxZoom(f) ?? 14;
            // ATAK fetches the tiles over the PUBLIC https host. Prefer the
            // configured BaseHostname (nginx terminates TLS and forwards plain
            // http to Kestrel, so ctx.Request.Scheme is "http" here); fall back to
            // X-Forwarded-Proto, then the raw request (dev/scratch).
            var proto = ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? ctx.Request.Scheme;
            var baseUrl = !string.IsNullOrWhiteSpace(options.BaseHostname)
                ? $"https://{options.BaseHostname}"
                : $"{proto}://{ctx.Request.Host}";
            return Results.Ok(new
            {
                schema = "4.0.0",
                title = $"FT-TAK — {name}",
                url = $"{baseUrl}/api/mapstudio/tiles/{Uri.EscapeDataString(name)}/{{$z}}/{{$x}}/{{$y}}.pbf",
                attribution = "© OpenStreetMap contributors",
                downloadable = true,
                overlay = false,
                srs = "EPSG:3857",
                bounds = ProjectBounds(wgs),
                isQuadtree = true,
                numLevels = maxZoom + 1,
                content = "vector",
                mimeType = "application/vnd.mapbox-vector-tile",
                metadata = new { styleSchema = "omt" },
            });
        });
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

            string? name = null, area = null, bounds = null;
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
                }
                catch { /* skip */ }
            }

            jobs.Add(new { id, name = name ?? id, state = state ?? "unknown", detail, at, area, bounds });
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
}

/// <summary>A Map Studio build request: a Geofabrik region OR a bounds box.</summary>
public sealed record MapBuildRequest(string Name, string? Area, string? Bounds, int? MinZoom, int? MaxZoom);
