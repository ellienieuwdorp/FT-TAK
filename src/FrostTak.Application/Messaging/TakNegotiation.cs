using System.Globalization;
using System.Xml.Linq;
using FrostTak.Domain.Cot;

namespace FrostTak.Application.Messaging;

/// <summary>
/// The TAK Protocol v1 negotiation control messages (per the ATAK takproto
/// spec) and the keep-alive ping. A streaming connection starts in XML (v0);
/// the server announces <c>t-x-takp-v</c>, the client requests with
/// <c>t-x-takp-q</c>, the server confirms with <c>t-x-takp-r</c>, then both
/// switch to protobuf framing.
/// </summary>
public static class TakNegotiation
{
    public const string VersionSupportType = "t-x-takp-v";
    public const string VersionRequestType = "t-x-takp-q";
    public const string VersionResponseType = "t-x-takp-r";
    public const string PingType = "t-x-c-t";
    public const string PongType = "t-x-c-t-r";

    /// <summary>Server → client announcement that protobuf v1 is supported.</summary>
    public static string BuildVersionSupport(DateTimeOffset now, int version = 1) =>
        ControlEvent(VersionSupportType, "TAKProtocol-Support", now, TimeSpan.FromSeconds(10),
            $"<TakControl><TakProtocolSupport version=\"{version}\"/></TakControl>");

    /// <summary>Server → client acceptance/denial of the requested version.</summary>
    public static string BuildVersionResponse(DateTimeOffset now, bool ok) =>
        ControlEvent(VersionResponseType, "TAKProtocol-Response", now, TimeSpan.FromSeconds(10),
            $"<TakControl><TakResponse status=\"{(ok ? "true" : "false")}\"/></TakControl>");

    /// <summary>Server → client keep-alive reply to a <c>t-x-c-t</c> ping.</summary>
    public static string BuildPong(CotEvent ping, DateTimeOffset now) =>
        ControlEvent(PongType, $"{ping.Uid}-pong", now, TimeSpan.FromSeconds(10), null);

    public static bool IsPing(CotEvent evt) => evt.Type == PingType;

    /// <summary>The protocol version a <c>t-x-takp-q</c> request selects, or null.</summary>
    public static int? GetRequestedVersion(CotEvent evt)
    {
        if (evt.Type != VersionRequestType || string.IsNullOrEmpty(evt.DetailXml))
        {
            return null;
        }

        try
        {
            var detail = XElement.Parse($"<detail>{evt.DetailXml}</detail>");
            var request = detail.Element("TakControl")?.Element("TakRequest");
            var version = (string?)request?.Attribute("version");
            return int.TryParse(version, out var v) ? v : null;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string ControlEvent(string type, string uid, DateTimeOffset now, TimeSpan stale, string? detail)
    {
        var t = Iso(now);
        var s = Iso(now + stale);
        var detailXml = detail is null ? "" : $"<detail>{detail}</detail>";
        return $"<event version=\"2.0\" uid=\"{uid}\" type=\"{type}\" how=\"h-g-i-g-o\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               "<point lat=\"0\" lon=\"0\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               $"{detailXml}</event>";
    }

    private static string Iso(DateTimeOffset ts) =>
        ts.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
