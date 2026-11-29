using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using FrostTak.Api.Events;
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
}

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
    MissionDataService missionData, ICotBroker cotBroker, ICotStore cotStore, AuditLog audit)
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

    public OfflineMapJob Enqueue(string name, string source, string sourceLabel, string contentType,
        int minZoom, int maxZoom, double minLat, double minLon, double maxLat, double maxLon,
        string? createdBy = null, bool autoPackage = false, string? autoMission = null)
    {
        var (tiles, _) = Estimate(minZoom, maxZoom, minLat, minLon, maxLat, maxLon);
        var mission = string.IsNullOrWhiteSpace(autoMission) ? null : autoMission.Trim();
        var job = new OfflineMapJob
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = name,
            Source = source,
            SourceLabel = sourceLabel,
            ContentType = contentType,
            MinZoom = minZoom,
            MaxZoom = maxZoom,
            MinLat = minLat,
            MinLon = minLon,
            MaxLat = maxLat,
            MaxLon = maxLon,
            TilesTotal = tiles,
            CreatedAt = clock.UtcNow,
            CreatedBy = createdBy,
            // Attaching to a mission needs a package, so a mission choice implies one.
            AutoPackage = autoPackage || mission is not null,
            AutoMission = mission,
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
    public async Task<DataPackage> PublishPackageAsync(
        OfflineMapJob job, IAdminStore<DataPackage> packages, CancellationToken ct)
    {
        var safe = string.Concat(job.Name.Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');
        if (safe.Length == 0)
        {
            safe = "offline-map";
        }

        var dir = Path.Combine(options.DataDir, "datapackages");
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".tmp-{Guid.NewGuid():N}");

        var manifest = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <MissionPackageManifest version="2">
               <Configuration>
                  <Parameter name="uid" value="{Guid.NewGuid()}"/>
                  <Parameter name="name" value="{System.Security.SecurityElement.Escape(job.Name)}"/>
                  <Parameter name="remarks" value="Offline map {System.Security.SecurityElement.Escape(job.SourceLabel)} z{job.MinZoom}-{job.MaxZoom}"/>
               </Configuration>
               <Contents>
                  <Content ignore="false" zipEntry="imagery/{safe}.mbtiles">
                     <Parameter name="name" value="{System.Security.SecurityElement.Escape(job.Name)}"/>
                     <Parameter name="contentType" value="External Native Data"/>
                  </Content>
               </Contents>
            </MissionPackageManifest>
            """;

        await using (var stream = File.Create(tmp))
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("MANIFEST/manifest.xml");
            await using (var writer = entry.Open())
            {
                await writer.WriteAsync(Encoding.UTF8.GetBytes(manifest), ct);
            }

            // Tile images are already compressed — don't recompress 100s of MB.
            var tilesEntry = zip.CreateEntry($"imagery/{safe}.mbtiles", CompressionLevel.NoCompression);
            await using var tilesWriter = tilesEntry.Open();
            await using var mbtiles = File.OpenRead(FilePath(job));
            await mbtiles.CopyToAsync(tilesWriter, ct);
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

    private async Task RunJobAsync(OfflineMapJob job, CancellationToken ct)
    {
        if (!TileProxyEndpoints.TryResolveSource(job.Source, options, out var template, out _, out _))
        {
            throw new InvalidOperationException($"tile source '{job.Source}' no longer exists");
        }

        _jobs.Update(j => j.Id == job.Id, j =>
        {
            j.Status = "running";
            j.Error = null;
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
            j.Status = "done";
            j.TilesDone = done;
            j.TilesFailed = failed;
            j.SizeBytes = sizeBytes;
            j.CompletedAt = clock.UtcNow;
            return j;
        });
        logger.LogInformation("Offline map '{Name}' done: {Done} tiles ({Failed} failed), {Mb} MB",
            job.Name, done, failed, sizeBytes / 1024 / 1024);

        // Deliver on the fly: publish the data package and/or attach it to the
        // mission the operator chose when queuing this map.
        await ApplyDestinationsAsync(job.Id, ct);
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
