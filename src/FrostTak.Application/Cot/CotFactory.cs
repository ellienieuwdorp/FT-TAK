using System.Globalization;

namespace FrostTak.Application.Cot;

/// <summary>
/// Builds server-originated CoT XML documents (GeoChat from the web client,
/// click-to-place markers, delete taskings). The produced XML is fed through the
/// normal <see cref="IngestCotCommand"/> path, so it is persisted and fanned out
/// to every connected TAK client exactly like device-originated CoT.
/// </summary>
public static class CotFactory
{
    public const string AllChatRooms = "All Chat Rooms";

    /// <summary>An ATAK/iTAK-compatible GeoChat message (<c>b-t-f</c>).</summary>
    public static string BuildGeoChat(
        string senderUid, string senderCallsign, string text, DateTimeOffset now,
        string room = AllChatRooms, string? destCallsign = null, string? destUid = null)
    {
        var messageId = Guid.NewGuid().ToString();
        var t = Iso(now);
        var s = Iso(now + TimeSpan.FromDays(1));

        // Direct message: the chat id / uid1 is the recipient's uid (how ATAK
        // threads DMs), and a <marti><dest/> entry makes the stream fan-out
        // deliver to that client only. Address by BOTH callsign and uid when
        // known — a protobuf connection identifies by uid, and chat-derived
        // callsigns aren't always the device's self-reported one, so a
        // callsign-only dest can match no connection and the DM is withheld.
        var chatId = destUid ?? room;

        // ATAK's ChatMessageParser derives the SENDER uid from remarks@source:
        // it strips the known "BAO.F.ATAK." / "BAO.F.WinTAK." prefixes, but any
        // OTHER value is taken VERBATIM as the sender uid. A server-flavoured
        // prefix therefore yields a sender uid like "BAO.F.FT-TAK.<uid>" that
        // matches no contact, the __chat id == self-uid → sender-conversation
        // remap fails, and the DM lands in an unopenable thread — delivered on
        // the wire, never displayed. So the source claims the ATAK prefix; the
        // real uid survives the strip. The event uid's conversation segment is
        // the recipient's uid for the same reason (that is what a device-origin
        // DM carries there; ATAK's fallback conversation parse is uid.split[2]).
        var source = $"BAO.F.ATAK.{senderUid}";
        var uid = $"GeoChat.{senderUid}.{chatId}.{messageId}";
        var dests =
            (destCallsign is null ? "" : $"<dest callsign=\"{X(destCallsign)}\"/>") +
            (destUid is null ? "" : $"<dest uid=\"{X(destUid)}\"/>");
        var marti = dests.Length == 0 ? "" : $"<marti>{dests}</marti>";

        return $"<event version=\"2.0\" uid=\"{X(uid)}\" type=\"b-t-f\" how=\"h-g-i-g-o\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               "<point lat=\"0\" lon=\"0\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               "<detail>" +
               $"<__chat parent=\"RootContactGroup\" groupOwner=\"false\" messageId=\"{X(messageId)}\" " +
               $"chatroom=\"{X(room)}\" id=\"{X(chatId)}\" senderCallsign=\"{X(senderCallsign)}\">" +
               $"<chatgrp uid0=\"{X(senderUid)}\" uid1=\"{X(chatId)}\" id=\"{X(chatId)}\"/></__chat>" +
               $"<link uid=\"{X(senderUid)}\" type=\"a-f-G-U-C\" relation=\"p-p\"/>" +
               $"<remarks source=\"{X(source)}\" to=\"{X(chatId)}\" time=\"{t}\">{X(text)}</remarks>" +
               $"{marti}</detail></event>";
    }

    /// <summary>
    /// A GeoChat relayed FROM a mesh gateway (<c>b-t-f</c>), tagged with the
    /// origin gateway and the FrostTak channel its mesh index is bound to. The
    /// <c>fttak_gateway</c> marker lets the outbound relay avoid echoing the
    /// message back onto the SAME mesh it came from; <c>fttak_channel</c> lets
    /// it route to the SAME channel identity on OTHER gateways (index-to-index
    /// translation) and scope RBAC visibility. Built server-side (not on the
    /// daemon) so bridging policy, channel scoping and auditing live in one
    /// place. Position is optional (mesh nodes without a GPS fix send chat too).
    /// </summary>
    public static string BuildGatewayGeoChat(
        string senderUid, string senderCallsign, string text, DateTimeOffset now,
        string room, string gatewayId, string ftChannel, double lat, double lon, bool hasPos)
    {
        var messageId = Guid.NewGuid().ToString();
        var t = Iso(now);
        var s = Iso(now + TimeSpan.FromDays(1));
        var source = $"BAO.F.ATAK.{senderUid}";
        var uid = $"GeoChat.{senderUid}.{room}.{messageId}";
        var (plat, plon) = hasPos ? (lat, lon) : (0d, 0d);

        return $"<event version=\"2.0\" uid=\"{X(uid)}\" type=\"b-t-f\" how=\"h-g-i-g-o\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               $"<point lat=\"{N(plat)}\" lon=\"{N(plon)}\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               "<detail>" +
               $"<__chat parent=\"RootContactGroup\" groupOwner=\"false\" messageId=\"{X(messageId)}\" " +
               $"chatroom=\"{X(room)}\" id=\"{X(room)}\" senderCallsign=\"{X(senderCallsign)}\">" +
               $"<chatgrp uid0=\"{X(senderUid)}\" uid1=\"{X(room)}\" id=\"{X(room)}\"/></__chat>" +
               $"<link uid=\"{X(senderUid)}\" type=\"a-f-G-U-C\" relation=\"p-p\"/>" +
               $"<remarks source=\"{X(source)}\" to=\"{X(room)}\" time=\"{t}\">{X(text)}</remarks>" +
               $"<fttak_gateway id=\"{X(gatewayId)}\"/><fttak_channel name=\"{X(ftChannel)}\"/>" +
               "</detail></event>";
    }

    /// <summary>A map marker placed from the web client (default unknown ground atom).</summary>
    public static string BuildMarker(
        string uid, string type, string name, double lat, double lon, DateTimeOffset now, TimeSpan? staleAfter = null)
    {
        var t = Iso(now);
        var s = Iso(now + (staleAfter ?? TimeSpan.FromHours(24)));
        return $"<event version=\"2.0\" uid=\"{X(uid)}\" type=\"{X(type)}\" how=\"h-g-i-g-o\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               $"<point lat=\"{N(lat)}\" lon=\"{N(lon)}\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               $"<detail><contact callsign=\"{X(name)}\"/><archive/><precisionlocation geopointsrc=\"USER\" altsrc=\"???\"/></detail>" +
               "</event>";
    }

    /// <summary>
    /// An ATAK drawing shape (<c>u-d-f</c>): a vertex ring rendered as a closed
    /// polygon (ring closed by repeating the first point) or an open polyline.
    /// Colours are Android signed-ARGB ints, as ATAK stores them.
    /// </summary>
    public static string BuildShape(
        string uid, string name, IReadOnlyList<(double Lat, double Lon)> points,
        bool closed, int strokeArgb, int fillArgb, DateTimeOffset now, TimeSpan? staleAfter = null)
    {
        var t = Iso(now);
        var s = Iso(now + (staleAfter ?? TimeSpan.FromHours(24)));
        var centerLat = points.Average(p => p.Lat);
        var centerLon = points.Average(p => p.Lon);

        var links = new System.Text.StringBuilder();
        foreach (var (lat, lon) in points)
        {
            links.Append($"<link point=\"{N(lat)},{N(lon)}\"/>");
        }

        if (closed && points.Count > 2 &&
            (Math.Abs(points[0].Lat - points[^1].Lat) > 1e-9 || Math.Abs(points[0].Lon - points[^1].Lon) > 1e-9))
        {
            links.Append($"<link point=\"{N(points[0].Lat)},{N(points[0].Lon)}\"/>");
        }

        return $"<event version=\"2.0\" uid=\"{X(uid)}\" type=\"u-d-f\" how=\"h-e\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               $"<point lat=\"{N(centerLat)}\" lon=\"{N(centerLon)}\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               "<detail>" +
               links +
               $"<strokeColor value=\"{strokeArgb}\"/><strokeWeight value=\"3\"/>" +
               (closed ? $"<fillColor value=\"{fillArgb}\"/>" : "") +
               $"<contact callsign=\"{X(name)}\"/><labels_on value=\"true\"/><archive/>" +
               "</detail></event>";
    }

    /// <summary>A circle (<c>u-d-c-c</c>): centre point + radius in metres.</summary>
    public static string BuildCircle(
        string uid, string name, double lat, double lon, double radiusMeters,
        int strokeArgb, int fillArgb, DateTimeOffset now, TimeSpan? staleAfter = null)
    {
        var t = Iso(now);
        var s = Iso(now + (staleAfter ?? TimeSpan.FromHours(24)));
        return $"<event version=\"2.0\" uid=\"{X(uid)}\" type=\"u-d-c-c\" how=\"h-e\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               $"<point lat=\"{N(lat)}\" lon=\"{N(lon)}\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               "<detail>" +
               $"<shape><ellipse major=\"{N(radiusMeters)}\" minor=\"{N(radiusMeters)}\" angle=\"360\"/></shape>" +
               $"<strokeColor value=\"{strokeArgb}\"/><strokeWeight value=\"3\"/>" +
               $"<fillColor value=\"{fillArgb}\"/>" +
               $"<contact callsign=\"{X(name)}\"/><labels_on value=\"true\"/><archive/>" +
               "</detail></event>";
    }

    /// <summary>
    /// A rectangle (<c>u-d-r</c>): exactly four corner points, serialized the
    /// way ATAK's DrawingRectangle does — four <c>&lt;link point/&gt;</c>
    /// corners (NOT closed by repeating the first) plus a <c>&lt;tog&gt;</c>
    /// element. ATAK rejects/mangles u-d-r events with any other vertex count.
    /// </summary>
    public static string BuildRectangle(
        string uid, string name, IReadOnlyList<(double Lat, double Lon)> corners,
        int strokeArgb, int fillArgb, DateTimeOffset now, TimeSpan? staleAfter = null)
    {
        if (corners.Count != 4)
        {
            throw new ArgumentException("a u-d-r rectangle needs exactly 4 corners", nameof(corners));
        }

        var t = Iso(now);
        var s = Iso(now + (staleAfter ?? TimeSpan.FromHours(24)));
        var centerLat = corners.Average(p => p.Lat);
        var centerLon = corners.Average(p => p.Lon);

        var links = new System.Text.StringBuilder();
        foreach (var (lat, lon) in corners)
        {
            links.Append($"<link point=\"{N(lat)},{N(lon)}\"/>");
        }

        return $"<event version=\"2.0\" uid=\"{X(uid)}\" type=\"u-d-r\" how=\"h-e\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               $"<point lat=\"{N(centerLat)}\" lon=\"{N(centerLon)}\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               "<detail>" +
               links +
               $"<strokeColor value=\"{strokeArgb}\"/><strokeWeight value=\"3\"/>" +
               $"<fillColor value=\"{fillArgb}\"/>" +
               $"<contact callsign=\"{X(name)}\"/><tog enabled=\"0\"/><labels_on value=\"true\"/><archive/>" +
               "</detail></event>";
    }

    /// <summary>
    /// An ellipse (<c>u-d-c-e</c>): centre point plus
    /// <c>&lt;shape&gt;&lt;ellipse major minor angle/&gt;&lt;/shape&gt;</c>.
    /// ATAK quirk: for ellipses major/minor are the FULL axis lengths in metres
    /// (the circle type u-d-c-c stores the radius there instead), and angle is
    /// the major-axis heading in degrees clockwise from true north. Axes are
    /// normalised so major &gt;= minor (swapping rotates the heading by 90°),
    /// matching how ATAK keeps the displayed orientation stable.
    /// </summary>
    public static string BuildEllipse(
        string uid, string name, double lat, double lon,
        double majorAxisMeters, double minorAxisMeters, double angleDegrees,
        int strokeArgb, int fillArgb, DateTimeOffset now, TimeSpan? staleAfter = null)
    {
        if (minorAxisMeters > majorAxisMeters)
        {
            (majorAxisMeters, minorAxisMeters) = (minorAxisMeters, majorAxisMeters);
            angleDegrees += 90;
        }

        angleDegrees = ((angleDegrees % 360) + 360) % 360;

        var t = Iso(now);
        var s = Iso(now + (staleAfter ?? TimeSpan.FromHours(24)));
        return $"<event version=\"2.0\" uid=\"{X(uid)}\" type=\"u-d-c-e\" how=\"h-e\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               $"<point lat=\"{N(lat)}\" lon=\"{N(lon)}\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               "<detail>" +
               $"<shape><ellipse major=\"{N(majorAxisMeters)}\" minor=\"{N(minorAxisMeters)}\" angle=\"{N(angleDegrees)}\"/></shape>" +
               $"<strokeColor value=\"{strokeArgb}\"/><strokeWeight value=\"3\"/>" +
               $"<fillColor value=\"{fillArgb}\"/>" +
               $"<contact callsign=\"{X(name)}\"/><labels_on value=\"true\"/><archive/>" +
               "</detail></event>";
    }

    /// <summary>
    /// A video feed (<c>b-i-v</c>): a point event whose <c>__video</c> /
    /// <c>ConnectionEntry</c> detail makes ATAK register the feed in its video
    /// manager — the same shape ATAK devices use to share feeds with each other.
    /// The ConnectionEntry attributes mirror the <c>/Marti/vcm</c> feed elements
    /// 1:1 (path carries a leading slash, roverPort -1 when unset).
    /// </summary>
    public static string BuildVideoFeed(
        string uid, string alias, double lat, double lon, string url,
        string protocol, string address, int port, string path,
        int? roverPort, bool rtspReliable, int networkTimeout, int bufferTime,
        DateTimeOffset now, TimeSpan? staleAfter = null)
    {
        var t = Iso(now);
        var s = Iso(now + (staleAfter ?? TimeSpan.FromHours(24)));
        var p = "/" + path.TrimStart('/');
        return $"<event version=\"2.0\" uid=\"{X(uid)}\" type=\"b-i-v\" how=\"h-g-i-g-o\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               $"<point lat=\"{N(lat)}\" lon=\"{N(lon)}\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               "<detail>" +
               $"<contact callsign=\"{X(alias)}\"/>" +
               $"<__video uid=\"{X(uid)}\" url=\"{X(url)}\">" +
               $"<ConnectionEntry networkTimeout=\"{networkTimeout}\" uid=\"{X(uid)}\" path=\"{X(p)}\" " +
               $"protocol=\"{X(protocol)}\" bufferTime=\"{bufferTime}\" address=\"{X(address)}\" " +
               $"port=\"{port}\" roverPort=\"{roverPort ?? -1}\" rtspReliable=\"{(rtspReliable ? "1" : "0")}\" " +
               $"ignoreEmbeddedKLV=\"false\" alias=\"{X(alias)}\"/>" +
               "</__video>" +
               "<archive/>" +
               "</detail></event>";
    }

    /// <summary>
    /// A delete tasking (<c>t-x-d-d</c> + <c>__forcedelete</c>): ATAK removes the
    /// referenced UID from its map on receipt. <paramref name="name"/>/<paramref name="type"/>,
    /// when the caller has them in hand, ride along on the <c>link</c> element so the
    /// server's own EVENTS feed can show the deleted object's callsign/icon without a
    /// racy store lookup after the journal has already forgotten the uid.
    /// </summary>
    public static string BuildDelete(string targetUid, DateTimeOffset now, string? name = null, string? type = null)
    {
        var uid = Guid.NewGuid().ToString();
        var t = Iso(now);
        var s = Iso(now + TimeSpan.FromMinutes(10));
        var linkType = string.IsNullOrWhiteSpace(type) ? "none" : X(type);
        var nameAttr = string.IsNullOrWhiteSpace(name) ? "" : $" name=\"{X(name)}\"";
        return $"<event version=\"2.0\" uid=\"{X(uid)}\" type=\"t-x-d-d\" how=\"h-g-i-g-o\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               "<point lat=\"0\" lon=\"0\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               $"<detail><link uid=\"{X(targetUid)}\" relation=\"p-p\" type=\"{linkType}\"{nameAttr}/><__forcedelete/></detail>" +
               "</event>";
    }

    /// <summary>
    /// A CasEvac / MEDEVAC 9-line request (<c>b-r-f-h-c</c>): the fields land on
    /// a <c>&lt;_medevac_&gt;</c> detail element (ATAK opens its native 9-line on
    /// receipt). <paramref name="medevac"/> are the 9-line attributes (title,
    /// casevac, freq, urgent/priority/routine, hlz_marking, friendlies…).
    /// </summary>
    public static string BuildCasEvac(
        string uid, string title, double lat, double lon,
        IReadOnlyDictionary<string, string> medevac, string? senderUid, DateTimeOffset now)
    {
        var t = Iso(now);
        var s = Iso(now + TimeSpan.FromHours(24));
        var attrs = new System.Text.StringBuilder();
        attrs.Append(Attr("title", title));
        attrs.Append(Attr("casevac", "true"));
        attrs.Append(Attr("freq", "0"));
        foreach (var (k, v) in medevac)
        {
            if (k is "title" or "casevac" or "freq")
            {
                continue;
            }

            attrs.Append(Attr(k, v));
        }

        var link = senderUid is null ? "" : $"<link uid=\"{X(senderUid)}\" type=\"a-f-G-U-C\" relation=\"p-p\"/>";
        return $"<event version=\"2.0\" uid=\"{X(uid)}\" type=\"b-r-f-h-c\" how=\"h-g-i-g-o\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
               $"<point lat=\"{N(lat)}\" lon=\"{N(lon)}\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               $"<detail><_medevac_{attrs}/><contact callsign=\"{X(title)}\"/>{link}<remarks/></detail></event>";
    }

    private static string Attr(string name, string? value) =>
        value is null ? "" : $" {name}=\"{X(value)}\"";

    /// <summary>
    /// Re-issue a stored event for (re)broadcast: fresh time/start/stale, and —
    /// when <paramref name="destCallsign"/> is set — a Marti <c>&lt;dest&gt;</c>
    /// so the fan-out delivers it only to that contact.
    /// </summary>
    public static string Retarget(string rawXml, DateTimeOffset now, string? destCallsign = null, TimeSpan? staleAfter = null)
    {
        var evt = System.Xml.Linq.XElement.Parse(rawXml);
        evt.SetAttributeValue("time", Iso(now));
        evt.SetAttributeValue("start", Iso(now));
        evt.SetAttributeValue("stale", Iso(now + (staleAfter ?? TimeSpan.FromHours(24))));

        var detail = evt.Element("detail");
        if (detail is null)
        {
            detail = new System.Xml.Linq.XElement("detail");
            evt.Add(detail);
        }

        detail.Element("marti")?.Remove(); // never inherit a previous destination
        if (!string.IsNullOrWhiteSpace(destCallsign))
        {
            detail.Add(new System.Xml.Linq.XElement("marti",
                new System.Xml.Linq.XElement("dest",
                    new System.Xml.Linq.XAttribute("callsign", destCallsign))));
        }

        return evt.ToString(System.Xml.Linq.SaveOptions.DisableFormatting);
    }

    private static string Iso(DateTimeOffset ts) =>
        ts.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string N(double v) => v.ToString("0.0#######", CultureInfo.InvariantCulture);

    private static string X(string value) => System.Security.SecurityElement.Escape(value) ?? value;
}
