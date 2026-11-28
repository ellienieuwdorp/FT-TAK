namespace FrostTak.Domain.Geofencing;

/// <summary>
/// A monitored region on the map. Server-side evaluation tests every position
/// report against active fences and raises an event when a tracked object
/// crosses the boundary — the capability stock TAK clients lack (ATAK geofences
/// are device-local). A fence is either a circle (centre + radius) or a polygon
/// (ordered vertices); <see cref="Trigger"/> selects which crossings fire.
/// </summary>
public sealed class Geofence
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary><c>circle</c> or <c>polygon</c>.</summary>
    public string Shape { get; set; } = "circle";

    // Circle
    public double CenterLat { get; set; }
    public double CenterLon { get; set; }
    public double RadiusMeters { get; set; }

    // Polygon: [[lat,lon], …] ring (not necessarily closed).
    public List<double[]> Vertices { get; set; } = [];

    /// <summary><c>enter</c>, <c>exit</c>, or <c>both</c> (default).</summary>
    public string Trigger { get; set; } = "both";

    /// <summary>
    /// When non-empty, only objects owned by a user in one of these channels/groups
    /// are evaluated; empty = watch everything on the map.
    /// </summary>
    public List<string> WatchGroups { get; set; } = [];

    /// <summary>Broadcast a TAK emergency (<c>b-a-g</c>) CoT to these channels on a breach.</summary>
    public List<string> AlertGroups { get; set; } = [];

    public bool Active { get; set; } = true;
    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Point-in-fence test (ray casting for polygons, great-circle for circles).</summary>
    public bool Contains(double lat, double lon)
    {
        if (string.Equals(Shape, "circle", StringComparison.OrdinalIgnoreCase))
        {
            return HaversineMeters(CenterLat, CenterLon, lat, lon) <= RadiusMeters;
        }

        // Ray casting on lon/lat. Adequate for the modest spans a geofence covers;
        // antimeridian-spanning fences are out of scope.
        var inside = false;
        var n = Vertices.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double yi = Vertices[i][0], xi = Vertices[i][1];
            double yj = Vertices[j][0], xj = Vertices[j][1];
            var intersects = yi > lat != yj > lat &&
                             lon < (xj - xi) * (lat - yi) / (yj - yi) + xi;
            if (intersects)
            {
                inside = !inside;
            }
        }

        return inside;
    }

    public static double HaversineMeters(double lat1, double lon1, double lat2, double lon2)
    {
        const double r = 6371000.0;
        var dLat = (lat2 - lat1) * Math.PI / 180.0;
        var dLon = (lon2 - lon1) * Math.PI / 180.0;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return r * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }
}
