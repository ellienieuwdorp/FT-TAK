using System.Globalization;
using FrostTak.Api.Events;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Messaging;
using FrostTak.Application.Options;
using FrostTak.Domain.Cot;
using FrostTak.Domain.Geofencing;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api.Geofencing;

/// <summary>
/// Server-side geofence monitoring — the capability stock TAK clients lack
/// (ATAK fences are device-local). Subscribes to the CoT bus, tests every
/// position report against the active fences, tracks each (fence, uid) in/out
/// state in memory, and on a boundary crossing records a COT EVENT and — when
/// the fence has alert groups — broadcasts a TAK emergency (<c>b-a-g</c>) CoT so
/// it lands on ATAK too. Fences are JSON-file backed and reloaded on change.
/// </summary>
public sealed class GeofenceEvaluatorService(
    ICotBroker broker,
    FtTakOptions options,
    ISystemClock clock,
    EventLog events,
    ICommandHandler<IngestCotCommand, IngestResult> ingest,
    ILogger<GeofenceEvaluatorService> logger) : BackgroundService
{
    private const string SourceId = "server:geofence";

    private readonly JsonFileRepository<Geofence> _store =
        new(Path.Combine(options.DataDir, "geofences", "geofences.json"));

    // (fenceId, uid) -> currently inside. Absent = outside/unknown.
    private readonly Dictionary<(string Fence, string Uid), bool> _state = new();

    public JsonFileRepository<Geofence> Store => _store;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var sub = broker.Subscribe();
        logger.LogInformation("Geofence evaluator started");
        try
        {
            await foreach (var env in sub.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await EvaluateAsync(env.Event, stoppingToken);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "geofence evaluation skipped {Uid}", env.Event.Uid);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    private async Task EvaluateAsync(CotEvent evt, CancellationToken ct)
    {
        // Only movable, located things cross fences: EUD positions and plugin
        // tracks (vessels/aircraft). Skip control, chat, shapes, 0/0 points.
        if (!evt.Point.IsValid || (evt.Point.Lat == 0 && evt.Point.Lon == 0) ||
            CotType.IsControl(evt.Type) || CotType.IsChat(evt.Type) ||
            evt.Type.StartsWith("u-d", StringComparison.Ordinal) ||
            evt.Type.StartsWith("b-a", StringComparison.Ordinal))
        {
            return;
        }

        var fences = _store.List().Where(f => f.Active).ToList();
        if (fences.Count == 0)
        {
            return;
        }

        var label = evt.Callsign ?? evt.Uid;
        foreach (var fence in fences)
        {
            var inside = fence.Contains(evt.Point.Lat, evt.Point.Lon);
            var key = (fence.Id, evt.Uid);
            var had = _state.TryGetValue(key, out var was) && was;
            _state[key] = inside;

            if (inside == had)
            {
                continue; // no transition
            }

            var entering = inside && !had;
            var exiting = !inside && had;

            // First sighting already-inside counts as an enter; first-outside is
            // silent (we only knew the object once it was already outside).
            if (exiting && !_state.ContainsKey(key))
            {
                continue;
            }

            var wants = fence.Trigger switch
            {
                "enter" => entering,
                "exit" => exiting,
                _ => true,
            };
            if (!wants)
            {
                continue;
            }

            var kind = entering ? "geofence-enter" : "geofence-exit";
            var verb = entering ? "entered" : "left";
            events.Record(kind, entering ? "warn" : "info",
                $"{label} {verb} geofence {fence.Name}",
                detail: $"{evt.Point.Lat:0.#####}, {evt.Point.Lon:0.#####}",
                uid: evt.Uid, lat: evt.Point.Lat, lon: evt.Point.Lon);
            logger.LogInformation("Geofence {Fence}: {Label} {Verb}", fence.Name, label, verb);

            if (fence.AlertGroups.Count > 0)
            {
                await BroadcastAlertAsync(fence, evt, verb, ct);
            }
        }
    }

    private async Task BroadcastAlertAsync(Geofence fence, CotEvent evt, string verb, CancellationToken ct)
    {
        // A b-a-g "geofence breached" emergency, scoped to the fence's alert
        // channels, so ATAK/WinTAK on those channels get a native alert too.
        var now = clock.UtcNow;
        var t = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var stale = now.AddMinutes(10).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var uid = $"GEOFENCE-{fence.Id}-{evt.Uid}";
        var callsign = $"{evt.Callsign ?? evt.Uid} {verb} {fence.Name}";
        var xml =
            $"<event version=\"2.0\" uid=\"{Esc(uid)}\" type=\"b-a-g\" how=\"m-g\" " +
            $"time=\"{t}\" start=\"{t}\" stale=\"{stale}\">" +
            $"<point lat=\"{Num(evt.Point.Lat)}\" lon=\"{Num(evt.Point.Lon)}\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
            $"<detail><contact callsign=\"{Esc(callsign)}\"/><link uid=\"{Esc(evt.Uid)}\" type=\"{Esc(evt.Type)}\" relation=\"p-p\"/>" +
            "<emergency type=\"Geo-fence Breached\">true</emergency></detail></event>";
        await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, fence.AlertGroups.ToList()), ct);
    }

    private static string Esc(string v) => System.Security.SecurityElement.Escape(v) ?? v;

    private static string Num(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
}
