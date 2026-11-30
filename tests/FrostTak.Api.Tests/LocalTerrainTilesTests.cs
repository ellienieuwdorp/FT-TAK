using FrostTak.Api;
using FrostTak.Api.Import;
using FrostTak.Application.Options;
using SkiaSharp;

namespace FrostTak.Api.Tests;

/// <summary>
/// The web map's 3D-terrain fallback: synthesising terrarium DEM tiles from the
/// DTED we've built, so 3D works offline / in AWS-terrarium gaps. Covers the
/// terrarium encoding, the Web-Mercator unprojection (inverse of OverlayTiler),
/// and the full DTED-read → resample → terrarium pipeline — validated end to end
/// by decoding the produced PNG back into elevations. A synthetic DTED (a linear
/// elevation ramp, incl. a sub-sea-level region) pins the byte layout,
/// big-endian signed-magnitude decode, and bilinear sampling; an optional pass
/// over a real GDAL-written file guards against a self-consistent-but-wrong
/// format assumption.
/// </summary>
public class LocalTerrainTilesTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-418)]      // Dead Sea shore
    [InlineData(8848)]      // Everest
    [InlineData(123.5)]     // sub-metre fraction (bilinear output)
    [InlineData(-37.25)]
    public void Terrarium_encoding_round_trips(double metres)
    {
        var (r, g, b) = LocalTerrainTiles.EncodeTerrarium(metres);
        Assert.Equal(metres, LocalTerrainTiles.DecodeTerrarium(r, g, b), 2); // ±1/256 m
    }

    [Fact]
    public void Unproject_inverts_OverlayTiler_Project()
    {
        foreach (var (lon, lat) in new[] { (0.0, 0.0), (4.4, 52.4), (-72.0, -34.0), (179.0, 60.0), (-120.0, 8.0) })
        {
            var (nx, ny) = OverlayTiler.Project(lon, lat);
            var (lon2, lat2) = LocalTerrainTiles.Unproject(nx, ny);
            Assert.Equal(lon, lon2, 9);
            Assert.Equal(lat, lat2, 9);
        }
    }

    // A linear elevation ramp: bilinear sampling of its (rounded) posts reproduces
    // it to sub-metre, so a decoded tile pixel must match the ramp at that pixel's
    // ground point. Spans negative → positive to exercise the sign bit.
    private static double Ramp(double lat, double lon) => 200.0 * (lat - 52.0) + 100.0 * (lon - 4.0) - 50.0;

    [Theory]
    [InlineData(10, 524, 335)]   // ~52.4°N, 4.4°E — positive relief, one cell
    [InlineData(12, 2094, 1351)] // ~52.1°N, 4.1°E — below the ramp's sea level (negative)
    public void TryGetTile_builds_a_terrarium_tile_from_local_dted(int z, int x, int y)
    {
        var dir = NewDataDir();
        try
        {
            WriteSyntheticDted(Path.Combine(dir, "elevation", "dted0", "e004", "n52.dt0"), 52, 4, level: 0, Ramp);
            var options = new FtTakOptions { DataDir = dir };

            var png = LocalTerrainTiles.TryGetTile(options, z, x, y);
            Assert.NotNull(png);

            using var bmp = SKBitmap.Decode(png);
            Assert.NotNull(bmp);
            Assert.Equal(256, bmp!.Width);

            // The centre pixel (128,128) samples ground point:
            double n = 1 << z;
            var (lon, lat) = LocalTerrainTiles.Unproject((x + 128.5 / 256) / n, (y + 128.5 / 256) / n);
            var px = bmp.GetPixel(128, 128);
            var decoded = LocalTerrainTiles.DecodeTerrarium(px.Red, px.Green, px.Blue);
            Assert.Equal(Ramp(lat, lon), decoded, 1.5); // within ~1.5 m (double tolerance overload)
        }
        finally
        {
            LocalTerrainTiles.Invalidate();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TryGetTile_skips_low_zoom_overview_tiles()
    {
        var dir = NewDataDir();
        try
        {
            WriteSyntheticDted(Path.Combine(dir, "elevation", "dted0", "e004", "n52.dt0"), 52, 4, level: 0, Ramp);
            var options = new FtTakOptions { DataDir = dir };
            // Fully covered, but z8 is below MinZoom — overview relief stays with
            // AWS, and the low-zoom span (which could pull in many big grids) is
            // never rendered.
            Assert.Null(LocalTerrainTiles.TryGetTile(options, 8, 131, 84));
        }
        finally
        {
            LocalTerrainTiles.Invalidate();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Invalidate_picks_up_newly_built_dted()
    {
        var dir = NewDataDir();
        try
        {
            LocalTerrainTiles.Invalidate(); // clean slate (static caches are process-wide)
            var options = new FtTakOptions { DataDir = dir };

            // No DTED yet → no local tile (and the negative result is cached).
            Assert.Null(LocalTerrainTiles.TryGetTile(options, 10, 524, 335));

            // A producer writes DTED covering the tile and invalidates, as
            // EnsureDtedAsync now does for every build path.
            WriteSyntheticDted(Path.Combine(dir, "elevation", "dted0", "e004", "n52.dt0"), 52, 4, level: 0, Ramp);
            LocalTerrainTiles.Invalidate();

            // The cached "no coverage" must be dropped so the new DTED is served.
            Assert.NotNull(LocalTerrainTiles.TryGetTile(options, 10, 524, 335));
        }
        finally
        {
            LocalTerrainTiles.Invalidate();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TryGetTile_returns_null_when_the_tile_is_not_fully_covered()
    {
        var dir = NewDataDir();
        try
        {
            WriteSyntheticDted(Path.Combine(dir, "elevation", "dted0", "e004", "n52.dt0"), 52, 4, level: 0, Ramp);
            var options = new FtTakOptions { DataDir = dir };

            // A tile over cell (52,5) — no DTED there → no local terrain.
            double n = 1 << 10;
            var x = (int)(OverlayTiler.Project(5.5, 52.4).X * n);
            var y = (int)(OverlayTiler.Project(5.5, 52.4).Y * n);
            Assert.Null(LocalTerrainTiles.TryGetTile(options, 10, x, y));
        }
        finally
        {
            LocalTerrainTiles.Invalidate();
            Directory.Delete(dir, recursive: true);
        }
    }

    // Guards against a self-consistent-but-wrong format read: a real GDAL-written
    // DTED over the Netherlands (near sea level, some polders below it) must decode
    // to sane elevations. A wrong endianness or two's-complement read would yield
    // tens of thousands of metres instead. Skips when the scratch file is absent
    // (CI), where the synthetic cases above still pin the format.
    [Fact]
    public void Real_gdal_dted_decodes_to_plausible_elevations()
    {
        const string real = "/private/tmp/elevtest/n52.dt0"; // cell N52/E004 (origin 004E,052N)
        if (!File.Exists(real))
        {
            return;
        }

        var dir = NewDataDir();
        try
        {
            var dest = Path.Combine(dir, "elevation", "dted0", "e004", "n52.dt0");
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(real, dest);
            var options = new FtTakOptions { DataDir = dir };

            var png = LocalTerrainTiles.TryGetTile(options, 10, 524, 335); // ~52.4°N, 4.4°E
            Assert.NotNull(png);
            using var bmp = SKBitmap.Decode(png);

            // Every sampled post must be a sane Netherlands elevation. A wrong
            // endianness or two's-complement read would decode to ±32000 m here;
            // staying in [-100, 1000] is the discriminating check. (The area is
            // flat polder at coarse dt0, so the values may legitimately be near
            // constant — relief variation is covered by the synthetic ramp cases.)
            for (var p = 0; p < 256; p += 37)
            {
                var px = bmp!.GetPixel(p, p);
                var m = LocalTerrainTiles.DecodeTerrarium(px.Red, px.Green, px.Blue);
                Assert.InRange(m, -100.0, 1000.0);
            }
        }
        finally
        {
            LocalTerrainTiles.Invalidate();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string NewDataDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fttak-terrain-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Writes a minimal but spec-faithful DTED file: UHL with the
    /// column/row counts at the exact byte offsets the reader uses, then one
    /// record per longitude column — 8-byte header, <c>rows</c> big-endian
    /// signed-magnitude int16 posts (south→north), 4-byte checksum (zeroed; the
    /// reader doesn't verify it). Posts are <paramref name="elev"/> sampled on the
    /// DTED grid for this cell/level.</summary>
    private static void WriteSyntheticDted(string path, int lat, int lon, int level, Func<double, double, double> elev)
    {
        var (cols, rows) = ElevationService.DtedSize(lat, level);
        const int headerBytes = 80 + 648 + 2700;
        var recordLen = rows * 2 + 12;
        var buf = new byte[headerBytes + cols * recordLen];
        Array.Fill(buf, (byte)' ', 0, headerBytes);
        buf[0] = (byte)'U'; buf[1] = (byte)'H'; buf[2] = (byte)'L'; buf[3] = (byte)'1';
        WriteAscii(buf, 47, cols.ToString("D4"));
        WriteAscii(buf, 51, rows.ToString("D4"));

        for (var c = 0; c < cols; c++)
        {
            var off = headerBytes + c * recordLen;
            buf[off] = 0xAA; // record sentinel (reader skips the 8-byte header)
            var postLon = lon + (double)c / (cols - 1);
            var dataOff = off + 8;
            for (var r = 0; r < rows; r++)
            {
                var postLat = lat + (double)r / (rows - 1);
                var v = (int)Math.Round(elev(postLat, postLon));
                var raw = (ushort)(v < 0 ? 0x8000 | (-v) : v); // signed-magnitude
                buf[dataOff + r * 2] = (byte)(raw >> 8);        // big-endian
                buf[dataOff + r * 2 + 1] = (byte)(raw & 0xFF);
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, buf);
    }

    private static void WriteAscii(byte[] buf, int offset, string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            buf[offset + i] = (byte)s[i];
        }
    }
}
