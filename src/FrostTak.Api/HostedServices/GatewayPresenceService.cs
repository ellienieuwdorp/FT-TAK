using System.Globalization;
using System.Text.Json.Nodes;
using FrostTak.Api.Security;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Domain.Access;
using FrostTak.Domain.Gateways;

namespace FrostTak.Api.HostedServices;

/// <summary>
/// Publishes every PLACED CoT Gateway (one with a numeric lat/lon in its
/// <see cref="Gateway.ConfigJson"/>) as a live marker on the <c>_gateways_</c>
/// channel, so operators subscribed to that channel see their edge daemons on
/// the map — GREEN while a gateway is online, GREY when it is degraded/offline.
///
/// Markers ride the normal CoT ingestion path (<see cref="IngestCotCommand"/>)
/// just like the AIS/ADS-B feeds: live-only (<c>Persist:false</c>, so the slow
/// 30 s re-emit never bloats the CoT history) and re-published every cycle with
/// a fresh time + a 5-minute stale, so a running gateway never ages off the map
/// but a deleted / un-placed one falls off within the stale window on its own.
/// </summary>
public sealed class GatewayPresenceService(
    ICommandHandler<IngestCotCommand, IngestResult> ingest,
    IAdminStore<Gateway> gateways,
    IAdminStore<Group> groups,
    IChannelRouting routing,
    ISystemClock clock,
    ILogger<GatewayPresenceService> logger)
    : BackgroundService
{
    /// <summary>Envelope source for the markers we publish (loop/audit guard).</summary>
    public const string SourceId = "server:gateway-presence";

    /// <summary>The channel the gateway markers publish into.</summary>
    public const string Channel = "_gateways_";

    public static readonly string[] OutChannels = [Channel];

    /// <summary>
    /// The CoT marker XML for a PLACED gateway (returns null when it has no
    /// location). Shared so the API can publish a marker IMMEDIATELY on place /
    /// heartbeat instead of waiting for the 30s timer — the thing that made
    /// "place on map" feel like it did nothing.
    /// </summary>
    public static string? BuildMarkerFor(Gateway g, DateTimeOffset now) =>
        TryLocation(g.ConfigJson, out var lat, out var lon) ? BuildMarker(g, lat, lon, now) : null;
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Stale = TimeSpan.FromMinutes(5);

    // Health windows MUST mirror GatewayEndpoints exactly: online ≤90 s,
    // degraded ≤24 h, otherwise offline (never-seen = unknown = not online).
    private static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan StaleWindow = TimeSpan.FromHours(24);

    // Marker colours. The web map (TakMap.jsx) draws the <fticon value="antenna"/>
    // glyph tinted to the <fticon color="…"/> CSS string; ATAK colours the same
    // marker from the standard <color argb="…"/> signed-int detail. We emit BOTH
    // so the one antenna marker renders green/grey on every surface.
    private const string OnlineHex = "#2ECC71";
    private const string OfflineHex = "#9AA5B1";
    private const int OnlineArgb = unchecked((int)0xFF2ECC71); // -13710223
    private const int OfflineArgb = unchecked((int)0xFF9AA5B1); // -6642255

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "Gateway presence publisher started ({Interval:0}s cadence) → channel {Channel}",
            Interval.TotalSeconds, Channel);

        await EnsureChannelAsync(stoppingToken);

        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                try
                {
                    await PublishAllAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Gateway presence cycle failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    // Make _gateways_ a real channel so operators can subscribe to it and ATAK
    // clients can select it — otherwise the channel-scoped markers are visible
    // to nobody. Mirrors how the AIS plugin provisions its feed channel.
    private async Task EnsureChannelAsync(CancellationToken ct)
    {
        if (await groups.GetAsync(Channel, ct) is not null)
        {
            return;
        }

        await groups.AddAsync(new Group
        {
            Id = Channel,
            Name = Channel,
            Type = "channel",
            Description = "CoT Gateway presence markers (managed by the server).",
            CreatedAt = clock.UtcNow,
        }, ct);
        await routing.RefreshAsync(ct);
        logger.LogInformation("Created channel {Channel} for gateway presence markers", Channel);
    }

    private async Task PublishAllAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var all = await gateways.ListAsync(ct);
        var published = 0;

        foreach (var g in all)
        {
            if (!TryLocation(g.ConfigJson, out var lat, out var lon))
            {
                continue; // not placed (lat/lon null/missing/non-numeric) → no marker
            }

            var xml = BuildMarker(g, lat, lon, now);
            // Live-only (Persist:false): presence re-emits are "now", not history.
            await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, OutChannels, Persist: false), ct);
            published++;
        }

        if (published > 0)
        {
            logger.LogDebug("Published {Count} gateway presence marker(s) to {Channel}", published, Channel);
        }
    }

    /// <summary>Build the gateway's CoT marker, coloured by live health.</summary>
    private static string BuildMarker(Gateway g, double lat, double lon, DateTimeOffset now)
    {
        var online = Health(g, now) == "online";
        var hex = online ? OnlineHex : OfflineHex;
        var argb = (online ? OnlineArgb : OfflineArgb).ToString(CultureInfo.InvariantCulture);

        var t = Stamp(now);
        var stale = Stamp(now + Stale);
        var callsign = string.IsNullOrWhiteSpace(g.Name) ? g.Id : g.Name;

        // Type MUST NOT match CotType.IsPresence (a-f-G-U* / a-f-G-E*), or the
        // marker is projected as an EUD and rendered as a plain affiliation dot
        // via the member path — which drops the <fticon> antenna + green/grey
        // colour. a-f-G-I-U-S (friendly ground installation) renders as a normal
        // marker, so the fticon glyph + colour win.
        return $"<event version=\"2.0\" uid=\"gateway-{X(g.Id)}\" type=\"a-f-G-I-U-S\" how=\"m-g\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{stale}\">" +
               $"<point lat=\"{N(lat)}\" lon=\"{N(lon)}\" hae=\"9999999\" ce=\"9999999\" le=\"9999999\"/>" +
               "<detail>" +
               $"<contact callsign=\"{X(callsign)}\"/>" +
               $"<fticon value=\"antenna\" color=\"{hex}\"/>" +
               $"<color argb=\"{argb}\"/>" +
               $"<remarks>{X(Remarks(g, now))}</remarks>" +
               "</detail></event>";
    }

    private static string Remarks(Gateway g, DateTimeOffset now)
    {
        var health = Health(g, now);
        var parts = new List<string> { $"Gateway {g.Name}", $"{g.Type} · {health}" };
        if (NodeCount(g.StatusJson) is { } nodes)
        {
            parts.Add($"{nodes} node{(nodes == 1 ? "" : "s")}");
        }

        if (g.LastHeartbeat is { } hb)
        {
            parts.Add($"last heartbeat {Stamp(hb)}");
        }

        return string.Join(" — ", parts);
    }

    // Exact mirror of GatewayEndpoints.Health.
    private static string Health(Gateway g, DateTimeOffset now)
    {
        if (g.LastHeartbeat is not { } hb)
        {
            return "unknown";
        }

        var age = now - hb;
        if (age <= OnlineWindow)
        {
            return "online";
        }

        return age <= StaleWindow ? "degraded" : "offline";
    }

    /// <summary>
    /// Read a finite numeric lat/lon pair from the gateway's parsed ConfigJson.
    /// Null/missing/non-numeric or out-of-range coordinates = "not placed".
    /// </summary>
    private static bool TryLocation(string? configJson, out double lat, out double lon)
    {
        lat = 0;
        lon = 0;
        if (string.IsNullOrWhiteSpace(configJson))
        {
            return false;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(configJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }

        if (ReadNumber(node?["lat"]) is not { } la || ReadNumber(node?["lon"]) is not { } lo)
        {
            return false;
        }

        if (!double.IsFinite(la) || !double.IsFinite(lo) ||
            la is < -90 or > 90 || lo is < -180 or > 180)
        {
            return false;
        }

        lat = la;
        lon = lo;
        return true;
    }

    /// <summary>Best-effort node count from the daemon's free-form StatusJson.</summary>
    private static int? NodeCount(string? statusJson)
    {
        if (string.IsNullOrWhiteSpace(statusJson))
        {
            return null;
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(statusJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }

        foreach (var key in (ReadOnlySpan<string>)["nodes", "nodeCount", "numNodes"])
        {
            if (node?[key] is not { } value)
            {
                continue;
            }

            if (value is JsonArray array)
            {
                return array.Count;
            }

            if (ReadNumber(value) is { } n)
            {
                return (int)n;
            }
        }

        return null;
    }

    private static double? ReadNumber(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            return null;
        }

        if (value.TryGetValue<double>(out var d))
        {
            return d;
        }

        return value.TryGetValue<string>(out var s)
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static string Stamp(DateTimeOffset ts) =>
        ts.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string N(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static string X(string value) => System.Security.SecurityElement.Escape(value) ?? "";
}
