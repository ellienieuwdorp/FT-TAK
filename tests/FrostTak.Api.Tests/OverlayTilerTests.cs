using FrostTak.Api.Import;

namespace FrostTak.Api.Tests;

/// <summary>
/// The pure warp maths behind draping image overlays on the DEM: Web-Mercator
/// projection, the four geographic corners of a box/rotated/quad overlay, and
/// the inverse-bilinear solve that maps a tile pixel back into the source image.
/// </summary>
public class OverlayTilerTests
{
    // Forward bilinear (the model InverseBilinear inverts): used for round-trips.
    private static (double X, double Y) Forward(
        (double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d,
        double s, double t)
    {
        var px = a.X + s * (b.X - a.X) + t * (d.X - a.X) + s * t * (a.X - b.X + c.X - d.X);
        var py = a.Y + s * (b.Y - a.Y) + t * (d.Y - a.Y) + s * t * (a.Y - b.Y + c.Y - d.Y);
        return (px, py);
    }

    [Fact]
    public void Project_maps_known_points()
    {
        var o = OverlayTiler.Project(0, 0);
        Assert.Equal(0.5, o.X, 9);
        Assert.Equal(0.5, o.Y, 9);
        Assert.Equal(0.0, OverlayTiler.Project(-180, 0).X, 9);
        Assert.Equal(1.0, OverlayTiler.Project(180, 0).X, 9);
        Assert.True(OverlayTiler.Project(0, 60).Y < 0.5); // north → smaller y
    }

    [Fact]
    public void Corners_of_an_axis_aligned_box_are_the_box_corners()
    {
        var o = new ImageOverlay { North = 50.96, South = 50.85, East = -1.30, West = -1.52, RotationDeg = 0 };
        var c = OverlayTiler.Corners(o); // TL,TR,BR,BL as (lon,lat)
        Assert.Equal((-1.52, 50.96), (Math.Round(c[0].Lon, 6), Math.Round(c[0].Lat, 6))); // TL = W,N
        Assert.Equal((-1.30, 50.96), (Math.Round(c[1].Lon, 6), Math.Round(c[1].Lat, 6))); // TR = E,N
        Assert.Equal((-1.30, 50.85), (Math.Round(c[2].Lon, 6), Math.Round(c[2].Lat, 6))); // BR = E,S
        Assert.Equal((-1.52, 50.85), (Math.Round(c[3].Lon, 6), Math.Round(c[3].Lat, 6))); // BL = W,S
    }

    [Fact]
    public void Corners_from_a_quad_pass_through_as_lon_lat()
    {
        var o = new ImageOverlay { Quad = [[52.0, 4.0], [52.0, 5.0], [51.0, 5.0], [51.0, 4.0]] };
        var c = OverlayTiler.Corners(o);
        Assert.Equal((4.0, 52.0), (c[0].Lon, c[0].Lat)); // TL
        Assert.Equal((5.0, 51.0), (c[2].Lon, c[2].Lat)); // BR
    }

    [Fact]
    public void InverseBilinear_solves_the_unit_square()
    {
        var uv = OverlayTiler.InverseBilinear((0, 0), (1, 0), (1, 1), (0, 1), (0.25, 0.75));
        Assert.NotNull(uv);
        Assert.Equal(0.25, uv!.Value.S, 9);
        Assert.Equal(0.75, uv.Value.T, 9);
    }

    [Fact]
    public void InverseBilinear_round_trips_on_a_sheared_quad()
    {
        (double X, double Y) a = (0.1, 0.2), b = (0.9, 0.05), c = (1.1, 1.0), d = (0.0, 0.8);
        foreach (var (s, t) in new[] { (0.3, 0.4), (0.2, 0.7), (0.8, 0.15), (0.5, 0.5) })
        {
            var p = Forward(a, b, c, d, s, t);
            var uv = OverlayTiler.InverseBilinear(a, b, c, d, p);
            Assert.NotNull(uv);
            Assert.Equal(s, uv!.Value.S, 6);
            Assert.Equal(t, uv.Value.T, 6);
        }
    }

    [Fact]
    public void InverseBilinear_flags_points_outside_the_quad()
    {
        var uv = OverlayTiler.InverseBilinear((0, 0), (1, 0), (1, 1), (0, 1), (1.5, 0.5));
        Assert.True(uv is null || uv.Value.S is < 0 or > 1 || uv.Value.T is < 0 or > 1);
    }
}
