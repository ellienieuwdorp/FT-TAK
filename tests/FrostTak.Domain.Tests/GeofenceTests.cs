using FrostTak.Domain.Geofencing;
using Xunit;

namespace FrostTak.Domain.Tests;

public class GeofenceTests
{
    [Fact]
    public void Circle_contains_point_within_radius()
    {
        var fence = new Geofence
        {
            Shape = "circle", CenterLat = 52.3676, CenterLon = 4.9041, RadiusMeters = 1000,
        };

        Assert.True(fence.Contains(52.3680, 4.9050));  // ~100 m — inside
        Assert.False(fence.Contains(52.3900, 4.9500)); // ~3.5 km — outside
    }

    [Fact]
    public void Polygon_ray_cast_classifies_inside_and_outside()
    {
        var fence = new Geofence
        {
            Shape = "polygon",
            Vertices = [[0, 0], [0, 1], [1, 1], [1, 0]], // unit square
        };

        Assert.True(fence.Contains(0.5, 0.5));
        Assert.False(fence.Contains(2, 2));
        Assert.False(fence.Contains(-0.5, 0.5));
    }

    [Fact]
    public void Haversine_distance_is_metres()
    {
        // 1 degree of latitude ≈ 111 km.
        var d = Geofence.HaversineMeters(0, 0, 1, 0);
        Assert.InRange(d, 110_000, 112_000);
    }
}
