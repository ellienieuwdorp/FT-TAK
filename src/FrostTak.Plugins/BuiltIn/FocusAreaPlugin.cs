using System.Globalization;
using FrostTak.Application.Cot;
using FrostTak.Plugins.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FrostTak.Plugins.BuiltIn;

/// <summary>
/// Built-in focus-area plugin: a server-wide geographic gate. Define one or
/// more areas (bounding boxes and/or circles); positioned events OUTSIDE every
/// area are dropped at ingest — before they are persisted, fanned out to TAK
/// clients, or shown on the web map. Catches plugin feeds (AIS, ADS-B) by
/// default, connected TAK devices too with the applyToEuds option, and every
/// other source with pluginSourcesOnly off. The plugin also keeps the
/// server-wide <see cref="FocusAreaState"/> in sync, whose ShouldDeliver gate
/// the TAK fan-out, the web SignalR broadcaster and the recent-CoT backfill
/// all consult to stop EGRESS of out-of-area events (events that pre-date the
/// gate, or arrived past a sources-scoped ingest filter). Disabling the
/// plugin lifts both gates.
/// </summary>
public sealed class FocusAreaPlugin : IFtPlugin, IPluginCotFilter
{
    private IPluginContext? _context;

    // Parsed settings snapshot, swapped atomically on start/settings change so
    // the hot ShouldIngest path never parses text.
    private volatile Config _config = new([], ["a-"], true, false);

    // status
    private long _dropped;
    private long _inspected;
    private volatile string? _lastDropped;
    private volatile string? _parseError;

    // Area geometry (bbox/circle + Contains) is the shared FocusArea record in
    // FrostTak.Application.Cot — one implementation for ingest and egress.
    private sealed record Config(
        IReadOnlyList<FocusArea> Areas, string[] TypePrefixes, bool PluginSourcesOnly, bool ApplyToEuds);

    public PluginManifest Manifest { get; } = new()
    {
        Id = "focus-area",
        Name = "Focus Area",
        Version = "1.0.0",
        Author = "Frost Technologies",
        Description = "Drops track events outside your area of operations at ingest — nothing outside the focus area reaches the map, including AIS/ADS-B feed traffic.",
        Settings =
        [
            new PluginSettingField("areas", "Focus areas (one per line)", "textarea",
                Placeholder: "bbox: 50.5, -2.0, 51.2, 0.5 # Harbour\ncircle: 50.9, -1.4, 75",
                Help: "bbox: south, west, north, east · circle: lat, lon, radiusKm. An optional name after a # labels the area in the web UI. Events inside ANY area are kept. Empty = gate off."),
            new PluginSettingField("typePrefixes", "Apply to CoT types (comma-separated prefixes)", "text",
                Default: "a-",
                Help: "a- covers all tracks (units, vessels, aircraft). Chat, alerts, and control traffic are never filtered unless you add their prefixes."),
            new PluginSettingField("pluginSourcesOnly", "Only filter plugin feeds (AIS, ADS-B, …)", "boolean",
                Default: "true",
                Help: "Off = also filter EVERY other source outside the area (connected devices, web markers, HTTP injects)."),
            new PluginSettingField("applyToEuds", "Also filter connected EUDs (devices)", "boolean",
                Default: "false",
                Help: "On = traffic FROM connected TAK devices is dropped outside the area too, and team-member "
                    + "PLI loses its stay-visible exemption on the map and TAK clients. Your own team disappears "
                    + "when they leave the area — leave off unless you mean it."),
        ],
    };

    public sealed class FocusAreaSettings
    {
        public string Areas { get; set; } = "";
        public string TypePrefixes { get; set; } = "a-";
        public bool PluginSourcesOnly { get; set; } = true;
        public bool ApplyToEuds { get; set; }
    }

    public async Task StartAsync(IPluginContext context, CancellationToken ct)
    {
        _context = context;
        Reload(context);
        await context.RegisterCotFilterAsync(this, ct);
    }

    public Task StopAsync(CancellationToken ct)
    {
        // The host removes the ingest filter when the plugin stops; the egress
        // gate is lifted explicitly so the fan-out stops filtering immediately.
        // Dropping the context keeps it lifted: the host relays settings saves
        // to stopped plugins too, and a Reload here would re-arm the egress
        // gate while the plugin reports stopped. The next StartAsync re-reads
        // the settings fresh.
        if (_context is { } context)
        {
            context.Services.GetRequiredService<FocusAreaState>().Disable();
            _context = null;
        }

        return Task.CompletedTask;
    }

    public Task OnSettingsChangedAsync(CancellationToken ct)
    {
        if (_context is { } context)
        {
            Reload(context);
        }

        return Task.CompletedTask;
    }

    public object? GetStatus() => new
    {
        areas = _config.Areas.Count,
        typePrefixes = _config.TypePrefixes,
        pluginSourcesOnly = _config.PluginSourcesOnly,
        applyToEuds = _config.ApplyToEuds,
        inspected = Interlocked.Read(ref _inspected),
        dropped = Interlocked.Read(ref _dropped),
        lastDropped = _lastDropped,
        parseError = _parseError,
    };

    /// <summary>
    /// Parse the areas textarea: one bbox/circle per line, full-line '#'
    /// comments skipped, an optional trailing "# name" label (display-only,
    /// shown by the web UI) stripped before number parsing.
    /// </summary>
    public static List<FocusArea> ParseAreaLines(string text, out string? error)
    {
        var areas = new List<FocusArea>();
        error = null;

        foreach (var raw in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0 || raw.StartsWith('#'))
            {
                continue;
            }

            var line = raw;
            var hash = line.IndexOf('#');
            if (hash > 0)
            {
                line = line[..hash].TrimEnd();
            }

            var isCircle = line.StartsWith("circle", StringComparison.OrdinalIgnoreCase);
            var isBbox = line.StartsWith("bbox", StringComparison.OrdinalIgnoreCase);
            var numbersPart = line.Contains(':') ? line[(line.IndexOf(':') + 1)..] : line;
            var parts = numbersPart.Split(',', StringSplitOptions.TrimEntries);

            if (isCircle && parts.Length == 3 &&
                TryNum(parts[0], out var lat) && TryNum(parts[1], out var lon) && TryNum(parts[2], out var radius) &&
                radius > 0)
            {
                areas.Add(FocusArea.Circle(lat, lon, radius));
            }
            else if ((isBbox || !isCircle) && parts.Length == 4 &&
                TryNum(parts[0], out var south) && TryNum(parts[1], out var west) &&
                TryNum(parts[2], out var north) && TryNum(parts[3], out var east) &&
                south <= north && west <= east)
            {
                areas.Add(FocusArea.Bbox(south, west, north, east));
            }
            else
            {
                error = $"Unparseable area line: \"{raw}\"";
            }
        }

        return areas;
    }

    private void Reload(IPluginContext context)
    {
        var settings = context.GetSettings<FocusAreaSettings>();
        var areas = ParseAreaLines(settings.Areas, out var error);

        var prefixes = settings.TypePrefixes
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        _config = new Config(areas, prefixes.Length > 0 ? prefixes : ["a-"], settings.PluginSourcesOnly, settings.ApplyToEuds);
        _parseError = error;

        // Mirror the parsed areas (and the EUD mode, which decides whether
        // presence reports keep their egress exemption) into the server-wide
        // egress state consulted by the TAK fan-out, the web SignalR
        // broadcaster and the recent-CoT backfill. An empty/unparseable area
        // list disables the egress gate too.
        context.Services.GetRequiredService<FocusAreaState>().Update(areas, settings.ApplyToEuds);

        context.Logger.LogInformation(
            "Focus area gate: {Areas} area(s), prefixes [{Prefixes}], pluginSourcesOnly={PluginOnly}, applyToEuds={Euds}",
            areas.Count, string.Join(' ', _config.TypePrefixes), settings.PluginSourcesOnly, settings.ApplyToEuds);
    }

    public bool ShouldIngest(FrostTak.Domain.Cot.CotEvent evt, string sourceId)
    {
        var config = _config;
        if (config.Areas.Count == 0)
        {
            return true; // gate off
        }

        if (!IsFilterableSource(sourceId, config.PluginSourcesOnly, config.ApplyToEuds))
        {
            return true;
        }

        var typed = false;
        foreach (var prefix in config.TypePrefixes)
        {
            if (evt.Type.StartsWith(prefix, StringComparison.Ordinal))
            {
                typed = true;
                break;
            }
        }

        if (!typed)
        {
            return true;
        }

        var lat = evt.Point.Lat;
        var lon = evt.Point.Lon;
        // No usable position (0,0 placeholders, unknown-position sentinels):
        // never drop — chat/presence shapes ride on placeholder points.
        if ((lat == 0 && lon == 0) || lat < -90 || lat > 90 || lon < -180 || lon > 180)
        {
            return true;
        }

        Interlocked.Increment(ref _inspected);
        foreach (var area in config.Areas)
        {
            if (area.Contains(lat, lon))
            {
                return true;
            }
        }

        Interlocked.Increment(ref _dropped);
        _lastDropped = $"{evt.Uid} ({evt.Type}) at {lat.ToString("0.###", CultureInfo.InvariantCulture)}, {lon.ToString("0.###", CultureInfo.InvariantCulture)} from {sourceId}";
        return false;
    }

    /// <summary>
    /// Which ingest sources the gate filters. Plugin feeds (<c>plugin:…</c>)
    /// always; connected TAK device streams (<c>tcp:…</c>/<c>tls:…</c>) when
    /// the EUD option is on; everything (web markers, HTTP injects, …) when
    /// pluginSourcesOnly is off.
    /// </summary>
    public static bool IsFilterableSource(string sourceId, bool pluginSourcesOnly, bool applyToEuds)
    {
        if (!pluginSourcesOnly)
        {
            return true;
        }

        if (sourceId.StartsWith("plugin:", StringComparison.Ordinal))
        {
            return true;
        }

        return applyToEuds &&
            (sourceId.StartsWith("tcp:", StringComparison.Ordinal) ||
             sourceId.StartsWith("tls:", StringComparison.Ordinal));
    }

    private static bool TryNum(string value, out double result) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
}
