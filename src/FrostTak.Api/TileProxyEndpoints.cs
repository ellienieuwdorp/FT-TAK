using System.Collections.Concurrent;
using FrostTak.Application.Options;

namespace FrostTak.Api;

/// <summary>
/// Caching tile proxy: <c>GET /api/tiles/{source}/{z}/{x}/{y}</c>. The web map
/// pulls its basemaps and overlays through here instead of hitting the tile
/// providers from every browser — one upstream fetch per tile serves the whole
/// deployment from disk after that. This is also what the free providers'
/// usage policies ask of heavy users (OSM: cache + identifying User-Agent).
/// <c>source</c> is a built-in alias (<c>osm</c>/<c>esri</c>) or a stored map
/// source id, so the proxy can never be pointed at arbitrary hosts.
/// </summary>
public static class TileProxyEndpoints
{
    /// <summary>
    /// Alias of the 3D-terrain DEM source. A bbox download under this id primes
    /// the same tile-cache directory the web map's terrain source streams from,
    /// so the offline-map machinery doubles as the terrain downloader.
    /// </summary>
    public const string TerrainSource = "terrarium";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    // Singleflight: concurrent requests for the same missing tile share one
    // upstream fetch instead of stampeding the provider.
    private static readonly ConcurrentDictionary<string, Lazy<Task<byte[]?>>> Inflight = new();

    // A map view can demand dozens of tiles at once; trickle cache misses
    // upstream a few at a time (OSM's policy asks for low parallelism).
    private static readonly SemaphoreSlim UpstreamGate = new(4, 4);

    private static long _bytesSincePrune = long.MaxValue / 2; // force a prune on first write
    private static int _pruning;

    // The web client's built-in basemaps (mirrors SOURCES in TakMap.jsx) plus
    // the 3D-terrain DEM. Each alias carries its own max zoom.
    private static readonly Dictionary<string, (string Template, string ContentType, int MaxZoom)> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["osm"] = ("https://tile.openstreetmap.org/{z}/{x}/{y}.png", "image/png", 19),
        ["esri"] = ("https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}", "image/jpeg", 19),
        // Esri World Topographic Map (contours, shaded relief, place labels) —
        // same provider and {z}/{y}/{x} scheme as the imagery basemap, global and
        // key-free. A first-class topo source so an AO can be drawn as an offline
        // TOPO map and packaged for ATAK exactly like the satellite imagery.
        ["topo"] = ("https://server.arcgisonline.com/ArcGIS/rest/services/World_Topo_Map/MapServer/tile/{z}/{y}/{x}", "image/jpeg", 19),
        // Terrarium-encoded elevation for the web map's 3D terrain: AWS open
        // Terrain Tiles — key-free, public, global to z15. Cached and served
        // through the same proxy as the basemaps, so 3D works offline once a
        // view has been loaded (or pre-downloaded into the tile cache).
        ["terrarium"] = ("https://s3.amazonaws.com/elevation-tiles-prod/terrarium/{z}/{x}/{y}.png", "image/png", 15),
    };

    public static void MapTileProxyEndpoints(this WebApplication app, FtTakOptions options)
    {
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("TileProxy");

        app.MapGet("/api/tiles/{source}/{z:int}/{x:int}/{y:int}", async (
            string source, int z, int x, int y, HttpContext ctx, CancellationToken ct) =>
        {
            var opts = options.TileCache;
            if (!opts.Enabled)
            {
                return Results.NotFound(new { error = "tile cache is disabled" });
            }

            // The source becomes a cache directory name — slug only, no paths.
            if (!System.Text.RegularExpressions.Regex.IsMatch(source, "^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$"))
            {
                return Results.BadRequest(new { error = "invalid source" });
            }

            if (!TryResolve(source, options, out var template, out var contentType, out var maxZoom))
            {
                return Results.NotFound(new { error = "unknown tile source" });
            }

            var max = 1 << Math.Clamp(z, 0, 30);
            if (z < 0 || z > maxZoom || x < 0 || x >= max || y < 0 || y >= max)
            {
                return Results.NotFound(new { error = "tile out of range" });
            }

            var ext = contentType == "image/jpeg" ? "jpg" : "png";
            var cacheFile = Path.Combine(options.DataDir, "tiles", source.ToLowerInvariant(), z.ToString(), $"{x}_{y}.{ext}");

            if (TryServeFresh(cacheFile, opts, out var cached))
            {
                return Tile(ctx, cached!, contentType);
            }

            var url = template
                .Replace("{z}", z.ToString()).Replace("{x}", x.ToString()).Replace("{y}", y.ToString());

            var bytes = await FetchSingleflightAsync(cacheFile, url, opts, logger, ct);
            if (bytes is not null)
            {
                return Tile(ctx, bytes, contentType);
            }

            // Upstream failed — a stale copy beats a hole in the map. Guard the
            // read: the background prune (MaybePrune) can delete the file between
            // the check and the read, which would otherwise 500 the request and
            // skip the local-terrain fallback below (TryServeFresh guards the same
            // race on the hot path).
            if (File.Exists(cacheFile))
            {
                try
                {
                    return Tile(ctx, await File.ReadAllBytesAsync(cacheFile, ct), contentType);
                }
                catch (IOException)
                {
                    // racing prune deleted it — fall through to the fallback / 502
                }
            }

            // Last resort for the 3D-terrain DEM: terrarium (AWS) is preferred —
            // global and smoother — so we only reach here offline or in an AWS gap.
            // Where the operator has BUILT DTED covering this tile, synthesise a
            // terrarium tile from it so 3D terrain still works. CPU-bound, so it
            // runs off the request thread.
            if (string.Equals(source, TerrainSource, StringComparison.OrdinalIgnoreCase))
            {
                var local = await Task.Run(() => LocalTerrainTiles.TryGetTile(options, z, x, y), ct);
                if (local is not null)
                {
                    // no-store so the browser re-requests and upgrades to the
                    // preferred AWS terrarium tile the moment it's reachable again —
                    // this coarser local tile shares the AWS tile's URL, so a long
                    // max-age would otherwise pin it in the browser for a day.
                    return Tile(ctx, local, "image/png", "no-store");
                }
            }

            return Results.StatusCode(StatusCodes.Status502BadGateway);
        });
    }

    /// <summary>The offline-map downloader resolves its sources the same way the proxy does.</summary>
    internal static bool TryResolveSource(string source, FtTakOptions options, out string template, out string contentType, out int maxZoom)
        => TryResolve(source, options, out template, out contentType, out maxZoom);

    /// <summary>Every downloadable source: the built-in aliases plus stored XYZ map sources.</summary>
    internal static IEnumerable<(string Id, string Label, int MaxZoom)> ListSources(FtTakOptions options)
    {
        yield return ("osm", "OpenStreetMap", 19);
        yield return ("esri", "Esri World Imagery", 19);
        yield return ("topo", "Esri World Topo", 19);
        // The 3D-terrain DEM is downloadable too: a bbox download primes the
        // /api/tiles/terrarium cache the web map's terrain source reads from, so
        // 3D keeps working offline, and the area can be exported as a package.
        yield return ("terrarium", "3D Terrain · elevation (DEM)", 15);
        foreach (var stored in MapSourceEndpoints.Repository(options).List())
        {
            if (TryResolve(stored.Id, options, out _, out _, out var maxZoom))
            {
                yield return (stored.Id, stored.Name, maxZoom);
            }
        }
    }

    private static bool TryResolve(string source, FtTakOptions options, out string template, out string contentType, out int maxZoom)
    {
        if (Aliases.TryGetValue(source, out var alias))
        {
            (template, contentType, maxZoom) = alias;
            return true;
        }

        var stored = MapSourceEndpoints.Repository(options).List()
            .FirstOrDefault(m => string.Equals(m.Id, source, StringComparison.OrdinalIgnoreCase));
        // Only XYZ templates are proxyable; WMS-style URLs pass through untouched
        // client-side.
        template = stored?.Url.Replace("{$z}", "{z}").Replace("{$x}", "{x}").Replace("{$y}", "{y}") ?? "";
        contentType = stored?.TileType == "jpg" ? "image/jpeg" : "image/png";
        maxZoom = stored?.MaxZoom ?? 19;
        return stored is not null
            && template.Contains("{z}") && template.Contains("{x}") && template.Contains("{y}")
            && Uri.TryCreate(template.Replace("{z}", "0").Replace("{x}", "0").Replace("{y}", "0"), UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https";
    }

    private static bool TryServeFresh(string cacheFile, TileCacheOptions opts, out byte[]? bytes)
    {
        bytes = null;
        try
        {
            var info = new FileInfo(cacheFile);
            if (!info.Exists || info.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-Math.Max(1, opts.TtlDays)))
            {
                return false;
            }

            bytes = File.ReadAllBytes(cacheFile);
            return true;
        }
        catch (IOException)
        {
            return false; // racing writer — treat as a miss
        }
    }

    private static async Task<byte[]?> FetchSingleflightAsync(
        string cacheFile, string url, TileCacheOptions opts, ILogger logger, CancellationToken ct)
    {
        var flight = Inflight.GetOrAdd(cacheFile, _ => new Lazy<Task<byte[]?>>(
            () => FetchAndStoreAsync(cacheFile, url, opts, logger)));
        try
        {
            return await flight.Value.WaitAsync(ct);
        }
        finally
        {
            Inflight.TryRemove(cacheFile, out _);
        }
    }

    // SSRF guard: a stored map source is admin-created, but the proxy itself is
    // public (tiles carry no bearer token), so a source template pointing at an
    // internal/loopback/link-local host (e.g. cloud metadata 169.254.169.254)
    // would let anyone exfiltrate internal responses as "tiles". Resolve the
    // host and refuse any non-public address before fetching.
    private static async Task<bool> IsPublicUpstreamAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        try
        {
            var addrs = System.Net.IPAddress.TryParse(uri.DnsSafeHost, out var literal)
                ? [literal]
                : await System.Net.Dns.GetHostAddressesAsync(uri.DnsSafeHost);
            return addrs.Length > 0 && !addrs.Any(IsPrivateOrLocal);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPrivateOrLocal(System.Net.IPAddress ip)
    {
        if (System.Net.IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            return IsPrivateOrLocal(ip.MapToIPv4());
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] is 0 or 10 or 127                       // this-host, 10/8, loopback
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)    // 172.16/12
                || (b[0] == 192 && b[1] == 168)                 // 192.168/16
                || (b[0] == 169 && b[1] == 254)                 // link-local incl. 169.254.169.254
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);  // CGNAT 100.64/10
        }

        if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.Equals(System.Net.IPAddress.IPv6Any))
        {
            return true;
        }

        var ipv6 = ip.GetAddressBytes();
        return (ipv6[0] & 0xFE) == 0xFC; // fc00::/7 unique-local
    }

    private static async Task<byte[]?> FetchAndStoreAsync(string cacheFile, string url, TileCacheOptions opts, ILogger logger)
    {
        if (!await IsPublicUpstreamAsync(url))
        {
            logger.LogWarning("Blocked tile fetch to non-public upstream {Url}", url);
            return null;
        }

        await UpstreamGate.WaitAsync();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", opts.UserAgent);
            using var response = await Http.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Upstream tile fetch {Url} returned {Status}", url, (int)response.StatusCode);
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
                // Write-then-rename so a concurrent reader never sees a torn tile.
                var tmp = cacheFile + ".tmp" + Guid.NewGuid().ToString("N")[..8];
                await File.WriteAllBytesAsync(tmp, bytes);
                File.Move(tmp, cacheFile, overwrite: true);
                MaybePrune(Path.Combine(Path.GetDirectoryName(cacheFile)!, "..", ".."), bytes.Length, opts, logger);
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "Could not cache tile {File}", cacheFile);
            }

            return bytes;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning("Upstream tile fetch {Url} failed: {Message}", url, ex.Message);
            return null;
        }
        finally
        {
            UpstreamGate.Release();
        }
    }

    /// <summary>
    /// Keep the cache under its disk cap: once enough new bytes have landed,
    /// sweep oldest-written tiles down to 90% of the cap in the background.
    /// </summary>
    private static void MaybePrune(string sourceDirParent, int newBytes, TileCacheOptions opts, ILogger logger)
    {
        if (Interlocked.Add(ref _bytesSincePrune, newBytes) < 64L * 1024 * 1024
            || Interlocked.Exchange(ref _pruning, 1) == 1)
        {
            return;
        }

        Interlocked.Exchange(ref _bytesSincePrune, 0);
        var tilesRoot = Path.GetFullPath(sourceDirParent);
        _ = Task.Run(() =>
        {
            try
            {
                var capBytes = (long)Math.Max(64, opts.MaxCacheMb) * 1024 * 1024;
                var files = new DirectoryInfo(tilesRoot)
                    .EnumerateFiles("*", SearchOption.AllDirectories)
                    .Select(f => (f.FullName, f.Length, f.LastWriteTimeUtc))
                    .ToList();
                var total = files.Sum(f => f.Length);
                if (total <= capBytes)
                {
                    return;
                }

                foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
                {
                    if (total <= capBytes * 9 / 10)
                    {
                        break;
                    }

                    try { File.Delete(file.FullName); total -= file.Length; }
                    catch (IOException) { /* in use — skip */ }
                }

                logger.LogInformation("Tile cache pruned to {Mb} MB", total / 1024 / 1024);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Tile cache prune failed");
            }
            finally
            {
                Interlocked.Exchange(ref _pruning, 0);
            }
        });
    }

    private static IResult Tile(HttpContext ctx, byte[] bytes, string contentType,
        string cacheControl = "public, max-age=86400")
    {
        // Real provider tiles: let browsers keep their own copy for a day — repeat
        // pans/zooms then cost the server nothing either. The local-DTED fallback
        // passes "no-store" so the client doesn't pin it over the preferred AWS tile.
        ctx.Response.Headers.CacheControl = cacheControl;
        return Results.File(bytes, contentType);
    }
}
