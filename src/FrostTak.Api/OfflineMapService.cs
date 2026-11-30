using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using FrostTak.Api.Events;
using FrostTak.Api.Import;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Messaging;
using FrostTak.Application.Options;
using FrostTak.Application.Ports;
using FrostTak.Domain.DataPackages;
using FrostTak.Domain.Missions;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// One offline-map download: a bounding box + zoom range pulled tile-by-tile
/// from a map source into an MBTiles file under <c>{DataDir}/offline-maps</c>.
/// </summary>
public sealed class OfflineMapJob
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>Tile-proxy source key (alias or stored map-source id).</summary>
    public string Source { get; set; } = "";
    public string SourceLabel { get; set; } = "";
    public string ContentType { get; set; } = "image/png";

    public int MinZoom { get; set; }
    public int MaxZoom { get; set; }
    public double MinLat { get; set; }
    public double MinLon { get; set; }
    public double MaxLat { get; set; }
    public double MaxLon { get; set; }

    /// <summary>queued | running | done | failed | canceled.</summary>
    public string Status { get; set; } = "queued";
    public long TilesTotal { get; set; }
    public long TilesDone { get; set; }
    public long TilesFailed { get; set; }
    public long SizeBytes { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Set once the job was published as a data package.</summary>
    public string? PackageId { get; set; }

    /// <summary>Who queued it — actor for the audit trail and the mission author on auto-attach.</summary>
    public string? CreatedBy { get; set; }

    /// <summary>Publish a data package automatically once the download finishes.</summary>
    public bool AutoPackage { get; set; }

    /// <summary>Mission (name or id) to attach the package to on completion; implies <see cref="AutoPackage"/>.</summary>
    public string? AutoMission { get; set; }

    /// <summary>Mission the package was last attached to (for UI feedback).</summary>
    public string? MissionName { get; set; }

    // ---- composer (multi-layer build) -------------------------------------

    /// <summary>
    /// The layers this build bundles into one combined ATAK data package —
    /// base tiles, DTED elevation, 3D-building vector tiles, and image overlays,
    /// all over the one bounding box. A map created the old (tiles-only) way is
    /// migrated to a single synthesized <c>tiles</c> ingredient on load, so the
    /// list renders uniformly.
    /// </summary>
    public List<OfflineMapIngredient> Ingredients { get; set; } = [];

    /// <summary>Chips summary of what the package contains, computed when the
    /// build finishes, e.g. "Tiles z10–14 · DTED2 · Buildings · 2 overlays".</summary>
    public string? ContentLabel { get; set; }

    /// <summary>RBAC groups the combined data package is scoped to (empty = all).</summary>
    public List<string> Groups { get; set; } = [];

    /// <summary>none | package | mission — what to do with the combined package when the build finishes.</summary>
    public string Delivery { get; set; } = "none";

    /// <summary>What the worker is on while building a multi-layer package
    /// (e.g. "tiles", "DTED 3/8", "buildings", "overlays", "packaging").</summary>
    public string? Stage { get; set; }
}

/// <summary>
/// One layer folded into an offline-map build. The parent build runs each
/// ingredient over the shared bounding box and bundles every produced artifact
/// into a single combined data package.
/// </summary>
public sealed class OfflineMapIngredient
{
    /// <summary>tiles | dted | buildings | overlay.</summary>
    public string Type { get; set; } = "";

    /// <summary>Human label for the UI chip — "OSM z10–14", "DTED2", the package
    /// or overlay name.</summary>
    public string Label { get; set; } = "";

    // tiles
    public string? Source { get; set; }
    public string? SourceLabel { get; set; }
    public int? MinZoom { get; set; }
    public int? MaxZoom { get; set; }

    // dted
    public int? Level { get; set; }

    /// <summary>Buildings: the Map Studio vector package name. Overlay: the
    /// <see cref="ImageOverlay"/> id.</summary>
    public string? Ref { get; set; }

    /// <summary>pending | running | done | failed | skipped.</summary>
    public string Status { get; set; } = "pending";
    public long SizeBytes { get; set; }
    public string? Error { get; set; }
}

/// <summary>A composer build: one bounding box + the set of layers to bundle,
/// the RBAC scope, and what to do with the finished combined package.</summary>
public sealed record OfflineComposeSpec(
    string Name,
    double MinLat, double MinLon, double MaxLat, double MaxLon,
    IReadOnlyList<OfflineMapIngredient> Ingredients,
    IReadOnlyList<string> Groups,
    string Delivery,
    string? Mission);

/// <summary>
/// Downloads map areas for disconnected operation — the TAK way. Tiles are
/// fetched once (politely: 4-way parallelism, identifying User-Agent, the
/// server's web tile cache is consulted first and primed on the way through,
/// so the web map works offline too) and written to a standard MBTiles file.
/// That file imports straight into ATAK/iTAK, and can be wrapped into a
/// DE26-style data package (<c>imagery/*.mbtiles</c>, contentType
/// "External Native Data") so devices receive it over the normal package sync.
/// One job runs at a time; progress is persisted so the queue survives a
/// restart (an interrupted job re-runs, cheap thanks to the primed cache).
/// </summary>
public sealed class OfflineMapService(
    FtTakOptions options, ISystemClock clock, ILogger<OfflineMapService> logger,
    IAdminStore<DataPackage> packageStore, IAdminStore<Mission> missionStore,
    MissionDataService missionData, ICotBroker cotBroker, ICotStore cotStore, AuditLog audit,
    ElevationService elevation)
    : BackgroundService
{
    /// <summary>Refuse jobs bigger than this many tiles — keeps a fat-fingered
    /// zoom-19 country download from hammering a free provider.</summary>
    public const long MaxTilesPerJob = 250_000;

    private const double ApproxTileKb = 15;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    private readonly JsonFileRepository<OfflineMapJob> _jobs =
        new(Path.Combine(options.DataDir, "offline-maps", "jobs.json"));

    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly Dictionary<string, CancellationTokenSource> _cancels = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<OfflineMapJob> List() =>
        _jobs.List().OrderByDescending(j => j.CreatedAt).ToList();

    public OfflineMapJob? Get(string id) => _jobs.List().FirstOrDefault(j => j.Id == id);

    public string FilePath(OfflineMapJob job) =>
        Path.Combine(options.DataDir, "offline-maps", job.Id + ".mbtiles");

    public static (long Tiles, double ApproxMb) Estimate(
        int minZoom, int maxZoom, double minLat, double minLon, double maxLat, double maxLon)
    {
        long tiles = 0;
        for (var z = minZoom; z <= maxZoom; z++)
        {
            var (minX, maxX, minY, maxY) = TileRange(z, minLat, minLon, maxLat, maxLon);
            tiles += (long)(maxX - minX + 1) * (maxY - minY + 1);
        }

        return (tiles, tiles * ApproxTileKb / 1024);
    }

    /// <summary>Legacy tiles-only create — a thin shim over <see cref="EnqueueComposite"/>
    /// with a single base-tiles ingredient, so the old endpoint and the Map Studio
    /// prefill keep working unchanged.</summary>
    public OfflineMapJob Enqueue(string name, string source, string sourceLabel, string contentType,
        int minZoom, int maxZoom, double minLat, double minLon, double maxLat, double maxLon,
        string? createdBy = null, bool autoPackage = false, string? autoMission = null)
    {
        var mission = string.IsNullOrWhiteSpace(autoMission) ? null : autoMission.Trim();
        var delivery = mission is not null ? "mission" : autoPackage ? "package" : "none";
        var tiles = new OfflineMapIngredient
        {
            Type = "tiles",
            Label = $"{sourceLabel} z{minZoom}–{maxZoom}",
            Source = source,
            SourceLabel = sourceLabel,
            MinZoom = minZoom,
            MaxZoom = maxZoom,
        };
        return EnqueueComposite(new OfflineComposeSpec(
            name, minLat, minLon, maxLat, maxLon, [tiles], [], delivery, mission), createdBy);
    }

    /// <summary>
    /// Queues a multi-layer build: the one bounding box plus a set of ingredients
    /// (base tiles, DTED, 3D-building package, image overlays). The worker runs
    /// each over the shared box and bundles every produced artifact into one
    /// combined ATAK data package. The tiles ingredient (if any) mirrors into the
    /// legacy single-source fields so the web layer, <c>.mbtiles</c> download and
    /// <c>/layers</c> keep working.
    /// </summary>
    public OfflineMapJob EnqueueComposite(OfflineComposeSpec spec, string? createdBy)
    {
        var tiles = spec.Ingredients.FirstOrDefault(i => i.Type == "tiles");
        var mission = string.IsNullOrWhiteSpace(spec.Mission) ? null : spec.Mission.Trim();

        var contentType = "image/png";
        if (tiles?.Source is { Length: > 0 } src)
        {
            TileProxyEndpoints.TryResolveSource(src, options, out _, out contentType, out _);
        }

        var tileCount = tiles is not null
            ? Estimate(tiles.MinZoom ?? 0, tiles.MaxZoom ?? 0, spec.MinLat, spec.MinLon, spec.MaxLat, spec.MaxLon).Tiles
            : 0;

        var job = new OfflineMapJob
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = spec.Name,
            Source = tiles?.Source ?? "",
            SourceLabel = tiles?.SourceLabel ?? "",
            ContentType = contentType,
            MinZoom = tiles?.MinZoom ?? 0,
            MaxZoom = tiles?.MaxZoom ?? 0,
            MinLat = spec.MinLat,
            MinLon = spec.MinLon,
            MaxLat = spec.MaxLat,
            MaxLon = spec.MaxLon,
            TilesTotal = tileCount,
            Ingredients = spec.Ingredients.ToList(),
            Groups = spec.Groups.ToList(),
            Delivery = spec.Delivery,
            CreatedAt = clock.UtcNow,
            CreatedBy = createdBy,
            // Attaching to a mission needs a package, so a mission choice implies one.
            AutoPackage = spec.Delivery is "package" or "mission",
            AutoMission = spec.Delivery == "mission" ? mission : null,
        };
        _jobs.Add(job);
        _queue.Writer.TryWrite(job.Id);
        return job;
    }

    public bool Cancel(string id)
    {
        lock (_gate)
        {
            if (_cancels.TryGetValue(id, out var cts))
            {
                cts.Cancel();
            }
        }

        return _jobs.Update(j => j.Id == id && j.Status is "queued" or "running", j =>
        {
            j.Status = "canceled";
            return j;
        });
    }

    public bool Delete(string id)
    {
        var job = Get(id);
        if (job is null)
        {
            return false;
        }

        Cancel(id);
        try
        {
            File.Delete(FilePath(job));
        }
        catch (IOException)
        {
            // still being written by a cancelling worker — the file is orphaned
            // at worst and tiny relative to the cache; log and move on.
            logger.LogWarning("Could not delete offline map file for {Id} (in use)", id);
        }

        return _jobs.Remove(j => j.Id == id);
    }

    /// <summary>
    /// Registers an uploaded MBTiles file as a finished offline map: validated,
    /// metadata read (name/format/bounds/zooms, with fallbacks computed from
    /// the tiles themselves), then stored alongside downloaded areas so it can
    /// be served as a web layer, re-downloaded, and published as a package.
    /// </summary>
    public async Task<OfflineMapJob> ImportUploadAsync(Stream content, string? name, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var dir = Path.Combine(options.DataDir, "offline-maps");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, id + ".mbtiles");
        await using (var file = File.Create(path))
        {
            await content.CopyToAsync(file, ct);
        }

        try
        {
            await using var db = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            await db.OpenAsync(ct);

            var meta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var metaCmd = db.CreateCommand();
                metaCmd.CommandText = "SELECT name, value FROM metadata";
                await using var metaReader = await metaCmd.ExecuteReaderAsync(ct);
                while (await metaReader.ReadAsync(ct))
                {
                    meta[metaReader.GetString(0)] = metaReader.IsDBNull(1) ? "" : metaReader.GetString(1);
                }
            }
            catch (SqliteException)
            {
                // metadata table is optional in the wild
            }

            var statsCmd = db.CreateCommand();
            statsCmd.CommandText = "SELECT COUNT(*), MIN(zoom_level), MAX(zoom_level) FROM tiles";
            await using var stats = await statsCmd.ExecuteReaderAsync(ct);
            if (!await stats.ReadAsync(ct) || stats.GetInt64(0) == 0)
            {
                throw new InvalidOperationException("the file contains no tiles");
            }

            var tiles = stats.GetInt64(0);
            var minZoom = stats.GetInt32(1);
            var maxZoom = stats.GetInt32(2);

            var bounds = new[] { -180.0, -85.0511, 180.0, 85.0511 };
            if (meta.TryGetValue("bounds", out var boundsText))
            {
                var parts = boundsText.Split(',');
                if (parts.Length == 4 && parts.All(p =>
                        double.TryParse(p, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out _)))
                {
                    bounds = parts.Select(p => double.Parse(p, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                }
            }

            var format = meta.TryGetValue("format", out var f) ? f.ToLowerInvariant() : "png";
            var job = new OfflineMapJob
            {
                Id = id,
                Name = string.IsNullOrWhiteSpace(name)
                    ? meta.TryGetValue("name", out var metaName) && !string.IsNullOrWhiteSpace(metaName) ? metaName : "Uploaded map"
                    : name.Trim(),
                Source = "upload",
                SourceLabel = "Uploaded MBTiles",
                ContentType = format is "jpg" or "jpeg" ? "image/jpeg" : "image/png",
                MinZoom = minZoom,
                MaxZoom = maxZoom,
                MinLon = bounds[0],
                MinLat = bounds[1],
                MaxLon = bounds[2],
                MaxLat = bounds[3],
                Status = "done",
                TilesTotal = tiles,
                TilesDone = tiles,
                SizeBytes = new FileInfo(path).Length,
                CreatedAt = clock.UtcNow,
                CompletedAt = clock.UtcNow,
            };
            _jobs.Add(job);
            return job;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    /// <summary>
    /// One tile for the web layer, addressed in XYZ (storage is TMS). Read-only,
    /// unpooled connections so a Delete never fights a lingering handle.
    /// </summary>
    public async Task<byte[]?> ReadTileAsync(OfflineMapJob job, int z, int x, int y, CancellationToken ct)
    {
        var path = FilePath(job);
        if (!File.Exists(path) || z < 0 || z > 30)
        {
            return null;
        }

        await using var db = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        await db.OpenAsync(ct);
        var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT tile_data FROM tiles WHERE zoom_level = $z AND tile_column = $x AND tile_row = $y LIMIT 1";
        cmd.Parameters.AddWithValue("$z", z);
        cmd.Parameters.AddWithValue("$x", x);
        cmd.Parameters.AddWithValue("$y", (1 << z) - 1 - y);
        return await cmd.ExecuteScalarAsync(ct) as byte[];
    }

    /// <summary>
    /// Wraps the finished MBTiles into a mission data package (the same shape
    /// ATAK itself exports: MANIFEST/manifest.xml + imagery/{name}.mbtiles with
    /// contentType "External Native Data") and registers it in the data-package
    /// store, so EUDs pull it through the normal package sync.
    /// </summary>
    /// <summary>One file destined for the combined data package: either copied
    /// from <paramref name="SourcePath"/> or written from an in-memory
    /// <paramref name="Payload"/> (built overlay KMZ, descriptor).</summary>
    private sealed record PackageContent(
        string ZipEntry, string DisplayName, string? ContentType,
        CompressionLevel Compression, string? SourcePath, byte[]? Payload);

    /// <summary>
    /// Bundles every finished ingredient of a build — base tiles, DTED tiles,
    /// a 3D-building vector package, image-overlay KMZs — into ONE mission data
    /// package (MANIFEST/manifest.xml + one <c>&lt;Content&gt;</c> per artifact)
    /// and registers it (RBAC-scoped to the build's groups) so EUDs pull the
    /// whole area in a single sync. A tiles-only build yields exactly the old
    /// single <c>imagery/*.mbtiles</c> package, so the legacy path is unchanged.
    /// </summary>
    public async Task<DataPackage> PublishPackageAsync(
        OfflineMapJob job, IAdminStore<DataPackage> packages, CancellationToken ct)
    {
        var safe = Safe(job.Name, "offline-map");
        var contents = await ResolveContentsAsync(job, ct);
        if (contents.Count == 0)
        {
            throw new InvalidOperationException("nothing to package — no finished layers for this build");
        }

        var dir = Path.Combine(options.DataDir, "datapackages");
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".tmp-{Guid.NewGuid():N}");

        var label = string.IsNullOrWhiteSpace(job.ContentLabel) ? ComputeContentLabel(job) : job.ContentLabel!;
        var manifest = new StringBuilder($"""
            <?xml version="1.0" encoding="UTF-8"?>
            <MissionPackageManifest version="2">
               <Configuration>
                  <Parameter name="uid" value="{Guid.NewGuid()}"/>
                  <Parameter name="name" value="{System.Security.SecurityElement.Escape(job.Name)}"/>
                  <Parameter name="remarks" value="{System.Security.SecurityElement.Escape(label)}"/>
               </Configuration>
               <Contents>
            """);
        foreach (var c in contents)
        {
            manifest.Append($"""

                      <Content ignore="false" zipEntry="{System.Security.SecurityElement.Escape(c.ZipEntry)}">
                         <Parameter name="name" value="{System.Security.SecurityElement.Escape(c.DisplayName)}"/>
                """);
            if (c.ContentType is { Length: > 0 })
            {
                manifest.Append($"""

                         <Parameter name="contentType" value="{System.Security.SecurityElement.Escape(c.ContentType)}"/>
                """);
            }

            manifest.Append("""

                      </Content>
                """);
        }

        manifest.Append("""

               </Contents>
            </MissionPackageManifest>
            """);

        await using (var stream = File.Create(tmp))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("MANIFEST/manifest.xml");
            await using (var writer = entry.Open())
            {
                await writer.WriteAsync(Encoding.UTF8.GetBytes(manifest.ToString()), ct);
            }

            foreach (var c in contents)
            {
                var zipEntry = zip.CreateEntry(c.ZipEntry, c.Compression);
                await using var dst = zipEntry.Open();
                if (c.Payload is not null)
                {
                    await dst.WriteAsync(c.Payload, ct);
                }
                else
                {
                    await using var src = File.OpenRead(c.SourcePath!);
                    await src.CopyToAsync(dst, ct);
                }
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
            Name = $"{safe}-OfflineMap.zip",
            Hash = hash,
            SizeBytes = new FileInfo(finalPath).Length,
            MimeType = "application/zip",
            Groups = job.Groups.ToList(),
            CreatedAt = clock.UtcNow,
        };
        await packages.AddAsync(pkg, ct);

        _jobs.Update(j => j.Id == job.Id, j =>
        {
            j.PackageId = pkg.Id;
            return j;
        });

        return pkg;
    }

    /// <summary>
    /// The files that go into a build's combined package, one per finished
    /// ingredient. DTED is re-resolved cache-first (the worker already produced
    /// it, so this is disk reads); buildings pull the Map Studio vector package;
    /// overlays are rebuilt as KMZ GroundOverlays. Falls back to the legacy
    /// single-tiles layer when a job predates ingredients.
    /// </summary>
    private async Task<List<PackageContent>> ResolveContentsAsync(OfflineMapJob job, CancellationToken ct)
    {
        var ingredients = job.Ingredients.Count > 0
            ? job.Ingredients.Where(i => i.Status == "done").ToList()
            : [LegacyTilesIngredient(job)];
        var safe = Safe(job.Name, "offline-map");
        var contents = new List<PackageContent>();

        foreach (var ing in ingredients)
        {
            switch (ing.Type)
            {
                case "tiles":
                    var mb = FilePath(job);
                    if (File.Exists(mb))
                    {
                        // Tile images are already compressed — don't recompress 100s of MB.
                        contents.Add(new($"imagery/{safe}.mbtiles", job.Name, "External Native Data",
                            CompressionLevel.NoCompression, mb, null));
                    }

                    break;

                case "dted":
                    var dted = await elevation.ProduceDtedAsync(
                        job.MinLat, job.MinLon, job.MaxLat, job.MaxLon, ing.Level ?? 0, null, null, ct);
                    foreach (var (entry, path) in dted)
                    {
                        contents.Add(new(entry, Path.GetFileName(entry), null, CompressionLevel.Optimal, path, null));
                    }

                    break;

                case "buildings":
                    var pkgZip = BuildingPackagePath(ing.Ref);
                    var kml = pkgZip is not null && File.Exists(pkgZip) ? ExtractBuildingsOverlayKml(pkgZip) : null;
                    if (kml is not null)
                    {
                        // No explicit contentType: the same treatment as an image-overlay
                        // KMZ below, so ATAK's standard extension-based KML import applies
                        // (a genuine overlay) instead of "External Native Data" (a
                        // competing native Map Source — the bug this replaced).
                        contents.Add(new($"overlays/{Safe(ing.Ref ?? "3d-buildings", "overlay")}.kml",
                            ing.Ref ?? "3D buildings", null, CompressionLevel.NoCompression, null, kml));
                    }

                    break;

                case "overlay":
                    var ov = ImageOverlayEndpoints.Repository(options).List().FirstOrDefault(o => o.Id == ing.Ref);
                    if (ov is not null)
                    {
                        var kmz = await BuildOverlayKmzAsync(ov, ct);
                        if (kmz is not null)
                        {
                            contents.Add(new($"overlays/{Safe(ov.Name, "overlay")}.kmz", ov.Name, null,
                                CompressionLevel.NoCompression, null, kmz));
                        }
                    }

                    break;
            }
        }

        return contents;
    }

    /// <summary>
    /// A KMZ GroundOverlay (doc.kml + the image) for an imported image overlay —
    /// the same shape ATAK imports back. Uses <c>gx:LatLonQuad</c> when the
    /// overlay has explicit corners (GRG), else a rotated LatLonBox; opacity maps
    /// to the overlay's KML colour alpha. Null when the image file is gone.
    /// </summary>
    private async Task<byte[]?> BuildOverlayKmzAsync(ImageOverlay ov, CancellationToken ct)
    {
        var imgPath = Path.Combine(ImageOverlayEndpoints.ImageDir(options), ov.ImageFile);
        if (!File.Exists(imgPath))
        {
            return null;
        }

        var imgName = Path.GetFileName(ov.ImageFile);
        var doc = OverlayKmlDoc(ov, $"files/{imgName}");

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var kml = zip.CreateEntry("doc.kml");
            await using (var w = kml.Open())
            {
                await w.WriteAsync(Encoding.UTF8.GetBytes(doc), ct);
            }

            var img = zip.CreateEntry($"files/{imgName}", CompressionLevel.NoCompression);
            await using var dst = img.Open();
            await using var src = File.OpenRead(imgPath);
            await src.CopyToAsync(dst, ct);
        }

        return ms.ToArray();
    }

    /// <summary>
    /// The doc.kml for an image overlay's GroundOverlay: <c>gx:LatLonQuad</c> when
    /// the overlay has explicit corners (GRG; stored TL·TR·BR·BL, emitted
    /// counter-clockwise from lower-left as lon,lat), else a rotated
    /// <c>LatLonBox</c>. Opacity maps to the KML colour alpha (aabbggrr).
    /// <paramref name="imageHref"/> is the href the KMZ uses for the image.
    /// </summary>
    public static string OverlayKmlDoc(ImageOverlay ov, string imageHref)
    {
        string geom;
        if (ov.Quad is { Count: 4 } q)
        {
            string C(double[] p) => $"{Inv(p[1])},{Inv(p[0])}";
            geom = $"<gx:LatLonQuad><coordinates>{C(q[3])} {C(q[2])} {C(q[1])} {C(q[0])}</coordinates></gx:LatLonQuad>";
        }
        else
        {
            geom = $"<LatLonBox><north>{Inv(ov.North)}</north><south>{Inv(ov.South)}</south>" +
                   $"<east>{Inv(ov.East)}</east><west>{Inv(ov.West)}</west><rotation>{Inv(ov.RotationDeg)}</rotation></LatLonBox>";
        }

        var alpha = ((int)Math.Round(Math.Clamp(ov.OpacityPct, 0, 100) / 100.0 * 255)).ToString("x2");
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <kml xmlns="http://www.opengis.net/kml/2.2" xmlns:gx="http://www.google.com/kml/ext/2.2">
              <GroundOverlay>
                <name>{System.Security.SecurityElement.Escape(ov.Name)}</name>
                <color>{alpha}ffffff</color>
                <Icon><href>{System.Security.SecurityElement.Escape(imageHref)}</href></Icon>
                {geom}
              </GroundOverlay>
            </kml>
            """;
    }

    /// <summary>Chips summary of the finished layers, for the admin list and the
    /// package manifest remarks, e.g. "Tiles z10–14 · DTED2 · Buildings · 2 overlays".</summary>
    public static string ComputeContentLabel(OfflineMapJob job)
    {
        var done = job.Ingredients.Count > 0
            ? job.Ingredients.Where(i => i.Status == "done").ToList()
            : [LegacyTilesIngredient(job)];
        var parts = new List<string>();
        if (done.FirstOrDefault(i => i.Type == "tiles") is { } t)
        {
            parts.Add($"Tiles z{t.MinZoom}–{t.MaxZoom}");
        }

        if (done.FirstOrDefault(i => i.Type == "dted") is { } d)
        {
            parts.Add($"DTED{d.Level}");
        }

        if (done.Any(i => i.Type == "buildings"))
        {
            parts.Add("Buildings");
        }

        var overlays = done.Count(i => i.Type == "overlay");
        if (overlays == 1)
        {
            parts.Add("1 overlay");
        }
        else if (overlays > 1)
        {
            parts.Add($"{overlays} overlays");
        }

        return parts.Count > 0 ? string.Join(" · ", parts) : "Empty";
    }

    /// <summary>The synthesized tiles ingredient standing in for a map created the
    /// old (single-source) way, so legacy jobs render and re-package uniformly.</summary>
    private static OfflineMapIngredient LegacyTilesIngredient(OfflineMapJob job) => new()
    {
        Type = "tiles",
        Label = $"{job.SourceLabel} z{job.MinZoom}–{job.MaxZoom}",
        Source = job.Source,
        SourceLabel = job.SourceLabel,
        MinZoom = job.MinZoom,
        MaxZoom = job.MaxZoom,
        Status = job.Status == "done" ? "done" : "pending",
        SizeBytes = job.SizeBytes,
    };

    private static string Safe(string name, string fallback)
    {
        var safe = string.Concat(name.Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');
        return safe.Length == 0 ? fallback : safe;
    }

    private static string Inv(IFormattable value) =>
        value.ToString(null, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Path to a Map Studio 3D-buildings package's zip by name
    /// (traversal-guarded) — the <c>format:3dbuildings</c> build, not the
    /// plain vector-tiles package of the same name.</summary>
    private string? BuildingPackagePath(string? name)
    {
        var slug = Path.GetFileName(name ?? "");
        if (slug.Length == 0 || slug.Contains(".."))
        {
            return null;
        }

        return Path.Combine(options.DataDir, "mapbuilder", "packages3d", slug + ".zip");
    }

    /// <summary>
    /// The extruded-footprint KML overlay (buildings3d.py's <c>overlay/*.kml</c>)
    /// inside a Map Studio 3D-buildings package zip. Bundling THIS — not the
    /// package's raw vector/mbtiles data — is what makes ATAK import 3D
    /// buildings as a genuine ground overlay that layers on top of whatever base
    /// map is active, instead of landing as a second, competing native Map
    /// Source (indistinguishable from the base imagery, so only one could ever
    /// be shown at a time). Null when the zip or its KML entry is missing.
    /// </summary>
    public static byte[]? ExtractBuildingsOverlayKml(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var entry = zip.Entries.FirstOrDefault(e =>
            e.FullName.StartsWith("overlay/", StringComparison.OrdinalIgnoreCase)
            && e.FullName.EndsWith(".kml", StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return null;
        }

        using var es = entry.Open();
        using var ms = new MemoryStream();
        es.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// Returns the job's data package, publishing one first if it was never
    /// packaged (or the package has since been deleted). Lets "add to mission"
    /// and auto-delivery work in one step — no separate Publish click.
    /// </summary>
    public async Task<DataPackage> EnsurePackageAsync(OfflineMapJob job, CancellationToken ct)
    {
        if (job.PackageId is { Length: > 0 } id)
        {
            var existing = await packageStore.GetAsync(id, ct);
            if (existing is not null)
            {
                return existing;
            }
        }

        return await PublishPackageAsync(job, packageStore, ct);
    }

    /// <summary>
    /// Publishes the map as a data package if needed, then records an ADD_CONTENT
    /// change on the named mission and pushes the mission-change CoT so subscribed
    /// EUDs pull it over sync (no blob copy — sync resolves the package hash).
    /// Returns the mission name, or null if no mission matches.
    /// </summary>
    public async Task<string?> AttachToMissionAsync(
        OfflineMapJob job, string missionNameOrId, string actor, CancellationToken ct)
    {
        var wanted = (missionNameOrId ?? "").Trim();
        if (wanted.Length == 0)
        {
            return null;
        }

        var mission = (await missionStore.ListAsync(ct)).FirstOrDefault(m =>
            string.Equals(m.Name, wanted, StringComparison.OrdinalIgnoreCase) || m.Id == wanted);
        if (mission is null)
        {
            return null;
        }

        var pkg = await EnsurePackageAsync(job, ct);
        if (pkg.Hash is not { Length: > 0 } hash)
        {
            return null;
        }

        missionData.RecordChange(new MissionChangeEntry(
            "ADD_CONTENT", mission.Name, mission.Id, clock.UtcNow, actor, null, hash));
        await MissionChangeBroadcaster.PushAsync(
            cotBroker, cotStore, clock, mission, "ADD_CONTENT", hash, actor, ct);

        _jobs.Update(j => j.Id == job.Id, j =>
        {
            j.MissionName = mission.Name;
            return j;
        });
        audit.Record(actor, "offlinemap.mission.attach", job.Name,
            $"package {pkg.Name} → mission {mission.Name}");
        return mission.Name;
    }

    /// <summary>
    /// On-the-fly delivery once the tiles are down: optionally publish the data
    /// package and/or attach it to a mission (both chosen at create time). A
    /// failure here never fails the map — it is already built and downloadable;
    /// we just log so the operator can retry the delivery from the UI.
    /// </summary>
    private async Task ApplyDestinationsAsync(string id, CancellationToken ct)
    {
        var job = Get(id);
        if (job is null || job.Status != "done" || (!job.AutoPackage && string.IsNullOrWhiteSpace(job.AutoMission)))
        {
            return;
        }

        var actor = string.IsNullOrWhiteSpace(job.CreatedBy) ? "system" : job.CreatedBy!;
        try
        {
            if (!string.IsNullOrWhiteSpace(job.AutoMission))
            {
                var mission = await AttachToMissionAsync(job, job.AutoMission!, actor, ct);
                if (mission is null)
                {
                    logger.LogWarning(
                        "Offline map '{Name}': auto-attach mission '{Mission}' not found — package kept, attach from the UI",
                        job.Name, job.AutoMission);
                }
            }
            else if (job.AutoPackage)
            {
                var pkg = await EnsurePackageAsync(job, ct);
                audit.Record(actor, "offlinemap.package", job.Name, $"auto-published {pkg.Name} on completion");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Offline map '{Name}': post-completion delivery failed", job.Name);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Migrate maps created before layered builds: synthesize a single
        // base-tiles ingredient + content label so the list renders uniformly.
        foreach (var job in _jobs.List().Where(j => j.Ingredients.Count == 0 && !string.IsNullOrEmpty(j.Source)))
        {
            _jobs.Update(j => j.Id == job.Id, j =>
            {
                j.Ingredients = [LegacyTilesIngredient(j)];
                j.ContentLabel = ComputeContentLabel(j);
                return j;
            });
        }

        // Re-queue work that a restart interrupted; the primed tile cache makes
        // the re-run mostly disk reads.
        foreach (var job in _jobs.List().Where(j => j.Status is "queued" or "running"))
        {
            _jobs.Update(j => j.Id == job.Id, j =>
            {
                j.Status = "queued";
                return j;
            });
            _queue.Writer.TryWrite(job.Id);
        }

        await foreach (var id in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            var job = Get(id);
            if (job is null || job.Status != "queued")
            {
                continue;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            lock (_gate)
            {
                _cancels[id] = cts;
            }

            try
            {
                await RunJobAsync(job, cts.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return; // shutdown; job re-queues on next boot
            }
            catch (OperationCanceledException)
            {
                // per-job cancel — status already set by Cancel()
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Offline map job {Id} failed", id);
                _jobs.Update(j => j.Id == id, j =>
                {
                    j.Status = "failed";
                    j.Error = ex.Message;
                    return j;
                });
            }
            finally
            {
                lock (_gate)
                {
                    _cancels.Remove(id);
                }
            }
        }
    }

    /// <summary>
    /// Runs a layered build: each ingredient over the shared bbox (base tiles via
    /// <see cref="DownloadTilesAsync"/>, DTED via <see cref="ElevationService"/>,
    /// buildings/overlays resolved from their stores), then — for any build with
    /// a non-tiles layer — assembles the one combined data package. Partial
    /// failures don't sink the build: each layer records its own status and the
    /// content label reflects what actually made it in.
    /// </summary>
    private async Task RunJobAsync(OfflineMapJob job, CancellationToken ct)
    {
        _jobs.Update(j => j.Id == job.Id, j =>
        {
            j.Status = "running";
            j.Error = null;
            j.Stage = null;
            return j;
        });

        long totalSize = 0;
        foreach (var ing in job.Ingredients)
        {
            ct.ThrowIfCancellationRequested();
            ing.Status = "running";
            ing.Error = null;
            PersistIngredients(job);
            try
            {
                switch (ing.Type)
                {
                    case "tiles":
                        SetStage(job, "tiles");
                        var (_, _, size) = await DownloadTilesAsync(job, ct);
                        ing.SizeBytes = size;
                        ing.Status = "done";
                        totalSize += size;
                        break;

                    case "dted":
                        SetStage(job, "DTED");
                        var produced = await elevation.ProduceDtedAsync(
                            job.MinLat, job.MinLon, job.MaxLat, job.MaxLon, ing.Level ?? 0,
                            stage => SetStage(job, $"DTED ({stage})"),
                            (d, t, _) => SetStage(job, $"DTED {d}/{t}"),
                            ct);
                        if (produced.Count == 0)
                        {
                            ing.Status = "failed";
                            ing.Error = "no DEM tiles — the area is open ocean";
                        }
                        else
                        {
                            ing.SizeBytes = produced.Sum(p => FileLength(p.Path));
                            ing.Status = "done";
                            totalSize += ing.SizeBytes;
                        }

                        break;

                    case "buildings":
                        SetStage(job, "buildings");
                        var pkgFile = BuildingPackagePath(ing.Ref);
                        if (pkgFile is null || !File.Exists(pkgFile))
                        {
                            ing.Status = "failed";
                            ing.Error = $"3D-buildings package '{ing.Ref}' not found";
                        }
                        else
                        {
                            ing.SizeBytes = FileLength(pkgFile);
                            ing.Status = "done";
                            totalSize += ing.SizeBytes;
                        }

                        break;

                    case "overlay":
                        SetStage(job, "overlays");
                        var ov = ImageOverlayEndpoints.Repository(options).List().FirstOrDefault(o => o.Id == ing.Ref);
                        if (ov is null)
                        {
                            ing.Status = "failed";
                            ing.Error = "overlay not found";
                        }
                        else
                        {
                            var img = Path.Combine(ImageOverlayEndpoints.ImageDir(options), ov.ImageFile);
                            ing.SizeBytes = File.Exists(img) ? FileLength(img) : 0;
                            ing.Status = "done";
                            totalSize += ing.SizeBytes;
                        }

                        break;

                    default:
                        ing.Status = "skipped";
                        ing.Error = $"unknown layer type '{ing.Type}'";
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                ing.Status = "failed";
                ing.Error = ex.Message;
                logger.LogWarning(ex, "Offline map '{Name}': layer {Type} failed", job.Name, ing.Type);
            }

            PersistIngredients(job);
        }

        ct.ThrowIfCancellationRequested();

        job.ContentLabel = ComputeContentLabel(job);
        var anyDone = job.Ingredients.Any(i => i.Status == "done");
        var hasNonTiles = job.Ingredients.Any(i => i.Type != "tiles" && i.Status == "done");

        // DTED/buildings/overlays only reach a device inside the combined
        // package, so a multi-layer build always assembles one. A tiles-only
        // build keeps the old opt-in publish via ApplyDestinationsAsync.
        if (hasNonTiles && anyDone)
        {
            SetStage(job, "packaging");
            try
            {
                await PublishPackageAsync(job, packageStore, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Offline map '{Name}': packaging the combined area failed", job.Name);
            }
        }

        _jobs.Update(j => j.Id == job.Id, j =>
        {
            j.Status = anyDone ? "done" : "failed";
            j.Stage = null;
            j.Ingredients = job.Ingredients;
            j.ContentLabel = job.ContentLabel;
            j.SizeBytes = totalSize;
            j.Error = anyDone ? null
                : job.Ingredients.FirstOrDefault(i => i.Error is not null)?.Error ?? "all layers failed";
            j.CompletedAt = clock.UtcNow;
            return j;
        });
        logger.LogInformation("Offline map '{Name}' done: {Label}", job.Name, job.ContentLabel);

        // Deliver on the fly: publish the data package and/or attach it to the
        // mission the operator chose when queuing this build.
        await ApplyDestinationsAsync(job.Id, ct);
    }

    private void SetStage(OfflineMapJob job, string? stage)
    {
        job.Stage = stage;
        _jobs.Update(j => j.Id == job.Id, j =>
        {
            j.Stage = stage;
            return j;
        });
    }

    private void PersistIngredients(OfflineMapJob job) =>
        _jobs.Update(j => j.Id == job.Id, j =>
        {
            j.Ingredients = job.Ingredients;
            return j;
        });

    private static long FileLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Downloads the base-tiles layer for a build into its MBTiles (the same file
    /// the web layer and <c>.mbtiles</c> download use). Returns (done, failed,
    /// bytes). Progress persists to the job's tile counters as it goes.
    /// </summary>
    private async Task<(long Done, long Failed, long SizeBytes)> DownloadTilesAsync(
        OfflineMapJob job, CancellationToken ct)
    {
        if (!TileProxyEndpoints.TryResolveSource(job.Source, options, out var template, out _, out _))
        {
            throw new InvalidOperationException($"tile source '{job.Source}' no longer exists");
        }

        _jobs.Update(j => j.Id == job.Id, j =>
        {
            j.TilesDone = 0;
            j.TilesFailed = 0;
            return j;
        });
        logger.LogInformation("Offline map '{Name}': downloading {Tiles} tiles from {Source}",
            job.Name, job.TilesTotal, job.Source);

        var file = FilePath(job);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.Delete(file); // restart clean — INSERT OR REPLACE makes this optional but keeps sizes honest

        var ext = job.ContentType == "image/jpeg" ? "jpg" : "png";
        await using var db = new SqliteConnection($"Data Source={file}");
        await db.OpenAsync(ct);
        await ExecAsync(db, "CREATE TABLE IF NOT EXISTS metadata (name TEXT, value TEXT)", ct);
        await ExecAsync(db, "CREATE TABLE IF NOT EXISTS tiles (zoom_level INTEGER, tile_column INTEGER, tile_row INTEGER, tile_data BLOB)", ct);
        await ExecAsync(db, "CREATE UNIQUE INDEX IF NOT EXISTS tile_index ON tiles (zoom_level, tile_column, tile_row)", ct);
        foreach (var (name, value) in new[]
                 {
                     ("name", job.Name), ("type", "baselayer"), ("version", "1.1"),
                     ("description", $"FT-TAK offline map — {job.SourceLabel}"),
                     ("format", ext), ("minzoom", job.MinZoom.ToString()), ("maxzoom", job.MaxZoom.ToString()),
                     ("bounds", FormattableString.Invariant($"{job.MinLon},{job.MinLat},{job.MaxLon},{job.MaxLat}")),
                 })
        {
            var meta = db.CreateCommand();
            meta.CommandText = "INSERT INTO metadata (name, value) VALUES ($n, $v)";
            meta.Parameters.AddWithValue("$n", name);
            meta.Parameters.AddWithValue("$v", value);
            await meta.ExecuteNonQueryAsync(ct);
        }

        long done = 0, failed = 0;
        var dbGate = new SemaphoreSlim(1, 1);
        var fetchGate = new SemaphoreSlim(4, 4); // polite to free providers

        for (var z = job.MinZoom; z <= job.MaxZoom && !ct.IsCancellationRequested; z++)
        {
            var (minX, maxX, minY, maxY) = TileRange(z, job.MinLat, job.MinLon, job.MaxLat, job.MaxLon);
            var coords = new List<(int X, int Y)>();
            for (var x = minX; x <= maxX; x++)
            {
                for (var y = minY; y <= maxY; y++)
                {
                    coords.Add((x, y));
                }
            }

            var zCopy = z;
            await Parallel.ForEachAsync(coords, new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = ct,
            }, async (coord, token) =>
            {
                var bytes = await GetTileAsync(template, job.Source, zCopy, coord.X, coord.Y, ext, fetchGate, token);
                if (bytes is null)
                {
                    Interlocked.Increment(ref failed);
                }
                else
                {
                    await dbGate.WaitAsync(token);
                    try
                    {
                        var insert = db.CreateCommand();
                        insert.CommandText = "INSERT OR REPLACE INTO tiles (zoom_level, tile_column, tile_row, tile_data) VALUES ($z, $x, $y, $d)";
                        insert.Parameters.AddWithValue("$z", zCopy);
                        insert.Parameters.AddWithValue("$x", coord.X);
                        // MBTiles is TMS: row 0 is the SOUTH edge, so flip XYZ y.
                        insert.Parameters.AddWithValue("$y", (1 << zCopy) - 1 - coord.Y);
                        insert.Parameters.AddWithValue("$d", bytes);
                        await insert.ExecuteNonQueryAsync(token);
                    }
                    finally
                    {
                        dbGate.Release();
                    }
                }

                var total = Interlocked.Increment(ref done);
                if (total % 100 == 0)
                {
                    var f = Interlocked.Read(ref failed);
                    _jobs.Update(j => j.Id == job.Id, j =>
                    {
                        j.TilesDone = total;
                        j.TilesFailed = f;
                        return j;
                    });
                }
            });

            // A provider refusing us wholesale should stop the job, not produce
            // a sea of holes.
            if (failed > 100 && failed > done / 3)
            {
                throw new InvalidOperationException(
                    $"{failed} of {done} tiles failed — the provider is likely refusing bulk downloads");
            }
        }

        ct.ThrowIfCancellationRequested();

        var sizeBytes = new FileInfo(file).Length;
        _jobs.Update(j => j.Id == job.Id, j =>
        {
            j.TilesDone = done;
            j.TilesFailed = failed;
            return j;
        });
        logger.LogInformation("Offline map '{Name}': {Done} tiles ({Failed} failed), {Mb} MB",
            job.Name, done, failed, sizeBytes / 1024 / 1024);
        return (done, failed, sizeBytes);
    }

    /// <summary>
    /// One tile: the web tile cache first (any age — offline beats fresh),
    /// upstream otherwise, priming the cache on the way through so the web map
    /// has the area too.
    /// </summary>
    private async Task<byte[]?> GetTileAsync(
        string template, string source, int z, int x, int y, string ext, SemaphoreSlim fetchGate, CancellationToken ct)
    {
        var cacheFile = Path.Combine(options.DataDir, "tiles", source.ToLowerInvariant(), z.ToString(), $"{x}_{y}.{ext}");
        try
        {
            if (File.Exists(cacheFile))
            {
                return await File.ReadAllBytesAsync(cacheFile, ct);
            }
        }
        catch (IOException)
        {
            // racing writer — fall through to upstream
        }

        await fetchGate.WaitAsync(ct);
        try
        {
            var url = template.Replace("{z}", z.ToString()).Replace("{x}", x.ToString()).Replace("{y}", y.ToString());
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", options.TileCache.UserAgent);
            using var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
                var tmp = cacheFile + ".tmp" + Guid.NewGuid().ToString("N")[..8];
                await File.WriteAllBytesAsync(tmp, bytes, ct);
                File.Move(tmp, cacheFile, overwrite: true);
            }
            catch (IOException)
            {
                // cache priming is best-effort
            }

            return bytes;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            fetchGate.Release();
        }
    }

    /// <summary>Slippy-map tile range covering the bbox at one zoom.</summary>
    public static (int MinX, int MaxX, int MinY, int MaxY) TileRange(
        int z, double minLat, double minLon, double maxLat, double maxLon)
    {
        var n = 1 << z;
        int LonToX(double lon) => Math.Clamp((int)Math.Floor((lon + 180.0) / 360.0 * n), 0, n - 1);
        int LatToY(double lat)
        {
            var rad = Math.Clamp(lat, -85.0511, 85.0511) * Math.PI / 180.0;
            return Math.Clamp((int)Math.Floor((1.0 - Math.Log(Math.Tan(rad) + 1.0 / Math.Cos(rad)) / Math.PI) / 2.0 * n), 0, n - 1);
        }

        // y grows southward in XYZ, so maxLat gives the smaller y.
        return (LonToX(Math.Min(minLon, maxLon)), LonToX(Math.Max(minLon, maxLon)),
                LatToY(Math.Max(minLat, maxLat)), LatToY(Math.Min(minLat, maxLat)));
    }

    private static async Task ExecAsync(SqliteConnection db, string sql, CancellationToken ct)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
