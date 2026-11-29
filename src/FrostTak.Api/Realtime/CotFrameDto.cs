using System.Globalization;
using System.Xml.Linq;
using FrostTak.Domain.Cot;

namespace FrostTak.Api.Realtime;

/// <summary>
/// Compact CoT projection for the web map (camelCase JSON over SignalR/REST).
/// Shape/drawing events (<c>u-d-*</c>, routes <c>b-m-r</c>) additionally carry
/// their geometry — the <c>&lt;link point=".."/&gt;</c> ring and ARGB colours —
/// and atoms carry the ATAK iconset path when present, so the web client can
/// render the same polygons/routes/icons ATAK shows.
/// </summary>
public sealed record CotFrameDto(
    string Uid,
    string Type,
    string Affiliation,
    string? Callsign,
    string? TeamName,
    string? TeamRole,
    double Lat,
    double Lon,
    double Hae,
    DateTimeOffset Time,
    DateTimeOffset Stale,
    IReadOnlyList<double[]>? Points,
    int? StrokeColor,
    int? FillColor,
    double? CircleRadius,
    string? IconsetPath,
    string? Icon = null,
    string? IconColor = null,
    IReadOnlyCollection<string>? Channels = null,
    double? EllipseMajor = null,
    double? EllipseMinor = null,
    double? EllipseAngle = null,
    double? Course = null,
    double? Speed = null)
{
    /// <summary>Project with the channels the sender published into (for the web channel filter).</summary>
    public static CotFrameDto From(CotEvent e, IReadOnlyCollection<string>? channels) =>
        From(e) with { Channels = channels is { Count: > 0 } ? channels : null };

    public static CotFrameDto From(CotEvent e)
    {
        IReadOnlyList<double[]>? points = null;
        int? stroke = null, fill = null;
        double? radius = null;
        double? ellipseMajor = null, ellipseMinor = null, ellipseAngle = null;
        string? iconsetPath = null;
        string? icon = null;
        string? iconColor = null;
        double? course = null;
        double? speed = null;

        if (!string.IsNullOrEmpty(e.DetailXml))
        {
            try
            {
                var detail = XElement.Parse($"<detail>{e.DetailXml}</detail>");

                // Drawing shapes + routes: the vertex ring travels as link points.
                if (e.Type.StartsWith("u-d", StringComparison.Ordinal) ||
                    e.Type.StartsWith("b-m-r", StringComparison.Ordinal))
                {
                    var ring = detail.Elements("link")
                        .Select(l => (string?)l.Attribute("point"))
                        .Where(p => p is not null)
                        .Select(ParsePoint)
                        .Where(p => p is not null)
                        .Select(p => p!)
                        .ToList();
                    if (ring.Count > 0)
                    {
                        points = ring;
                    }

                    stroke = ParseColor(detail.Element("strokeColor"));
                    fill = ParseColor(detail.Element("fillColor"));

                    // <shape><ellipse major minor angle/>: ATAK quirk — for
                    // circles (u-d-c-c) major/minor hold the RADIUS in metres,
                    // but for ellipses (u-d-c-e) they hold the FULL axis length
                    // and angle is the heading in degrees clockwise from true
                    // north. All three travel raw; the client decides by type.
                    var ellipse = detail.Element("shape")?.Element("ellipse");
                    if (ellipse is not null)
                    {
                        ellipseMajor = ParseDouble(ellipse.Attribute("major"));
                        ellipseMinor = ParseDouble(ellipse.Attribute("minor"));
                        ellipseAngle = ParseDouble(ellipse.Attribute("angle"));
                        radius = ellipseMajor; // u-d-c-c: major == minor == radius
                    }
                }

                iconsetPath = (string?)detail.Element("usericon")?.Attribute("iconsetpath");
                // Feed icon hint (AIS/ADS-B plugins): dot | vessel | aircraft,
                // with an optional colour override.
                icon = (string?)detail.Element("fticon")?.Attribute("value");
                iconColor = (string?)detail.Element("fticon")?.Attribute("color");
                // Motion vector (degrees true / m/s) — orients 3D models.
                var track = detail.Element("track");
                course = ParseDouble(track?.Attribute("course"));
                speed = ParseDouble(track?.Attribute("speed"));
            }
            catch (System.Xml.XmlException)
            {
                // malformed detail — frame still renders as a plain point
            }
        }

        return new CotFrameDto(
            e.Uid,
            e.Type,
            e.Affiliation.ToString(),
            e.Callsign,
            e.TeamName,
            e.TeamRole,
            e.Point.Lat,
            e.Point.Lon,
            e.Point.Hae,
            e.Time,
            e.Stale,
            points,
            stroke,
            fill,
            radius,
            iconsetPath,
            icon,
            iconColor)
        {
            EllipseMajor = ellipseMajor,
            EllipseMinor = ellipseMinor,
            EllipseAngle = ellipseAngle,
            Course = course,
            Speed = speed,
        };
    }

    private static double[]? ParsePoint(string? raw)
    {
        // "lat,lon[,hae]"
        var parts = (raw ?? "").Split(',');
        if (parts.Length < 2 ||
            !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon))
        {
            return null;
        }

        return [lat, lon];
    }

    private static double? ParseDouble(XAttribute? attr) =>
        double.TryParse((string?)attr, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : null;

    private static int? ParseColor(XElement? el) =>
        int.TryParse((string?)el?.Attribute("value"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v
            : null;
}
