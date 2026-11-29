using FrostTak.Application.Messaging;
using FrostTak.Application.Ports;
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
    ICotBroker broker, EventLog events, ICotStore store, ILogger<ServerEventProjector> logger) : BackgroundService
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
                    await ProjectAsync(env.Event, stoppingToken);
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

    private async Task ProjectAsync(CotEvent evt, CancellationToken ct)
    {
        var type = evt.Type;

        if (type.StartsWith("t-x-d-d", StringComparison.Ordinal))
        {
            await ProjectDeleteAsync(evt, ct);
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

    /// <summary>
    /// Resolves the delete event's title/icon. The deleting caller (web markers/
    /// video/casevac) stamps name+type onto the <c>link</c> element itself — no
    /// race, since it reads the journal before scrubbing it. A device-originated
    /// delete carries neither, so fall back to the journal: those deletes never
    /// scrub the uid from the store, so the lookup is safe at any time.
    /// </summary>
    private async Task ProjectDeleteAsync(CotEvent evt, CancellationToken ct)
    {
        var (linkUid, name, cotType) = DeleteLink(evt);
        var target = linkUid ?? evt.Uid;

        if (name is null || cotType is null)
        {
            var latest = await store.GetLatestByUidAsync(target, ct);
            name ??= latest?.Callsign;
            cotType ??= latest?.Type;
        }

        var label = string.IsNullOrWhiteSpace(name) ? target : name;
        events.Record("delete", "info", $"Object deleted: {label}", uid: target, cotType: cotType);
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

    private static (string? Uid, string? Name, string? Type) DeleteLink(CotEvent evt)
    {
        if (string.IsNullOrEmpty(evt.DetailXml))
        {
            return (null, null, null);
        }

        try
        {
            var detail = System.Xml.Linq.XElement.Parse($"<detail>{evt.DetailXml}</detail>");
            var link = detail.Element("link");
            var linkType = link?.Attribute("type")?.Value;
            return (
                link?.Attribute("uid")?.Value,
                link?.Attribute("name")?.Value,
                string.IsNullOrEmpty(linkType) || linkType == "none" ? null : linkType);
        }
        catch (System.Xml.XmlException)
        {
            return (null, null, null);
        }
    }
}
