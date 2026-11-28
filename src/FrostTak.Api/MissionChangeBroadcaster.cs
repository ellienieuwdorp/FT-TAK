using System.Globalization;
using FrostTak.Domain.Cot;
using FrostTak.Application.Messaging;
using FrostTak.Application.Ports;
using FrostTak.Application.Abstractions;

namespace FrostTak.Api;

/// <summary>
/// Pushes the <c>t-x-m-c</c> "mission change" control event to a mission's
/// subscribers whenever content is added or removed. This is what makes a
/// subscribed ATAK/iTAK refresh mission content immediately — the change
/// journal alone is only consulted on a manual re-sync. The event carries
/// <c>&lt;marti&gt;&lt;dest mission/&gt;</c>, so the stream fan-out delivers it
/// to subscribers only, and the SignalR broadcaster carries it to the web
/// (whose <c>t-x-m</c> handler refetches missions).
/// </summary>
internal static class MissionChangeBroadcaster
{
    public static async Task PushAsync(
        ICotBroker broker, ICotStore cotStore, ISystemClock clock,
        Domain.Missions.Mission mission, string changeType, string contentUid, string? authorUid,
        CancellationToken ct)
    {
        Domain.Cot.CotEvent? item = null;
        try
        {
            item = await cotStore.GetLatestByUidAsync(contentUid, ct);
        }
        catch (Exception)
        {
            // Enrichment only — the change still announces without details.
        }

        var xml = BuildChangeCot(mission, changeType, contentUid, authorUid ?? "server", clock.UtcNow, item);
        if (CotXmlParser.TryParse(xml) is { } evt)
        {
            await broker.PublishAsync(new CotEnvelope(evt, "server:mission-change"), ct);
        }
    }

    // OTS/TAK-shape change event: detail > mission[type=CHANGE] > MissionChanges
    // > MissionChange { contentUid, type, timestamp, details(type/callsign/location) }.
    private static string BuildChangeCot(
        Domain.Missions.Mission m, string changeType, string contentUid, string authorUid,
        DateTimeOffset now, Domain.Cot.CotEvent? item)
    {
        var t = Iso(now);
        var s = Iso(now + TimeSpan.FromSeconds(30));
        var tool = string.IsNullOrWhiteSpace(m.Tool) ? "public" : m.Tool;

        var details = "";
        if (item is not null)
        {
            var loc = $"<location lat=\"{Dbl(item.Point.Lat)}\" lon=\"{Dbl(item.Point.Lon)}\"/>";
            details =
                $"<details type=\"{X(item.Type)}\" callsign=\"{X(item.Callsign ?? "")}\">{loc}</details>";
        }

        return
            $"<event version=\"2.0\" uid=\"{Guid.NewGuid()}\" type=\"t-x-m-c\" how=\"h-g-i-g-o\" " +
            $"time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
            "<point lat=\"0\" lon=\"0\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
            "<detail>" +
            $"<mission type=\"CHANGE\" tool=\"{X(tool)}\" name=\"{X(m.Name)}\" guid=\"{X(m.Id)}\" authorUid=\"{X(authorUid)}\">" +
            "<MissionChanges><MissionChange>" +
            $"<contentUid>{X(contentUid)}</contentUid>" +
            $"<creatorUid>{X(authorUid)}</creatorUid>" +
            "<isFederatedChange>false</isFederatedChange>" +
            $"<missionName>{X(m.Name)}</missionName>" +
            $"<timestamp>{t}</timestamp>" +
            $"<type>{X(changeType)}</type>" +
            details +
            "</MissionChange></MissionChanges></mission>" +
            $"<marti><dest mission=\"{X(m.Name)}\"/></marti>" +
            "</detail></event>";
    }

    private static string Iso(DateTimeOffset ts) =>
        ts.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string Dbl(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    private static string X(string value) => System.Security.SecurityElement.Escape(value) ?? value;
}
