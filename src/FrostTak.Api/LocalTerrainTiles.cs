using FrostTak.Application.Options;
using SkiaSharp;

namespace FrostTak.Api;

/// <summary>
/// Synthesises the web map's 3D-terrain DEM tiles from the DTED the operator has
/// already BUILT (Admin → Elevation / the map Elevation tool), so 3D terrain
/// still works in AWS-terrarium gaps and fully offline — wherever we have our own
/// elevation. This is the <b>fallback</b> behind <see cref="TileProxyEndpoints"/>:
/// terrarium (AWS Terrain Tiles) is preferred because it's global and smoother,
/// so a local tile is only ever produced when AWS gives us nothing AND we have no
/// cached terrarium tile — and only where our DTED fully covers the tile.
///
/// The pipeline mirrors <see cref="Import.OverlayTiler"/> but inverted: for each
/// 256×256 tile pixel we unproject Web-Mercator back to lon/lat, bilinearly
/// sample the cached DTED post grid, and terrarium-encode the elevation into RGB.
/// Reading DTED (a fixed, fully-specified binary we write ourselves via GDAL) is
/// done in pure C#, so nothing here needs GDAL at request time.
/// </summary>
public static class LocalTerrainTiles
{
    private const int TileSize = 256;
    private const int DtedHeaderBytes = 80 + 648 + 2700; // UHL + DSI + ACC
    private const short DtedVoid = -32767;                // MIL-PRF-89020B null elevation

    // The web map operates at z≳12. A tile at z≥9 spans at most a 2×2 block of
    // 1° cells, which bounds a single render to 4 in-memory DTED grids (a dt2
    // grid is ~13–26 MB). Below that, relief is barely visible and full local
    // coverage is unlikely — AWS terrarium serves the overview — so we don't
    // synthesise, which also caps cells-per-render (and thus peak memory).
    private const int MinZoom = 9;
    private const int MaxCellsPerTile = 4;

    // Parsed DTED grids keyed by file path — a dt2 grid is ~26 MB, so keep only a
    // handful (a view spans at most a few cells). Output tiles keyed by "z/x/y".
    private static readonly LruCache<string, DtedGrid> Grids = new(4);
    private static readonly LruCache<string, byte[]?> Tiles = new(512);

    // A single z≥9 render holds up to 4 grids; this bounds how many renders run
    // at once so a low-connectivity map pan can't spike to gigabytes. Terrain
    // tiles aren't latency-critical, so a little serialisation is fine.
    private static readonly SemaphoreSlim RenderGate = new(3, 3);

    // Bumped by Invalidate(); a render only commits its result to the Tiles cache
    // when the generation is unchanged across the render, so a tile that gained or
    // upgraded DTED coverage mid-render is never pinned to a stale/blank value.
    private static long _generation;

    /// <summary>
    /// A terrarium-encoded PNG for this XYZ tile built from local DTED, or null
    /// when we have no DTED fully covering the tile (the caller then leaves the
    /// terrain tile absent, exactly as before). Never throws — a malformed DTED
    /// file degrades to "no local tile", never a broken map.
    /// </summary>
    public static byte[]? TryGetTile(FtTakOptions options, int z, int x, int y)
    {
        if (z < MinZoom)
        {
            return null; // overview terrain stays with AWS; also bounds cells/render
        }

        var key = $"{z}/{x}/{y}";
        if (Tiles.TryGet(key, out var cached))
        {
            return cached;
        }

        var gen = Interlocked.Read(ref _generation);
        byte[]? png;
        RenderGate.Wait();
        try
        {
            png = Render(options, z, x, y);
        }
        catch
        {
            png = null; // bad tile/file → fall through to "no local terrain"
        }
        finally
        {
            RenderGate.Release();
        }

        // Only commit when the DTED didn't change under us (an elevation build
        // called Invalidate() during the render). Otherwise a pre-build null — or
        // a now-superseded lower-resolution tile — could be pinned in the cache
        // until the next invalidation, leaving the just-built area blank/coarse.
        if (Interlocked.Read(ref _generation) == gen)
        {
            Tiles.Set(key, png);
        }

        return png;
    }

    /// <summary>Drops every cached grid and tile — call when the DTED cache
    /// changes (a new elevation job finished, or the cache was cleared) so freshly
    /// built / higher-resolution elevation is picked up without a restart.</summary>
    public static void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        Grids.Clear();
        Tiles.Clear();
    }

    private static byte[]? Render(FtTakOptions options, int z, int x, int y)
    {
        double n = 1 << z;

        // Tile lon/lat box (north = smaller tile-y). The cells it overlaps:
        var (_, north) = Unproject(x / n, y / n);
        var (west, south) = Unproject(x / n, (y + 1) / n);
        var (east, _) = Unproject((x + 1) / n, y / n);

        const double eps = 1e-9;
        int latS = (int)Math.Floor(south + eps), latN = (int)Math.Floor(north - eps);
        int lonW = (int)Math.Floor(west + eps), lonE = (int)Math.Floor(east - eps);
        if ((long)(latN - latS + 1) * (lonE - lonW + 1) > MaxCellsPerTile)
        {
            return null;
        }

        // Require DTED for EVERY cell the tile touches — a half-covered terrain
        // tile would render artificial cliffs at the coverage edge. All-or-nothing
        // keeps adjacent fully-covered tiles clean and leaves the rest absent.
        var cells = new Dictionary<(int Lat, int Lon), DtedGrid>();
        for (var lat = latS; lat <= latN; lat++)
        {
            for (var lon = lonW; lon <= lonE; lon++)
            {
                var grid = LoadCell(options, lat, lon);
                if (grid is null)
                {
                    return null;
                }

                cells[(lat, lon)] = grid;
            }
        }

        using var bitmap = new SKBitmap(TileSize, TileSize, SKColorType.Rgba8888, SKAlphaType.Opaque);
        for (var py = 0; py < TileSize; py++)
        {
            var wy = (y + (py + 0.5) / TileSize) / n;
            for (var px = 0; px < TileSize; px++)
            {
                var wx = (x + (px + 0.5) / TileSize) / n;
                var (lon, lat) = Unproject(wx, wy);
                var cell = ((int)Math.Floor(lat), (int)Math.Floor(lon));
                // A pixel can fall just outside the probed cells at a seam; clamp
                // into the nearest covered cell so there's never a void pixel.
                if (!cells.TryGetValue(cell, out var grid))
                {
                    cell = (Math.Clamp(cell.Item1, latS, latN), Math.Clamp(cell.Item2, lonW, lonE));
                    grid = cells[cell];
                }

                var meters = grid.Sample(cell.Item1, cell.Item2, lat, lon);
                var (r, g, b) = EncodeTerrarium(meters);
                bitmap.SetPixel(px, py, new SKColor(r, g, b, 255));
            }
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>The cached DTED grid for a 1° cell, preferring the highest level
    /// (dt2 → dt1 → dt0) we have, or null when none is cached.</summary>
    private static DtedGrid? LoadCell(FtTakOptions options, int lat, int lon)
    {
        var root = Path.Combine(options.DataDir, "elevation");
        for (var level = 2; level >= 0; level--)
        {
            var path = Path.Combine(root, $"dted{level}",
                $"{(lon >= 0 ? "e" : "w")}{Math.Abs(lon):000}",
                $"{(lat >= 0 ? "n" : "s")}{Math.Abs(lat):00}.dt{level}");
            if (!File.Exists(path))
            {
                continue;
            }

            if (Grids.TryGet(path, out var hit))
            {
                return hit;
            }

            var grid = DtedGrid.Load(path);
            if (grid is not null)
            {
                Grids.Set(path, grid);
                return grid;
            }
        }

        return null;
    }

    /// <summary>Normalised Web-Mercator [0,1] → (lon, lat) in degrees — the exact
    /// inverse of <see cref="Import.OverlayTiler.Project"/>.</summary>
    public static (double Lon, double Lat) Unproject(double nx, double ny)
    {
        var lon = nx * 360.0 - 180.0;
        var lat = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * ny))) * 180.0 / Math.PI;
        return (lon, lat);
    }

    /// <summary>
    /// Elevation (metres) → terrarium RGB: height = R·256 + G + B/256 − 32768.
    /// B carries the sub-metre fraction that bilinear sampling produces, so the
    /// relief is smooth rather than stair-stepped at the integer-metre DTED posts.
    /// </summary>
    public static (byte R, byte G, byte B) EncodeTerrarium(double meters)
    {
        // V is the height in 1/256-metre units, offset so sea level = 32768 m.
        var v = (int)Math.Round((Math.Clamp(meters, -32768.0, 32767.0) + 32768.0) * 256.0);
        v = Math.Clamp(v, 0, (1 << 24) - 1);
        return ((byte)((v >> 16) & 0xFF), (byte)((v >> 8) & 0xFF), (byte)(v & 0xFF));
    }

    /// <summary>Inverse of <see cref="EncodeTerrarium"/> — used by the tests to
    /// round-trip the encoding and to read our own tiles back.</summary>
    public static double DecodeTerrarium(byte r, byte g, byte b) =>
        r * 256.0 + g + b / 256.0 - 32768.0;

    /// <summary>
    /// A 1° DTED cell loaded into memory: the post grid plus its geometry. Posts
    /// are stored column-major (as on disk): <c>Data[c * Rows + r]</c>, column c
    /// running west→east, row r running south→north.
    /// </summary>
    internal sealed class DtedGrid
    {
        public required int Cols { get; init; }
        public required int Rows { get; init; }
        public required short[] Data { get; init; }

        public static DtedGrid? Load(string path)
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < DtedHeaderBytes + 12
                || bytes[0] != 'U' || bytes[1] != 'H' || bytes[2] != 'L')
            {
                return null;
            }

            // UHL: number of longitude lines at bytes 47..51, latitude points at
            // 51..55 (verified against GDAL-written dt0/1/2 headers).
            if (!TryAscii(bytes, 47, 4, out var cols) || !TryAscii(bytes, 51, 4, out var rows)
                || cols < 2 || rows < 2)
            {
                return null;
            }

            var recordLen = rows * 2 + 12; // 8-byte header + rows·int16 + 4-byte checksum
            var expected = (long)DtedHeaderBytes + (long)cols * recordLen;
            if (bytes.Length < expected)
            {
                return null;
            }

            var data = new short[cols * rows];
            for (var c = 0; c < cols; c++)
            {
                var o = DtedHeaderBytes + c * recordLen + 8; // skip the record header
                var col = c * rows;
                for (var r = 0; r < rows; r++)
                {
                    // 16-bit big-endian signed-MAGNITUDE (not two's complement).
                    var raw = (ushort)((bytes[o] << 8) | bytes[o + 1]);
                    o += 2;
                    var mag = (short)(raw & 0x7FFF);
                    data[col + r] = (raw & 0x8000) != 0 ? (short)-mag : mag;
                }
            }

            return new DtedGrid { Cols = cols, Rows = rows, Data = data };
        }

        /// <summary>Parse <paramref name="len"/> ASCII bytes at <paramref name="offset"/>
        /// as a base-10 integer (DTED header fields are zero-padded numerics).</summary>
        private static bool TryAscii(byte[] bytes, int offset, int len, out int value) =>
            int.TryParse(System.Text.Encoding.ASCII.GetString(bytes, offset, len).Trim(), out value);

        /// <summary>Bilinearly sample the cell at (lat, lon). <paramref name="cellLat"/>/
        /// <paramref name="cellLon"/> are the cell's SW integer-degree corner. Void
        /// posts count as sea level (0 m) so ocean/gaps read flat, not as pits.</summary>
        public double Sample(int cellLat, int cellLon, double lat, double lon)
        {
            var fx = Math.Clamp((lon - cellLon) * (Cols - 1), 0, Cols - 1);
            var fy = Math.Clamp((lat - cellLat) * (Rows - 1), 0, Rows - 1);
            int c0 = (int)Math.Floor(fx), r0 = (int)Math.Floor(fy);
            int c1 = Math.Min(c0 + 1, Cols - 1), r1 = Math.Min(r0 + 1, Rows - 1);
            double tx = fx - c0, ty = fy - r0;

            double v00 = At(c0, r0), v10 = At(c1, r0), v01 = At(c0, r1), v11 = At(c1, r1);
            var top = v00 + (v10 - v00) * tx;
            var bot = v01 + (v11 - v01) * tx;
            return top + (bot - top) * ty;
        }

        private double At(int c, int r)
        {
            var v = Data[c * Rows + r];
            return v <= DtedVoid ? 0 : v;
        }
    }

    /// <summary>A tiny thread-safe LRU — just enough to bound the grid and tile
    /// caches without pulling in a dependency.</summary>
    private sealed class LruCache<TKey, TValue>(int capacity) where TKey : notnull
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map = [];
        private readonly LinkedList<(TKey Key, TValue Value)> _order = [];

        public bool TryGet(TKey key, out TValue value)
        {
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    value = node.Value.Value;
                    return true;
                }
            }

            value = default!;
            return false;
        }

        public void Set(TKey key, TValue value)
        {
            lock (_gate)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    _order.Remove(existing);
                }

                var node = new LinkedListNode<(TKey, TValue)>((key, value));
                _order.AddFirst(node);
                _map[key] = node;
                while (_map.Count > capacity && _order.Last is { } last)
                {
                    _order.RemoveLast();
                    _map.Remove(last.Value.Key);
                }
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                _map.Clear();
                _order.Clear();
            }
        }
    }
}
