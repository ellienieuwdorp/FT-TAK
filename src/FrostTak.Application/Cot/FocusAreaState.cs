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
/// Consulted on every EGRESS path — the TAK-client fan-out in
/// <c>CotStreamConnection</c>, the web map's SignalR broadcaster, and the
/// <c>/api/cot/recent</c> backfill — so positioned events outside every area
/// are not delivered anywhere, including events persisted before the gate went
/// live. Ingest filtering stays with the plugin's <c>ShouldIngest</c>; this
/// state exists because the delivery paths cannot call into the plugin host.
/// The snapshot list is swapped atomically, so the hot paths read a consistent
/// area set lock-free.
/// </summary>
public sealed class FocusAreaState
{
    private volatile IReadOnlyList<FocusArea> _areas = [];
    private volatile bool _applyToEuds;

    /// <summary>True when the plugin is running with at least one parsed area.</summary>
    public bool Enabled => _areas.Count > 0;

    /// <summary>
    /// Mirrors the plugin's "also filter connected EUDs" setting: when true,
    /// presence reports (team-member PLI) lose their egress exemption and are
    /// geo-gated like any other track.
    /// </summary>
    public bool ApplyToEuds => _applyToEuds;

    /// <summary>Replace the active area set (empty = gate off).</summary>
    public void Update(IReadOnlyList<FocusArea> areas, bool applyToEuds)
    {
        _applyToEuds = applyToEuds;
        _areas = areas;
    }

    /// <summary>Lift the gate entirely (plugin stopped/disabled).</summary>
    public void Disable()
    {
        _areas = [];
        _applyToEuds = false;
    }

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

    /// <summary>
    /// The shared egress predicate: should this event be delivered to a map or
    /// client while the gate is live? Exemptions (never geo-gated):
    ///  · GeoChat (<c>b-t-f…</c>) — chat must always be delivered; it often
    ///    rides on placeholder points anyway.
    ///  · Emergencies — alert beacons (<c>b-a-…</c>, incl. 911 and geofence
    ///    breaches) and CasEvac 9-lines (<c>b-r-f-h-c</c>) must stay visible
    ///    everywhere REGARDLESS of position; hiding a distress call because
    ///    its sender left the area of operations would be dangerous.
    ///  · Control/negotiation (<c>t-x-…</c>) — connection plumbing, not SA data.
    ///  · Presence reports — team members stay visible outside the area,
    ///    UNLESS <see cref="ApplyToEuds"/> is on (then PLI is gated too).
    ///  · Positionless events — the 0/0 placeholder or out-of-range lat/lon;
    ///    no geometry to test, so fail open. Mirrors the plugin's ingest check.
    /// Callers add their own path-specific exemptions (the TAK fan-out skips
    /// this gate for &lt;dest&gt;-addressed direct messages).
    /// </summary>
    public bool ShouldDeliver(Domain.Cot.CotEvent evt)
    {
        if (!Enabled
            || Domain.Cot.CotType.IsChat(evt.Type)
            || Domain.Cot.CotType.IsAlert(evt.Type)
            || Domain.Cot.CotType.IsCasEvac(evt.Type)
            || evt.Type.StartsWith("t-x-", StringComparison.Ordinal)
            || (!_applyToEuds && Domain.Cot.CotType.IsPresence(evt.Type)))
        {
            return true;
        }

        var p = evt.Point;
        if (!p.IsValid || (p.Lat == 0 && p.Lon == 0))
        {
            return true;
        }

        return Contains(p.Lat, p.Lon);
    }
}
