using System.Globalization;
using System.Xml.Linq;

namespace FrostTak.Domain.Cot;

/// <summary>
/// Parses a Cursor-on-Target <c>&lt;event&gt;</c> XML document into a
/// <see cref="CotEvent"/>. Pure, dependency-free, and total: a malformed or
/// non-event document yields <c>null</c> rather than throwing, so a hostile or
/// buggy client cannot take down the ingestion loop.
/// </summary>
public static class CotXmlParser
{
    public static CotEvent? TryParse(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml))
        {
            return null;
        }

        XElement root;
        try
        {
            root = XElement.Parse(xml, LoadOptions.PreserveWhitespace);
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }

        if (root.Name.LocalName != "event")
        {
            return null;
        }

        var uid = (string?)root.Attribute("uid");
        var type = (string?)root.Attribute("type");
        if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(type))
        {
            return null; // uid and type are mandatory in CoT
        }

        var point = ParsePoint(root.Element("point"));
        var detail = root.Element("detail");
        var contact = detail?.Element("contact");
        var group = detail?.Element("__group");
        var takv = detail?.Element("takv");

        return new CotEvent
        {
            Uid = uid,
            Type = type,
            How = (string?)root.Attribute("how"),
            Time = ParseTime(root.Attribute("time")) ?? DateTimeOffset.UtcNow,
            Start = ParseTime(root.Attribute("start")) ?? DateTimeOffset.UtcNow,
            Stale = ParseTime(root.Attribute("stale")) ?? DateTimeOffset.UtcNow.AddMinutes(1),
            Point = point,
            Callsign = (string?)contact?.Attribute("callsign"),
            TeamName = (string?)group?.Attribute("name"),
            TeamRole = (string?)group?.Attribute("role"),
            Platform = (string?)takv?.Attribute("platform"),
            TakVersion = (string?)takv?.Attribute("version"),
            Device = (string?)takv?.Attribute("device"),
            Os = (string?)takv?.Attribute("os"),
            DetailXml = detail is null ? null : string.Concat(detail.Nodes()),
            RawXml = xml,
        };
    }

    private static CotPoint ParsePoint(XElement? point)
    {
        if (point is null)
        {
            return CotPoint.Unknown;
        }

        return new CotPoint(
            ParseDouble(point.Attribute("lat")),
            ParseDouble(point.Attribute("lon")),
            ParseDouble(point.Attribute("hae"), CotPoint.NoValue),
            ParseDouble(point.Attribute("ce"), CotPoint.NoValue),
            ParseDouble(point.Attribute("le"), CotPoint.NoValue));
    }

    private static double ParseDouble(XAttribute? attr, double fallback = 0) =>
        attr is not null && double.TryParse(attr.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : fallback;

    private static DateTimeOffset? ParseTime(XAttribute? attr) =>
        attr is not null && DateTimeOffset.TryParse(
            attr.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var ts)
            ? ts
            : null;
}
