using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Domain.DataPackages;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// One elevation-package build: a bounding box + DTED level turned into an
/// ATAK-importable data package. Covering 1°×1° Copernicus GLO-30 DEM tiles
/// are downloaded, converted to DTED via GDAL, and zipped with a mission
/// package manifest.
/// </summary>
public sealed class ElevationJob
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>DTED level: 0 (~1 km posts), 1 (~100 m) or 2 (~30 m).</summary>
    public int Level { get; set; }

    public double South { get; set; }
    public double West { get; set; }
    public double North { get; set; }
    public double East { get; set; }

    /// <summary>RBAC groups the resulting data package is scoped to (empty = public).</summary>
    public List<string> Groups { get; set; } = [];

    /// <summary>queued | running | done | failed | canceled.</summary>
    public string Status { get; set; } = "queued";

    /// <summary>What the worker is on: downloading | converting | packaging.</summary>
    public string? Stage { get; set; }

    public int TilesTotal { get; set; }
    public int TilesDone { get; set; }

    /// <summary>Tiles that don't exist upstream — open ocean has no DEM tile.</summary>
    public int TilesMissing { get; set; }

    public long SizeBytes { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>Set once the package was registered in the data-package store.</summary>
    public string? PackageId { get; set; }
}

/// <summary>
/// Builds DTED elevation data packages from the public Copernicus GLO-30 DEM
/// (AWS Open Data bucket, 1°×1° GeoTIFF tiles, no auth). Per tile:
/// download → <c>gdalwarp</c> to the exact DTED post grid for the level and
/// latitude zone → <c>gdal_translate -of DTED</c> → cache. The converted
/// tiles are laid out ATAK-style (<c>dted/e004/n52.dt2</c>) inside a mission
/// package zip and registered as a normal RBAC-scoped data package, so it
/// shows on Data Packages and syncs to devices. Downloads and conversions are
/// cached under <c>{DataDir}/elevation</c>, so overlapping requests are cheap.
/// One job runs at a time; the queue survives a restart.
/// </summary>
public sealed class ElevationService(
    FtTakOptions options, ISystemClock clock, IAdminStore<DataPackage> packages, ILogger<ElevationService> logger)
    : BackgroundService
{
    /// <summary>Hard cap on 1° tiles per job — a dt2 tile is ~13–25 MB and a
    /// couple of minutes of download+convert; 24 keeps jobs bounded.</summary>
    public const int MaxTilesPerJob = 24;

    private const string BucketBase = "https://copernicus-dem-30m.s3.amazonaws.com";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    private readonly JsonFileRepository<ElevationJob> _jobs =
        new(Path.Combine(options.DataDir, "elevation", "jobs.json"));

    private readonly Channel<string> _queue = Channel.CreateUnbounded<string>();
    private readonly Dictionary<string, CancellationTokenSource> _cancels = [];
    private readonly Lock _gate = new();

    public IReadOnlyList<ElevationJob> List() =>
        _jobs.List().OrderByDescending(j => j.CreatedAt).ToList();

    public ElevationJob? Get(string id) => _jobs.List().FirstOrDefault(j => j.Id == id);

    public ElevationJob Enqueue(string name, int level,
        double south, double west, double north, double east, List<string> groups)
    {
        var job = new ElevationJob
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = name,
            Level = level,
            South = south,
            West = west,
            North = north,
            East = east,
            Groups = groups,
            TilesTotal = Cells(south, west, north, east).Count,
            CreatedAt = clock.UtcNow,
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
            j.Stage = null;
            return j;
        });
    }

    /// <summary>Removes the job record. Cached DEM/DTED tiles stay (they serve
    /// future jobs); a published data package stays too — delete it on the
    /// Data Packages page.</summary>
    public bool Delete(string id)
    {
        Cancel(id);
        return _jobs.Remove(j => j.Id == id);
    }

    /// <summary>Clears a job's package reference after its data package was
    /// deleted, so the UI stops offering a second delete.</summary>
    public bool ClearPackageRef(string id) =>
        _jobs.Update(j => j.Id == id, j =>
        {
            j.PackageId = null;
            return j;
        });

    /// <summary>True while any job is queued or running — cache clearing would
    /// yank files out from under the worker.</summary>
    public bool IsBusy() => _jobs.List().Any(j => j.Status is "queued" or "running");

    private IEnumerable<string> CacheDirs()
    {
        var root = Path.Combine(options.DataDir, "elevation");
        yield return Path.Combine(root, "geotiff");
        for (var level = 0; level <= 2; level++)
        {
            yield return Path.Combine(root, $"dted{level}");
        }
    }

    /// <summary>Total bytes cached under elevation/{geotiff,dted0..2}.</summary>
    public long CacheBytes()
    {
        long total = 0;
        foreach (var dir in CacheDirs().Where(Directory.Exists))
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                    // racing delete — fine
                }
            }
        }

        return total;
    }

    /// <summary>Deletes every cached GeoTIFF and DTED tile (jobs.json stays).
    /// Callers must check <see cref="IsBusy"/> first. Returns bytes freed.</summary>
    public long ClearCache()
    {
        var freed = CacheBytes();
        foreach (var dir in CacheDirs().Where(Directory.Exists))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException ex)
            {
                logger.LogWarning("Elevation cache dir {Dir} not fully cleared: {Msg}", dir, ex.Message);
            }
        }

        LocalTerrainTiles.Invalidate(); // the web-map terrain fallback reads these tiles
        return freed - CacheBytes(); // honest when a dir resisted deletion
    }

    /// <summary>The 1°×1° cells (SW-corner integer degrees) covering the bbox.</summary>
    public static List<(int Lat, int Lon)> Cells(double south, double west, double north, double east)
    {
        var lat0 = (int)Math.Floor(south);
        var lat1 = Math.Max(lat0, (int)Math.Ceiling(north) - 1);
        var lon0 = (int)Math.Floor(west);
        var lon1 = Math.Max(lon0, (int)Math.Ceiling(east) - 1);
        var cells = new List<(int, int)>();
        for (var lat = lat0; lat <= lat1; lat++)
        {
            for (var lon = lon0; lon <= lon1; lon++)
            {
                cells.Add((lat, lon));
            }
        }

        return cells;
    }

    /// <summary>Copernicus tile stem, e.g. <c>Copernicus_DSM_COG_10_N52_00_E004_00_DEM</c>
    /// (URL is <c>{bucket}/{stem}/{stem}.tif</c>; ocean cells have no object → 404).</summary>
    public static string TileStem(int lat, int lon) =>
        $"Copernicus_DSM_COG_10_{(lat >= 0 ? "N" : "S")}{Math.Abs(lat):00}_00_{(lon >= 0 ? "E" : "W")}{Math.Abs(lon):000}_00_DEM";

    /// <summary>ATAK layout path inside the zip, e.g. <c>dted/e004/n52.dt2</c>.</summary>
    public static string DtedEntry(int lat, int lon, int level) =>
        $"dted/{(lon >= 0 ? "e" : "w")}{Math.Abs(lon):000}/{(lat >= 0 ? "n" : "s")}{Math.Abs(lat):00}.dt{level}";

    /// <summary>
    /// The post grid GDAL's DTED writer expects for this cell. Rows are fixed
    /// per level; columns shrink toward the poles (DTED longitude zones). The
    /// reference latitude is the cell edge nearer the equator — verified
    /// empirically against GDAL 3.6 (a mismatched width is silently padded
    /// into a broken file, so this must match exactly).
    /// </summary>
    public static (int Cols, int Rows) DtedSize(int lat, int level)
    {
        var rows = level switch { 0 => 121, 1 => 1201, _ => 3601 };
        var reference = lat >= 0 ? lat : -(lat + 1);
        var interval = reference switch { >= 80 => 6, >= 75 => 4, >= 70 => 3, >= 50 => 2, _ => 1 };
        return ((rows - 1) / interval + 1, rows);
    }

    /// <summary>
    /// The gdalwarp extent for one cell: the 1° square EXPANDED by half a post
    /// spacing on every side. DTED posts sit exactly ON the integer-degree
    /// lines (pixel-is-point); gdalwarp output is pixel-is-area, so warping to
    /// the plain square puts pixel centers half a post off the DTED grid —
    /// GDAL's DTED writer then snaps the origin and the whole cell lands
    /// shifted by half a post (~450 m at level 0). Expanding the extent makes
    /// every pixel CENTER coincide with a post: width = 1° + spacing =
    /// cols × spacing, so the pixel size is exactly one post spacing.
    /// </summary>
    public static (double West, double South, double East, double North) WarpExtent(
        int lat, int lon, int cols, int rows)
    {
        var dx = 1.0 / (cols - 1);
        var dy = 1.0 / (rows - 1);
        return (lon - dx / 2, lat - dy / 2, lon + 1 + dx / 2, lat + 1 + dy / 2);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
                logger.LogError(ex, "Elevation job {Id} failed", id);
                _jobs.Update(j => j.Id == id, j =>
                {
                    j.Status = "failed";
                    j.Stage = null;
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

    private async Task RunJobAsync(ElevationJob job, CancellationToken ct)
    {
        _jobs.Update(j => j.Id == job.Id, j =>
        {
            j.Status = "running";
            j.Stage = "downloading";
            j.Error = null;
            j.TilesDone = 0;
            j.TilesMissing = 0;
            return j;
        });

        var cells = Cells(job.South, job.West, job.North, job.East);
        logger.LogInformation("Elevation '{Name}': {Tiles} tile(s) at DTED{Level}",
            job.Name, cells.Count, job.Level);

        var produced = await ProduceDtedAsync(job.South, job.West, job.North, job.East, job.Level,
            stage => _jobs.Update(j => j.Id == job.Id, j =>
            {
                j.Stage = stage;
                return j;
            }),
            (done, _, missing) => _jobs.Update(j => j.Id == job.Id, j =>
            {
                j.TilesDone = done;
                j.TilesMissing = missing;
                return j;
            }),
            ct);

        if (produced.Count == 0)
        {
            throw new InvalidOperationException(
                "no DEM tiles exist for this area — Copernicus has no tiles over open ocean");
        }

        // Build produces the DTED DATA (cached tiles) and stops — it no longer
        // auto-publishes. The data package is created on demand via PublishAsync
        // ("Add to data package" in the UI), the same build-then-publish pattern
        // used for Map Studio / offline-map packages.
        long dataSize = 0;
        foreach (var p in produced)
        {
            try { dataSize += new FileInfo(p.Path).Length; } catch { /* tile vanished — ignore */ }
        }

        _jobs.Update(j => j.Id == job.Id, j =>
        {
            j.Status = "done";
            j.Stage = null;
            j.TilesMissing = cells.Count - produced.Count;
            j.SizeBytes = dataSize;
            j.CompletedAt = clock.UtcNow;
            return j;
        });
        // (The web-map terrain fallback is refreshed per-tile in EnsureDtedAsync,
        // so every producer path — including the composer and publish — is covered.)
        logger.LogInformation("Elevation '{Name}' done: {Count} DTED{Level} tile(s) ({Missing} ocean) — publish to a data package on demand",
            job.Name, produced.Count, job.Level, cells.Count - produced.Count);
    }

    /// <summary>
    /// Publish a finished job's cached DTED data as an RBAC-scoped data package
    /// (idempotent-ish: re-publishing re-registers the same hash). Returns null
    /// when the job isn't found or isn't done. Tiles are already cached from the
    /// build, so this only gathers + zips them — no re-download.
    /// </summary>
    public async Task<DataPackage?> PublishAsync(string jobId, CancellationToken ct)
    {
        var job = Get(jobId);
        if (job is null || job.Status != "done")
        {
            return null;
        }

        var produced = await ProduceDtedAsync(job.South, job.West, job.North, job.East, job.Level, null, null, ct);
        if (produced.Count == 0)
        {
            return null;
        }

        var pkg = await PackageAsync(job, produced, ct);
        _jobs.Update(j => j.Id == jobId, j =>
        {
            j.PackageId = pkg.Id;
            j.SizeBytes = pkg.SizeBytes;
            return j;
        });
        logger.LogInformation("Elevation '{Name}' published package {Pkg}", job.Name, pkg.Name);
        return pkg;
    }

    /// <summary>
    /// Merges a finished job's DTED into an EXISTING data package: produces the
    /// tiles (cache-first — no re-download), streams the target package's current
    /// zip into a new one, appends the DTED entries (skipping any already present)
    /// and their &lt;Content&gt; manifest lines, re-hashes, and repoints the record
    /// at the new blob. The old blob is deleted only if nothing else references it
    /// (same safety as the package delete path). Returns the updated package, or
    /// null if the job/target is missing, the job isn't done, or there's no data.
    /// Unlike <see cref="PublishAsync"/> this does NOT touch the job's own
    /// <see cref="ElevationJob.PackageId"/> — it folds into an unrelated package.
    /// </summary>
    public async Task<DataPackage?> AddToPackageAsync(string jobId, string packageId, CancellationToken ct)
    {
        var job = Get(jobId);
        if (job is null || job.Status != "done")
        {
            return null;
        }

        var target = await packages.GetAsync(packageId, ct);
        if (target?.Hash is not { Length: 64 } oldHash || !oldHash.All(Uri.IsHexDigit))
        {
            return null;
        }

        var dir = Path.Combine(options.DataDir, "datapackages");
        var oldBlob = Path.Combine(dir, oldHash.ToLowerInvariant());
        if (!File.Exists(oldBlob))
        {
            return null;
        }

        var produced = await ProduceDtedAsync(job.South, job.West, job.North, job.East, job.Level, null, null, ct);
        if (produced.Count == 0)
        {
            return null;
        }

        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".tmp-{Guid.NewGuid():N}");

        // Stream the old zip into a fresh one (Create mode — no whole-archive
        // buffering like Update mode), inject the new DTED tiles, then rewrite the
        // manifest with the extra <Content> lines.
        await using (var oldStream = File.OpenRead(oldBlob))
        using (var oldZip = new ZipArchive(oldStream, ZipArchiveMode.Read))
        {
            var existing = oldZip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);

            string manifestXml = "";
            var manifestSrc = oldZip.GetEntry("MANIFEST/manifest.xml");
            if (manifestSrc is not null)
            {
                await using var r = manifestSrc.Open();
                using var sr = new StreamReader(r);
                manifestXml = await sr.ReadToEndAsync(ct);
            }

            var added = produced.Where(p => !existing.Contains(p.Entry)).ToList();

            // Every tile is already in the target — nothing to merge. Return it
            // untouched rather than re-zipping, which would change the hash (and
            // force every subscribed device to re-download an identical package).
            if (added.Count == 0)
            {
                return target;
            }

            await using var newStream = File.Create(tmp);
            using var newZip = new ZipArchive(newStream, ZipArchiveMode.Create);

            foreach (var e in oldZip.Entries)
            {
                if (e.FullName.Equals("MANIFEST/manifest.xml", StringComparison.OrdinalIgnoreCase))
                {
                    continue; // re-emitted below, merged
                }

                var copy = newZip.CreateEntry(e.FullName, CompressionLevel.Optimal);
                await using var src = e.Open();
                await using var dst = copy.Open();
                await src.CopyToAsync(dst, ct);
            }

            foreach (var (entry, path) in added)
            {
                var ze = newZip.CreateEntry(entry, CompressionLevel.Optimal);
                await using var dst = ze.Open();
                await using var src = File.OpenRead(path);
                await src.CopyToAsync(dst, ct);
            }

            // Splice the new <Content> rows in before </Contents>; if the target
            // had no (recognisable) manifest, synthesise a minimal one so ATAK
            // still indexes the added tiles.
            var inject = new StringBuilder();
            foreach (var (entry, _) in added)
            {
                inject.Append(
                    $"<Content ignore=\"false\" zipEntry=\"{entry}\">" +
                    $"<Parameter name=\"name\" value=\"{Path.GetFileName(entry)}\"/></Content>");
            }

            var idx = manifestXml.LastIndexOf("</Contents>", StringComparison.OrdinalIgnoreCase);
            string merged;
            if (idx >= 0)
            {
                merged = manifestXml.Insert(idx, inject.ToString());
            }
            else
            {
                merged = $"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <MissionPackageManifest version="2">
                       <Configuration>
                          <Parameter name="uid" value="{Guid.NewGuid()}"/>
                          <Parameter name="name" value="{System.Security.SecurityElement.Escape(target.Name)}"/>
                       </Configuration>
                       <Contents>{inject}</Contents>
                    </MissionPackageManifest>
                    """;
            }

            var manifestEntry = newZip.CreateEntry("MANIFEST/manifest.xml");
            await using var mw = manifestEntry.Open();
            await mw.WriteAsync(Encoding.UTF8.GetBytes(merged), ct);
        }

        string newHash;
        await using (var stream = File.OpenRead(tmp))
        {
            newHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
        }

        var finalPath = Path.Combine(dir, newHash);
        if (File.Exists(finalPath))
        {
            File.Delete(tmp);
        }
        else
        {
            File.Move(tmp, finalPath);
        }

        target.Hash = newHash;
        target.SizeBytes = new FileInfo(finalPath).Length;
        await packages.UpdateAsync(target, ct);

        // Reclaim the old blob only when nothing else still points at it.
        if (!string.Equals(newHash, oldHash, StringComparison.OrdinalIgnoreCase)
            && !(await packages.ListAsync(ct)).Any(p =>
                string.Equals(p.Hash, oldHash, StringComparison.OrdinalIgnoreCase))
            && File.Exists(oldBlob))
        {
            File.Delete(oldBlob);
        }

        logger.LogInformation("Elevation '{Name}' merged into package {Pkg}", job.Name, target.Name);
        return target;
    }

    /// <summary>
    /// Produces the DTED tiles covering a bbox at one level (cache-first — see
    /// <see cref="EnsureDtedAsync"/>) and returns the ATAK-layout (entry, path)
    /// pairs <b>without</b> building or registering a data package. This is the
    /// shared primitive behind both a standalone elevation job and the offline-map
    /// composer, which folds the same DTED into one combined package.
    /// <paramref name="stage"/> reports the current per-tile step
    /// (downloading/converting); <paramref name="progress"/> reports
    /// (done, total, missing). An empty result means the whole bbox is ocean.
    /// </summary>
    public async Task<IReadOnlyList<(string Entry, string Path)>> ProduceDtedAsync(
        double south, double west, double north, double east, int level,
        Action<string>? stage, Action<int, int, int>? progress, CancellationToken ct)
    {
        var cells = Cells(south, west, north, east);
        var produced = new List<(string Entry, string Path)>();
        int done = 0, missing = 0;
        foreach (var (lat, lon) in cells)
        {
            ct.ThrowIfCancellationRequested();
            var dted = await EnsureDtedAsync(lat, lon, level, stage ?? (_ => { }), ct);
            if (dted is null)
            {
                missing++;
            }
            else
            {
                produced.Add((DtedEntry(lat, lon, level), dted));
            }

            done++;
            progress?.Invoke(done, cells.Count, missing);
        }

        return produced;
    }

    /// <summary>
    /// The cached DTED file for one cell at one level, converting (and
    /// downloading the source GeoTIFF) when not cached yet. Null when the
    /// upstream tile does not exist (ocean).
    /// </summary>
    private async Task<string?> EnsureDtedAsync(int lat, int lon, int level, Action<string> stage, CancellationToken ct)
    {
        var root = Path.Combine(options.DataDir, "elevation");
        var dtedPath = Path.Combine(root, $"dted{level}",
            $"{(lon >= 0 ? "e" : "w")}{Math.Abs(lon):000}", $"{(lat >= 0 ? "n" : "s")}{Math.Abs(lat):00}.dt{level}");
        if (File.Exists(dtedPath))
        {
            return dtedPath;
        }

        var stem = TileStem(lat, lon);
        var tifPath = Path.Combine(root, "geotiff", stem + ".tif");
        if (!File.Exists(tifPath))
        {
            stage("downloading");
            Directory.CreateDirectory(Path.GetDirectoryName(tifPath)!);
            using var response = await Http.GetAsync(
                $"{BucketBase}/{stem}/{stem}.tif", HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null; // ocean — the bucket only has land tiles
            }

            response.EnsureSuccessStatusCode();
            var tmp = tifPath + ".tmp" + Guid.NewGuid().ToString("N")[..8];
            try
            {
                await using (var file = File.Create(tmp))
                {
                    await response.Content.CopyToAsync(file, ct);
                }

                File.Move(tmp, tifPath, overwrite: true);
            }
            catch
            {
                File.Delete(tmp);
                throw;
            }
        }

        stage("converting");
        Directory.CreateDirectory(Path.GetDirectoryName(dtedPath)!);
        var (cols, rows) = DtedSize(lat, level);
        var (west, south, east, north) = WarpExtent(lat, lon, cols, rows);
        var warpTmp = Path.Combine(root, $".warp-{Guid.NewGuid():N}.tif");
        var dtedTmp = dtedPath + ".tmp";
        try
        {
            // Resample onto the exact DTED post grid for this level/latitude
            // (see WarpExtent for why the extent is half a post wider).
            // Full-resolution dt2 keeps bilinear; dt0/dt1 downsample heavily,
            // where averaging is the honest choice.
            await RunGdalAsync("gdalwarp",
            [
                "-overwrite", "-q",
                "-te", Inv(west), Inv(south), Inv(east), Inv(north),
                "-ts", Inv(cols), Inv(rows),
                "-r", level == 2 ? "bilinear" : "average",
                "-ot", "Int16",
                tifPath, warpTmp,
            ], ct);
            await RunGdalAsync("gdal_translate", ["-q", "-of", "DTED", warpTmp, dtedTmp], ct);
            File.Move(dtedTmp, dtedPath, overwrite: true);
            // A new DTED tile landed on disk — this is the single choke point for
            // every producer (standalone jobs, the offline-map composer, publish /
            // add-to-package), so refreshing the web-map terrain fallback here
            // covers them all. Where AWS terrarium is unreachable, 3D terrain now
            // picks up the new (or higher-resolution) coverage without a restart.
            LocalTerrainTiles.Invalidate();
        }
        finally
        {
            File.Delete(warpTmp);
            File.Delete(dtedTmp);
        }

        return dtedPath;
    }

    private static string Inv(IFormattable value) =>
        value.ToString(null, System.Globalization.CultureInfo.InvariantCulture);

    private async Task RunGdalAsync(string exe, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        // No .aux.xml sidecars next to cached DTED files.
        psi.Environment["GDAL_PAM_ENABLED"] = "NO";

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"{exe} failed to start");
        var stderr = await process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
        {
            var detail = stderr.Split('\n').FirstOrDefault(l => l.Contains("ERROR"))?.Trim()
                         ?? stderr.Trim();
            throw new InvalidOperationException(
                $"{exe} exited {process.ExitCode}{(detail.Length > 0 ? $" — {detail}" : "")}");
        }

        logger.LogDebug("{Exe} ok: {Args}", exe, string.Join(' ', args));
    }

    /// <summary>
    /// Zips the DTED tiles ATAK-style with a mission package manifest, stores
    /// the blob content-addressed next to every other data package, and
    /// registers the <see cref="DataPackage"/> record (with the job's RBAC
    /// groups) so it lists on Data Packages and syncs to devices.
    /// </summary>
    private async Task<DataPackage> PackageAsync(
        ElevationJob job, IReadOnlyList<(string Entry, string Path)> files, CancellationToken ct)
    {
        var safe = string.Concat(job.Name.Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');
        if (safe.Length == 0)
        {
            safe = "elevation";
        }

        var dir = Path.Combine(options.DataDir, "datapackages");
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, $".tmp-{Guid.NewGuid():N}");

        var manifest = new StringBuilder($"""
            <?xml version="1.0" encoding="UTF-8"?>
            <MissionPackageManifest version="2">
               <Configuration>
                  <Parameter name="uid" value="{Guid.NewGuid()}"/>
                  <Parameter name="name" value="{System.Security.SecurityElement.Escape(job.Name)}"/>
                  <Parameter name="remarks" value="DTED{job.Level} elevation, Copernicus GLO-30"/>
               </Configuration>
               <Contents>
            """);
        foreach (var (entry, _) in files)
        {
            manifest.Append($"""

                      <Content ignore="false" zipEntry="{entry}">
                         <Parameter name="name" value="{Path.GetFileName(entry)}"/>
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
            var manifestEntry = zip.CreateEntry("MANIFEST/manifest.xml");
            await using (var writer = manifestEntry.Open())
            {
                await writer.WriteAsync(Encoding.UTF8.GetBytes(manifest.ToString()), ct);
            }

            foreach (var (entry, path) in files)
            {
                var zipEntry = zip.CreateEntry(entry, CompressionLevel.Optimal);
                await using var dst = zipEntry.Open();
                await using var src = File.OpenRead(path);
                await src.CopyToAsync(dst, ct);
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
            Name = $"{safe}-DTED{job.Level}.zip",
            Hash = hash,
            SizeBytes = new FileInfo(finalPath).Length,
            MimeType = "application/zip",
            Groups = job.Groups,
            CreatedAt = clock.UtcNow,
        };
        await packages.AddAsync(pkg, ct);
        return pkg;
    }
}
