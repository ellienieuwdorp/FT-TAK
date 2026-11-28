using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Atakmap.Commoncommo.Protobuf.V1;
using FrostTak.Application.Messaging;
using FrostTak.Domain.Cot;
using Google.Protobuf;
using DomainCotEvent = FrostTak.Domain.Cot.CotEvent;
using ProtoCotEvent = Atakmap.Commoncommo.Protobuf.V1.CotEvent;

namespace FrostTak.Infrastructure.TakProto;

/// <summary>
/// Maps between the domain <see cref="DomainCotEvent"/> and the generated TAK
/// Protocol v1 <c>TakMessage</c>. Decoding rebuilds a valid <c>&lt;event&gt;</c>
/// document (typed detail fields rendered back to XML and merged with
/// <c>xmlDetail</c>) so a protobuf-origin event can still fan out to XML clients.
/// Encoding keeps the whole original detail in <c>xmlDetail</c> — spec-valid and
/// lossless — rather than splitting into typed fields.
/// </summary>
public sealed class TakProtocolCodec : ITakProtocolCodec
{
    public byte[] EncodeTakMessage(DomainCotEvent evt)
    {
        var proto = new ProtoCotEvent
        {
            Type = evt.Type,
            Uid = evt.Uid,
            How = evt.How ?? "",
            SendTime = (ulong)evt.Time.ToUnixTimeMilliseconds(),
            StartTime = (ulong)evt.Start.ToUnixTimeMilliseconds(),
            StaleTime = (ulong)evt.Stale.ToUnixTimeMilliseconds(),
            Lat = evt.Point.Lat,
            Lon = evt.Point.Lon,
            Hae = evt.Point.Hae,
            Ce = evt.Point.Ce,
            Le = evt.Point.Le,
        };

        var detail = BuildProtoDetail(evt.DetailXml);
        if (detail is not null)
        {
            proto.Detail = detail;
        }

        return new TakMessage { CotEvent = proto }.ToByteArray();
    }

    /// <summary>
    /// Split the raw <c>&lt;detail&gt;</c> into the TAK protobuf's typed fields
    /// (contact, __group, takv, status, track, precisionlocation) with the
    /// remainder kept verbatim in <c>xmlDetail</c>. Real clients (notably
    /// TAKAware) establish a *contact* only from the typed <c>Contact</c> field,
    /// so dumping everything into <c>xmlDetail</c> makes a relayed EUD show as a
    /// bare marker instead of a contact.
    /// </summary>
    private static Detail? BuildProtoDetail(string? detailXml)
    {
        if (string.IsNullOrEmpty(detailXml))
        {
            return null;
        }

        XElement root;
        try
        {
            root = XElement.Parse($"<detail>{detailXml}</detail>");
        }
        catch (System.Xml.XmlException)
        {
            return new Detail { XmlDetail = detailXml }; // unparseable — preserve verbatim
        }

        var detail = new Detail();
        var leftover = new StringBuilder();

        foreach (var el in root.Elements())
        {
            switch (el.Name.LocalName)
            {
                case "contact":
                    detail.Contact = new Contact { Callsign = A(el, "callsign"), Endpoint = A(el, "endpoint") };
                    break;
                case "__group":
                    detail.Group = new Group { Name = A(el, "name"), Role = A(el, "role") };
                    break;
                case "takv":
                    detail.Takv = new Takv
                    {
                        Device = A(el, "device"), Platform = A(el, "platform"),
                        Os = A(el, "os"), Version = A(el, "version"),
                    };
                    break;
                case "status" when uint.TryParse(A(el, "battery"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var battery):
                    detail.Status = new Status { Battery = battery };
                    break;
                case "track":
                    detail.Track = new Track { Speed = ParseDouble(A(el, "speed")), Course = ParseDouble(A(el, "course")) };
                    break;
                case "precisionlocation":
                    detail.PrecisionLocation = new PrecisionLocation { Geopointsrc = A(el, "geopointsrc"), Altsrc = A(el, "altsrc") };
                    break;
                default:
                    leftover.Append(el.ToString(SaveOptions.DisableFormatting));
                    break;
            }
        }

        if (leftover.Length > 0)
        {
            detail.XmlDetail = leftover.ToString();
        }

        return detail;
    }

    private static string A(XElement el, string name) => (string?)el.Attribute(name) ?? "";

    private static double ParseDouble(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    public DomainCotEvent? DecodeTakMessage(byte[] payload)
    {
        TakMessage message;
        try
        {
            message = TakMessage.Parser.ParseFrom(payload);
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }

        var c = message.CotEvent;
        if (c is null)
        {
            return null; // control-only frame (e.g. TakControl), no CoT
        }

        var time = FromMs(c.SendTime);
        var start = FromMs(c.StartTime);
        var stale = FromMs(c.StaleTime);
        var detailInner = BuildDetailXml(c.Detail);

        return new DomainCotEvent
        {
            Uid = c.Uid,
            Type = c.Type,
            How = NullIfEmpty(c.How),
            Time = time,
            Start = start,
            Stale = stale,
            Point = new CotPoint(c.Lat, c.Lon, c.Hae, c.Ce, c.Le),
            Callsign = NullIfEmpty(c.Detail?.Contact?.Callsign),
            TeamName = NullIfEmpty(c.Detail?.Group?.Name),
            TeamRole = NullIfEmpty(c.Detail?.Group?.Role),
            Platform = NullIfEmpty(c.Detail?.Takv?.Platform),
            Device = NullIfEmpty(c.Detail?.Takv?.Device),
            Os = NullIfEmpty(c.Detail?.Takv?.Os),
            TakVersion = NullIfEmpty(c.Detail?.Takv?.Version),
            // Device/Os also carried on takv (above) for the fleet view.
            DetailXml = detailInner.Length == 0 ? null : detailInner,
            RawXml = BuildEventXml(c, time, start, stale, detailInner),
        };
    }

    private static string BuildDetailXml(Detail? d)
    {
        if (d is null)
        {
            return "";
        }

        var sb = new StringBuilder();
        if (d.Contact is { } ct)
        {
            sb.Append("<contact").Append(Attr("endpoint", ct.Endpoint)).Append(Attr("callsign", ct.Callsign)).Append("/>");
        }

        if (d.Group is { } g)
        {
            sb.Append("<__group").Append(Attr("name", g.Name)).Append(Attr("role", g.Role)).Append("/>");
        }

        if (d.Takv is { } tv)
        {
            sb.Append("<takv").Append(Attr("device", tv.Device)).Append(Attr("platform", tv.Platform))
              .Append(Attr("os", tv.Os)).Append(Attr("version", tv.Version)).Append("/>");
        }

        if (d.Status is { } st)
        {
            sb.Append($"<status battery=\"{st.Battery}\"/>");
        }

        if (d.Track is { } tr)
        {
            sb.Append($"<track speed=\"{Dbl(tr.Speed)}\" course=\"{Dbl(tr.Course)}\"/>");
        }

        if (d.PrecisionLocation is { } pl)
        {
            sb.Append("<precisionlocation").Append(Attr("geopointsrc", pl.Geopointsrc)).Append(Attr("altsrc", pl.Altsrc)).Append("/>");
        }

        if (!string.IsNullOrEmpty(d.XmlDetail))
        {
            sb.Append(d.XmlDetail);
        }

        return sb.ToString();
    }

    private static string BuildEventXml(ProtoCotEvent c, DateTimeOffset time, DateTimeOffset start, DateTimeOffset stale, string detailInner)
    {
        var detail = detailInner.Length == 0 ? "" : $"<detail>{detailInner}</detail>";
        return $"<event version=\"2.0\" uid=\"{Esc(c.Uid)}\" type=\"{Esc(c.Type)}\" how=\"{Esc(c.How)}\" " +
               $"time=\"{Iso(time)}\" start=\"{Iso(start)}\" stale=\"{Iso(stale)}\">" +
               $"<point lat=\"{Dbl(c.Lat)}\" lon=\"{Dbl(c.Lon)}\" hae=\"{Dbl(c.Hae)}\" ce=\"{Dbl(c.Ce)}\" le=\"{Dbl(c.Le)}\"/>" +
               $"{detail}</event>";
    }

    private static DateTimeOffset FromMs(ulong ms) => DateTimeOffset.FromUnixTimeMilliseconds((long)ms);

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private static string Attr(string name, string? value) =>
        string.IsNullOrEmpty(value) ? "" : $" {name}=\"{Esc(value)}\"";

    private static string Dbl(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Iso(DateTimeOffset ts) =>
        ts.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string Esc(string? s) =>
        string.IsNullOrEmpty(s) ? "" : s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
