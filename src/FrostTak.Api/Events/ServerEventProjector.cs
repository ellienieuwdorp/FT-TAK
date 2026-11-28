using FrostTak.Application.Messaging;
using FrostTak.Domain.Cot;

namespace FrostTak.Api.Events;

/// <summary>
/// Derives COT EVENTS from the fan-out bus: object deletions (<c>t-x-d-d</c>),
/// mission lifecycle (<c>t-x-m-n</c>/<c>t-x-m-d</c>), and emergency beacons
/// (<c>b-a-*</c>). Geofence crossings are recorded by the evaluator directly;
/// this covers the rest without threading an EventLog call through every CoT
/// producer. One broker subscription, same pattern as the typed-CoT projector.
/// </summary>
public sealed class ServerEventProjector(
    ICotBroker broker, EventLog events, ILogger<ServerEventProjector> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var sub = broker.Subscribe();
        try
        {
            await foreach (var env in sub.ReadAllAsync(stoppingToken))
            {
                try
                {
                    Project(env.Event);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "server-event projection skipped {Uid}", env.Event.Uid);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    private void Project(CotEvent evt)
    {
        var type = evt.Type;

        if (type.StartsWith("t-x-d-d", StringComparison.Ordinal))
        {
            // The deleted object's uid is on <detail><link uid=…>.
            var target = LinkUid(evt) ?? evt.Uid;
            events.Record("delete", "info", $"Object deleted: {target}", uid: target);
        }
        else if (type.StartsWith("t-x-m", StringComparison.Ordinal))
        {
            // Mission change control event — detail/mission/MissionChanges/change
            // carries CREATE_MISSION / ADD_CONTENT / REMOVE_CONTENT and the name.
            var (changeType, missionName) = MissionChange(evt);
            if (changeType is not null)
            {
                var pretty = changeType.Replace('_', ' ').ToLowerInvariant();
                events.Record("mission",
                    changeType.Contains("DELETE", StringComparison.OrdinalIgnoreCase) ? "warn" : "info",
                    $"Mission {pretty}: {missionName ?? evt.Callsign ?? evt.Uid}", uid: evt.Uid);
            }
        }
        else if (CotType.IsAlert(type) && !type.StartsWith("b-a-g", StringComparison.Ordinal))
        {
            // b-a-g is our own geofence alert (already logged by the evaluator);
            // other b-a-* are field emergencies (911/panic).
            var cancelled = type.StartsWith("b-a-o-can", StringComparison.Ordinal);
            events.Record("alert", cancelled ? "info" : "critical",
                cancelled ? $"Emergency cleared: {evt.Callsign ?? evt.Uid}"
                          : $"EMERGENCY: {evt.Callsign ?? evt.Uid}",
                detail: evt.Point.IsValid ? $"{evt.Point.Lat:0.#####}, {evt.Point.Lon:0.#####}" : null,
                uid: evt.Uid,
                lat: evt.Point.IsValid ? evt.Point.Lat : null,
                lon: evt.Point.IsValid ? evt.Point.Lon : null);
        }
    }

    private static (string? Type, string? Mission) MissionChange(CotEvent evt)
    {
        if (string.IsNullOrEmpty(evt.DetailXml))
        {
            return (null, null);
        }

        try
        {
            var detail = System.Xml.Linq.XElement.Parse($"<detail>{evt.DetailXml}</detail>");
            var change = detail.Descendants("change").FirstOrDefault();
            var type = change?.Element("type")?.Value
                       ?? change?.Attribute("type")?.Value
                       ?? detail.Descendants("mission").FirstOrDefault()?.Attribute("type")?.Value;
            var mission = change?.Element("missionName")?.Value
                          ?? detail.Descendants("mission").FirstOrDefault()?.Attribute("name")?.Value;
            return (type, mission);
        }
        catch (System.Xml.XmlException)
        {
            return (null, null);
        }
    }

    private static string? LinkUid(CotEvent evt)
    {
        if (string.IsNullOrEmpty(evt.DetailXml))
        {
            return null;
        }

        try
        {
            var detail = System.Xml.Linq.XElement.Parse($"<detail>{evt.DetailXml}</detail>");
            return detail.Element("link")?.Attribute("uid")?.Value;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }
}
