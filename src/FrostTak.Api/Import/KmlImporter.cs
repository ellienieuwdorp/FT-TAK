using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using FrostTak.Application.Cot;
using FrostTak.Application.Abstractions;

namespace FrostTak.Api.Import;

/// <summary>One geo feature parsed out of a KML/KMZ, ready to ingest as CoT.</summary>
public sealed record KmlFeature(string Kind, string Name, string CotXml, double Lat, double Lon);

/// <summary>
/// A KML GroundOverlay — a georeferenced image (satellite chip, chart scan,
/// drone ortho) draped over a LatLonBox, optionally rotated (deg CCW).
/// <see cref="Href"/> names the image inside the KMZ (or an external URL).
/// </summary>
public sealed record KmlGroundOverlay(
    string Name, string Href, double North, double South, double East, double West, double Rotation);

/// <summary>
/// Parses KML (and KMZ — a zipped KML) into CoT so Google-Earth / ATAK overlays
/// render on the map and flow through missions like any other CoT. Points become
/// markers, LineStrings routes, Polygons drawing shapes. Namespace-agnostic
/// (matches by local element name) so it copes with the KML 2.2 namespace or none.
/// </summary>
public static class KmlImporter
{
    /// <summary>True when the bytes look like a KMZ (zip) rather than raw KML.</summary>
    public static bool IsKmz(byte[] bytes) => bytes.Length > 1 && bytes[0] == 'P' && bytes[1] == 'K';

    /// <summary>Pull the primary KML document text out of a KMZ archive.</summary>
    public static string? ExtractKml(byte[] kmz)
    {
        using var zip = new ZipArchive(new MemoryStream(kmz), ZipArchiveMode.Read);
        var entry = zip.GetEntry("doc.kml")
            ?? zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".kml", StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return null;
        }

        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    /// <summary>Every Placemark in the KML as a CoT-ready feature.</summary>
    public static List<KmlFeature> Parse(string kml, ISystemClock clock)
    {
        var features = new List<KmlFeature>();
        XElement root;
        try
        {
            root = XElement.Parse(kml);
        }
        catch (System.Xml.XmlException)
        {
            return features;
        }

        var now = clock.UtcNow;
        var n = 0;
        foreach (var pm in Descendants(root, "Placemark"))
        {
            var name = Child(pm, "name")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                name = $"KML {++n}";
            }

            var color = StyleColor(root, pm);
            var uidBase = $"KML-{Slug(name)}-{now.ToUnixTimeMilliseconds()}-{features.Count}";

            // Point
            var point = Descendants(pm, "Point").FirstOrDefault();
            if (point is not null && ParseCoords(Child(point, "coordinates")?.Value) is { Count: > 0 } pts)
            {
                var (lat, lon) = pts[0];
                features.Add(new KmlFeature("point", name,
                    CotFactory.BuildMarker(uidBase, "a-u-G", name, lat, lon, now), lat, lon));
                continue;
            }

            // Polygon (outer ring)
            var ring = Descendants(pm, "LinearRing").FirstOrDefault();
            if (ring is not null && ParseCoords(Child(ring, "coordinates")?.Value) is { Count: > 2 } poly)
            {
                features.Add(new KmlFeature("polygon", name,
                    CotFactory.BuildShape(uidBase, name, poly, closed: true, color, color & 0x40FFFFFF, now),
                    poly.Average(p => p.Lat), poly.Average(p => p.Lon)));
                continue;
            }

            // LineString → open shape
            var line = Descendants(pm, "LineString").FirstOrDefault();
            if (line is not null && ParseCoords(Child(line, "coordinates")?.Value) is { Count: > 1 } path)
            {
                features.Add(new KmlFeature("line", name,
                    CotFactory.BuildShape(uidBase, name, path, closed: false, color, 0, now),
                    path.Average(p => p.Lat), path.Average(p => p.Lon)));
            }
        }

        return features;
    }

    // KML coordinates: "lon,lat[,alt]" tuples separated by whitespace.
    private static List<(double Lat, double Lon)> ParseCoords(string? text)
    {
        var result = new List<(double, double)>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        foreach (var tuple in text.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = tuple.Split(',');
            if (parts.Length >= 2
                && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat))
            {
                result.Add((lat, lon));
            }
        }

        return result;
    }

    // KML colour is aabbggrr hex; CoT wants argb. Default: TAK yellow.
    private static int StyleColor(XElement root, XElement placemark)
    {
        var color = Descendants(placemark, "color").FirstOrDefault()?.Value;
        if (string.IsNullOrWhiteSpace(color) || color.Length < 8
            || !uint.TryParse(color[..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var abgr))
        {
            return unchecked((int)0xFFFFFF00);
        }

        var a = (abgr >> 24) & 0xFF;
        var b = (abgr >> 16) & 0xFF;
        var g = (abgr >> 8) & 0xFF;
        var r = abgr & 0xFF;
        return unchecked((int)((a << 24) | (r << 16) | (g << 8) | b));
    }

    /// <summary>Every GroundOverlay (image + LatLonBox) in the KML.</summary>
    public static List<KmlGroundOverlay> GroundOverlays(string kml)
    {
        var overlays = new List<KmlGroundOverlay>();
        XElement root;
        try
        {
            root = XElement.Parse(kml);
        }
        catch (System.Xml.XmlException)
        {
            return overlays;
        }

        var n = 0;
        foreach (var go in Descendants(root, "GroundOverlay"))
        {
            var box = Descendants(go, "LatLonBox").FirstOrDefault();
            var href = Descendants(go, "href").FirstOrDefault()?.Value?.Trim();
            if (box is null || string.IsNullOrWhiteSpace(href))
            {
                continue;
            }

            double Num(string name, double fallback = double.NaN) =>
                double.TryParse(Child(box, name)?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                    ? v
                    : fallback;

            var north = Num("north");
            var south = Num("south");
            var east = Num("east");
            var west = Num("west");
            if (double.IsNaN(north) || double.IsNaN(south) || double.IsNaN(east) || double.IsNaN(west))
            {
                continue;
            }

            var name = Child(go, "name")?.Value?.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                name = $"Image overlay {++n}";
            }

            overlays.Add(new KmlGroundOverlay(name, href, north, south, east, west, Num("rotation", 0)));
        }

        return overlays;
    }

    /// <summary>The bytes of a named entry inside a KMZ, or null.</summary>
    public static byte[]? ExtractEntry(byte[] kmz, string href)
    {
        using var zip = new ZipArchive(new MemoryStream(kmz), ZipArchiveMode.Read);
        var entry = zip.GetEntry(href)
            ?? zip.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName.Replace('\\', '/'), href.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase));
        if (entry is null)
        {
            return null;
        }

        using var ms = new MemoryStream();
        entry.Open().CopyTo(ms);
        return ms.ToArray();
    }

    private static IEnumerable<XElement> Descendants(XElement root, string local) =>
        root.Descendants().Where(e => e.Name.LocalName == local);

    private static XElement? Child(XElement parent, string local) =>
        parent.Elements().FirstOrDefault(e => e.Name.LocalName == local);

    private static string Slug(string s) =>
        new string(s.Where(c => char.IsLetterOrDigit(c)).Take(16).ToArray());
}
