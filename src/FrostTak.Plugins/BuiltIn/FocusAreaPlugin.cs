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
/// clients, or shown on the web map. Catches plugin feeds (AIS, ADS-B) and,
/// optionally, every other source too. The plugin also keeps the server-wide
/// <see cref="FocusAreaState"/> in sync, which the TAK fan-out consults to
/// stop EGRESS of out-of-area events to connected ATAK clients (events that
/// pre-date the gate, or arrived past a pluginSourcesOnly ingest filter).
/// Disabling the plugin lifts both gates.
/// </summary>
public sealed class FocusAreaPlugin : IFtPlugin, IPluginCotFilter
{
    private IPluginContext? _context;

    // Parsed settings snapshot, swapped atomically on start/settings change so
    // the hot ShouldIngest path never parses text.
    private volatile Config _config = new([], ["a-"], true);

    // status
    private long _dropped;
    private long _inspected;
    private volatile string? _lastDropped;
    private volatile string? _parseError;

    // Area geometry (bbox/circle + Contains) is the shared FocusArea record in
    // FrostTak.Application.Cot — one implementation for ingest and egress.
    private sealed record Config(IReadOnlyList<FocusArea> Areas, string[] TypePrefixes, bool PluginSourcesOnly);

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
                Placeholder: "bbox: 50.5, -2.0, 51.2, 0.5\ncircle: 50.9, -1.4, 75",
                Help: "bbox: south, west, north, east · circle: lat, lon, radiusKm. Events inside ANY area are kept. Empty = gate off."),
            new PluginSettingField("typePrefixes", "Apply to CoT types (comma-separated prefixes)", "text",
                Default: "a-",
                Help: "a- covers all tracks (units, vessels, aircraft). Chat, alerts, and control traffic are never filtered unless you add their prefixes."),
            new PluginSettingField("pluginSourcesOnly", "Only filter plugin feeds (AIS, ADS-B, …)", "boolean",
                Default: "true",
                Help: "Off = also filter real devices and web markers outside the area. Your own team's PLI is dropped too — leave on unless you mean it."),
        ],
    };

    public sealed class FocusAreaSettings
    {
        public string Areas { get; set; } = "";
        public string TypePrefixes { get; set; } = "a-";
        public bool PluginSourcesOnly { get; set; } = true;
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
        if (_context is { } context)
        {
            context.Services.GetRequiredService<FocusAreaState>().Disable();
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
        inspected = Interlocked.Read(ref _inspected),
        dropped = Interlocked.Read(ref _dropped),
        lastDropped = _lastDropped,
        parseError = _parseError,
    };

    private void Reload(IPluginContext context)
    {
        var settings = context.GetSettings<FocusAreaSettings>();
        var areas = new List<FocusArea>();
        string? error = null;

        foreach (var raw in settings.Areas.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0 || raw.StartsWith('#'))
            {
                continue;
            }

            var isCircle = raw.StartsWith("circle", StringComparison.OrdinalIgnoreCase);
            var isBbox = raw.StartsWith("bbox", StringComparison.OrdinalIgnoreCase);
            var numbersPart = raw.Contains(':') ? raw[(raw.IndexOf(':') + 1)..] : raw;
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

        var prefixes = settings.TypePrefixes
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        _config = new Config(areas, prefixes.Length > 0 ? prefixes : ["a-"], settings.PluginSourcesOnly);
        _parseError = error;

        // Mirror the parsed areas into the server-wide egress state so the TAK
        // fan-out (CotStreamConnection) can gate deliveries while the plugin is
        // running. An empty/unparseable area list disables the egress gate too.
        context.Services.GetRequiredService<FocusAreaState>().Update(areas);

        context.Logger.LogInformation(
            "Focus area gate: {Areas} area(s), prefixes [{Prefixes}], pluginSourcesOnly={PluginOnly}",
            areas.Count, string.Join(' ', _config.TypePrefixes), settings.PluginSourcesOnly);
    }

    public bool ShouldIngest(FrostTak.Domain.Cot.CotEvent evt, string sourceId)
    {
        var config = _config;
        if (config.Areas.Count == 0)
        {
            return true; // gate off
        }

        if (config.PluginSourcesOnly && !sourceId.StartsWith("plugin:", StringComparison.Ordinal))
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

    private static bool TryNum(string value, out double result) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);
}
