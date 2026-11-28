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
/// Active fences are also published to every TAK client as CoT drawing shapes
/// (circle <c>u-d-c-c</c>, polygon <c>u-d-f</c>) so ATAK renders the rings —
/// re-emitted live-only every few minutes, removed via <c>t-x-d-d</c>.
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

    // Fence shapes on TAK clients: re-emit cadence and stale. Live-only frames
    // (Persist: false, like the AIS re-emit loop) — a newly connected ATAK gets
    // the rings within one cycle, and each re-emit refreshes stale before the
    // previous frame greys out. Short stale so a missed delete self-heals.
    private const int RepublishSeconds = 300;
    private static readonly TimeSpan ShapeStale = TimeSpan.FromMinutes(15);

    // Amber, matching the web MapDrawTools overlay (#f59e0b). ATAK stores shape
    // colours as Android signed-ARGB ints; ~15% alpha fill.
    private const int FenceStroke = unchecked((int)0xFFF59E0B);
    private const int FenceFill = 0x26F59E0B;

    private readonly JsonFileRepository<Geofence> _store =
        new(Path.Combine(options.DataDir, "geofences", "geofences.json"));

    // Per-user web zone-alert opt-ins (sound + popup in the web client). Lives
    // here so the endpoints reach it without a Program.cs registration.
    private readonly JsonFileRepository<ZoneNotify> _notify =
        new(Path.Combine(options.DataDir, "geofences", "notify.json"));

    // (fenceId, uid) -> currently inside. Absent = outside/unknown.
    private readonly Dictionary<(string Fence, string Uid), bool> _state = new();

    // Fence ids currently drawn on client maps; serialises publish cycles so an
    // endpoint-triggered republish can't interleave with the periodic loop.
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private readonly HashSet<string> _publishedFences = new(StringComparer.Ordinal);

    public JsonFileRepository<Geofence> Store => _store;

    public JsonFileRepository<ZoneNotify> NotifyStore => _notify;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var publishLoop = Task.Run(() => PublishLoopAsync(stoppingToken), CancellationToken.None);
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

        await publishLoop;
    }

    /// <summary>
    /// Push the current fence set to TAK clients now. Called by the CRUD
    /// endpoints after any mutation so ATAK maps track create/update/delete
    /// without waiting for the next periodic cycle. Fire-and-forget: the
    /// endpoint response must not ride on the TAK fan-out.
    /// </summary>
    public void Republish()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await PublishFencesAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "geofence republish failed");
            }
        });
    }

    private async Task PublishLoopAsync(CancellationToken ct)
    {
        // Let the stream layer finish starting before the first broadcast.
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PublishFencesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "geofence publish cycle failed");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(RepublishSeconds), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task PublishFencesAsync(CancellationToken ct)
    {
        await _publishGate.WaitAsync(ct);
        try
        {
            var now = clock.UtcNow;
            var active = _store.List().Where(f => f.Active).ToList();
            var activeIds = active.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);

            // Fences that were on client maps but are now inactive or deleted:
            // force-delete so the ring vanishes instead of lingering till stale.
            foreach (var gone in _publishedFences.Where(id => !activeIds.Contains(id)).ToList())
            {
                var del = CotFactory.BuildDelete($"geofence-{gone}", now);
                await ingest.HandleAsync(new IngestCotCommand(del, SourceId, null, Persist: false), ct);
                _publishedFences.Remove(gone);
                logger.LogInformation("Geofence shape geofence-{Id} removed from TAK clients", gone);
            }

            foreach (var fence in active)
            {
                var uid = $"geofence-{fence.Id}"; // stable per fence → re-emits update in place
                string xml;
                double boundingM;
                if (string.Equals(fence.Shape, "circle", StringComparison.OrdinalIgnoreCase))
                {
                    xml = CotFactory.BuildCircle(uid, fence.Name, fence.CenterLat, fence.CenterLon,
                        fence.RadiusMeters, FenceStroke, FenceFill, now, ShapeStale);
                    boundingM = fence.RadiusMeters;
                }
                else
                {
                    var ring = fence.Vertices.Where(v => v.Length >= 2)
                        .Select(v => (Lat: v[0], Lon: v[1])).ToList();
                    if (ring.Count < 3)
                    {
                        continue; // malformed polygon — nothing drawable
                    }

                    xml = CotFactory.BuildShape(uid, fence.Name, ring, closed: true,
                        FenceStroke, FenceFill, now, ShapeStale);
                    // Half the bbox diagonal ≈ the ring's circumscribed radius.
                    boundingM = Haversine(ring.Min(p => p.Lat), ring.Min(p => p.Lon),
                        ring.Max(p => p.Lat), ring.Max(p => p.Lon)) / 2;
                }

                // ATAK's Geo Fence tool only lists shapes carrying a
                // <__geofence> detail — a bare drawing renders on the map but
                // the tool reports "no geofences found". With it, every device
                // monitors the zone natively (local audible alert on breach).
                var atakTrigger = fence.Trigger switch
                {
                    "enter" => "Entry",
                    "exit" => "Exit",
                    _ => "Both",
                };
                var gfDetail =
                    "<__geofence elevationMonitored=\"false\" minElevation=\"NaN\" maxElevation=\"NaN\" " +
                    $"monitor=\"All\" trigger=\"{atakTrigger}\" tracking=\"true\" boundingSphere=\"{Num(boundingM)}\"/>";
                xml = xml.Replace("</detail>", gfDetail + "</detail>");

                // Broadcast to everyone (null OutChannels = __ANON__). Deliberately
                // NOT scoped by WatchGroups/AlertGroups: those route breach alerts,
                // not fence visibility — operators on any channel should see where
                // the fences are even when breaches only alert a subset.
                await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, null, Persist: false), ct);
                _publishedFences.Add(fence.Id);
                logger.LogInformation("Published geofence shape {Uid} ({Name}, {Shape}) to TAK clients",
                    uid, fence.Name, fence.Shape);
            }
        }
        finally
        {
            _publishGate.Release();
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

    private static double Haversine(double aLat, double aLon, double bLat, double bLon)
    {
        const double R = 6371000;
        double ToRad(double x) => x * Math.PI / 180;
        var dLat = ToRad(bLat - aLat);
        var dLon = ToRad(bLon - aLon);
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(ToRad(aLat)) * Math.Cos(ToRad(bLat)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Sqrt(h));
    }
}
