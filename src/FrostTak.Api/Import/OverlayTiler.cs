using SkiaSharp;

namespace FrostTak.Api.Import;

/// <summary>
/// Warps a georeferenced image overlay (a KMZ GroundOverlay — axis-aligned
/// LatLonBox, a rotated box, or a 4-corner gx:LatLonQuad GRG) into standard
/// XYZ raster tiles, so MapLibre drapes it onto the DEM in 3D/3D+ exactly like
/// the basemap instead of floating it on a flat sea-level plane.
///
/// Every overlay reduces to the SAME operation: project its four geographic
/// corners (TL·TR·BR·BL) into normalised Web-Mercator, then for each target
/// tile pixel do an inverse-bilinear solve to find where that pixel lands in
/// the source image. Because the corners are placed in projected space, the
/// tiles match MapLibre's own <c>image</c>-source interpolation — 2D looks
/// identical, 3D now drapes.
/// </summary>
public static class OverlayTiler
{
    /// <summary>Longitude/latitude → normalised Web-Mercator [0,1] (0,0 =
    /// top-left = lon −180°, lat +85.05°).</summary>
    public static (double X, double Y) Project(double lon, double lat)
    {
        var x = (lon + 180.0) / 360.0;
        var s = Math.Sin(Math.Clamp(lat, -85.05112878, 85.05112878) * Math.PI / 180.0);
        var y = 0.5 - Math.Log((1 + s) / (1 - s)) / (4 * Math.PI);
        return (x, y);
    }

    /// <summary>
    /// The overlay's four geographic corners as (lon, lat), order TL·TR·BR·BL.
    /// A gx:LatLonQuad carries them explicitly; otherwise they come from the
    /// LatLonBox expanded by the rotation — mirrors the web map's own corner
    /// maths so the tiles register with the old flat rendering.
    /// </summary>
    public static (double Lon, double Lat)[] Corners(ImageOverlay o)
    {
        if (o.Quad is { Count: 4 } q)
        {
            return [.. q.Select(p => (p[1], p[0]))]; // stored [lat,lon] → (lon,lat)
        }

        var cLat = (o.North + o.South) / 2;
        var cLon = (o.East + o.West) / 2;
        const double mLat = 111320.0;
        var mLon = 111320.0 * Math.Max(0.2, Math.Cos(cLat * Math.PI / 180.0));
        var hw = (o.East - o.West) / 2 * mLon;
        var hh = (o.North - o.South) / 2 * mLat;
        var rot = o.RotationDeg * Math.PI / 180.0;
        (double X, double Y)[] local = [(-hw, hh), (hw, hh), (hw, -hh), (-hw, -hh)]; // TL,TR,BR,BL
        return [.. local.Select(p => (
            cLon + (p.X * Math.Cos(rot) - p.Y * Math.Sin(rot)) / mLon,
            cLat + (p.X * Math.Sin(rot) + p.Y * Math.Cos(rot)) / mLat))];
    }

    /// <summary>
    /// Inverse-bilinear: where in the unit square (s,t) does point <paramref name="p"/>
    /// land, given a general quad A·B·C·D (= TL·TR·BR·BL)? s runs TL→TR, t runs
    /// TL→BL, so the source pixel is (s·W, t·H). Returns null when there is no
    /// real solution. Values outside [0,1] mean the point is outside the quad.
    /// </summary>
    public static (double S, double T)? InverseBilinear(
        (double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d,
        (double X, double Y) p)
    {
        // P = A + s(B−A) + t(D−A) + s·t(A−B+C−D)
        (double X, double Y) e = (b.X - a.X, b.Y - a.Y);
        (double X, double Y) f = (d.X - a.X, d.Y - a.Y);
        (double X, double Y) g = (a.X - b.X + c.X - d.X, a.Y - b.Y + c.Y - d.Y);
        (double X, double Y) h = (p.X - a.X, p.Y - a.Y);

        static double Cross((double X, double Y) u, (double X, double Y) v) => u.X * v.Y - u.Y * v.X;

        var k2 = Cross(g, f);
        var k1 = Cross(e, f) + Cross(h, g);
        var k0 = Cross(h, e);

        double t;
        if (Math.Abs(k2) < 1e-15)
        {
            if (Math.Abs(k1) < 1e-18)
            {
                return null;
            }

            t = -k0 / k1;
        }
        else
        {
            var disc = k1 * k1 - 4 * k2 * k0;
            if (disc < 0)
            {
                return null;
            }

            var sq = Math.Sqrt(disc);
            t = (-k1 + sq) / (2 * k2);
            if (t is < 0 or > 1)
            {
                t = (-k1 - sq) / (2 * k2);
            }
        }

        // Recover s from whichever axis is better-conditioned.
        var denomX = e.X + g.X * t;
        var denomY = e.Y + g.Y * t;
        var s = Math.Abs(denomX) >= Math.Abs(denomY)
            ? (h.X - f.X * t) / denomX
            : (h.Y - f.Y * t) / denomY;
        return (s, t);
    }

    /// <summary>
    /// Renders one XYZ tile for the overlay, or null when the tile lies outside
    /// the overlay (MapLibre treats a 404 as an absent tile). Transparent where
    /// the warped overlay doesn't cover the pixel.
    /// </summary>
    public static byte[]? RenderTile(ImageOverlay o, string imagePath, int z, int x, int y, int tileSize = 256)
    {
        var merc = Corners(o).Select(c => Project(c.Lon, c.Lat)).ToArray();
        var (a, b, c, d) = (merc[0], merc[1], merc[2], merc[3]);
        double n = 1 << z;

        // Quick reject: tile bbox vs quad bbox (normalised Web-Mercator).
        double qMinX = merc.Min(m => m.X), qMaxX = merc.Max(m => m.X);
        double qMinY = merc.Min(m => m.Y), qMaxY = merc.Max(m => m.Y);
        double tx0 = x / n, ty0 = y / n, tx1 = (x + 1) / n, ty1 = (y + 1) / n;
        if (tx1 < qMinX || tx0 > qMaxX || ty1 < qMinY || ty0 > qMaxY)
        {
            return null;
        }

        using var src = SKBitmap.Decode(imagePath);
        if (src is null)
        {
            return null;
        }

        int w = src.Width, h = src.Height;
        using var tile = new SKBitmap(tileSize, tileSize, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var any = false;
        for (var py = 0; py < tileSize; py++)
        {
            var wy = (y + (py + 0.5) / tileSize) / n;
            for (var px = 0; px < tileSize; px++)
            {
                var wx = (x + (px + 0.5) / tileSize) / n;
                var uv = InverseBilinear(a, b, c, d, (wx, wy));
                if (uv is not { } st || st.S < 0 || st.S > 1 || st.T < 0 || st.T > 1)
                {
                    continue;
                }

                var sx = Math.Clamp((int)(st.S * w), 0, w - 1);
                var sy = Math.Clamp((int)(st.T * h), 0, h - 1);
                tile.SetPixel(px, py, src.GetPixel(sx, sy));
                any = true;
            }
        }

        if (!any)
        {
            return null;
        }

        using var image = SKImage.FromBitmap(tile);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
