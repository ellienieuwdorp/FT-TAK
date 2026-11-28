namespace FrostTak.Application.Cot;

/// <summary>
/// One focus area: a bounding box or a circle.
/// bbox: A=south B=west C=north D=east · circle: A=lat B=lon C=radiusKm.
/// </summary>
public readonly record struct FocusArea(bool IsCircle, double A, double B, double C, double D)
{
    public static FocusArea Bbox(double south, double west, double north, double east) =>
        new(false, south, west, north, east);

    public static FocusArea Circle(double lat, double lon, double radiusKm) =>
        new(true, lat, lon, radiusKm, 0);

    public bool Contains(double lat, double lon)
    {
        if (!IsCircle)
        {
            return lat >= A && lat <= C && lon >= B && lon <= D;
        }

        // Haversine distance in km against the circle radius.
        const double EarthRadiusKm = 6371.0;
        var dLat = (lat - A) * Math.PI / 180;
        var dLon = (lon - B) * Math.PI / 180;
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(A * Math.PI / 180) * Math.Cos(lat * Math.PI / 180) *
                Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return EarthRadiusKm * 2 * Math.Asin(Math.Sqrt(h)) <= C;
    }
}

/// <summary>
/// The server-wide focus-area snapshot, kept in sync by the focus-area plugin
/// (start/settings change push the configured areas; plugin stop disables).
/// Consulted on the EGRESS path — the TAK-client fan-out in
/// <c>CotStreamConnection</c> — so positioned events outside every area are not
/// transmitted to connected ATAK clients. Ingest filtering stays with the
/// plugin's <c>ShouldIngest</c>; this state exists because the fan-out cannot
/// call into the plugin host. The snapshot list is swapped atomically, so the
/// hot fan-out path reads a consistent area set lock-free.
/// </summary>
public sealed class FocusAreaState
{
    private volatile IReadOnlyList<FocusArea> _areas = [];

    /// <summary>True when the plugin is running with at least one parsed area.</summary>
    public bool Enabled => _areas.Count > 0;

    /// <summary>Replace the active area set (empty = gate off).</summary>
    public void Update(IReadOnlyList<FocusArea> areas) => _areas = areas;

    /// <summary>Lift the gate entirely (plugin stopped/disabled).</summary>
    public void Disable() => _areas = [];

    /// <summary>True when the position is inside ANY active area.</summary>
    public bool Contains(double lat, double lon)
    {
        foreach (var area in _areas)
        {
            if (area.Contains(lat, lon))
            {
                return true;
            }
        }

        return false;
    }
}
