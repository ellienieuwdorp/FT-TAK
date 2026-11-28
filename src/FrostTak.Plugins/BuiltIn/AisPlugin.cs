using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Messaging;
using FrostTak.Plugins.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FrostTak.Plugins.BuiltIn;

/// <summary>
/// Built-in AIS feed plugin: ensures the <c>_AIS_</c> channel exists, streams live
/// vessel position reports from aisstream.io (free API key) and publishes each
/// vessel as a surface-track CoT into that channel — so only EUDs subscribed to
/// the AIS channel receive the traffic. A demo mode fabricates a few moving
/// vessels for verification without an API key.
/// </summary>
public sealed class AisPlugin : IFtPlugin
{
    private const string SourceId = "plugin:ais";
    private const string StreamUrl = "wss://stream.aisstream.io/v0/stream";

    private IPluginContext? _context;
    private CancellationTokenSource? _cts;
    private Task? _runTask;

    // status
    private volatile bool _connected;
    private long _messagesReceived;
    private DateTimeOffset? _lastMessageAt;
    private volatile string? _lastError;
    private readonly Dictionary<long, DateTimeOffset> _lastSentByMmsi = [];

    // Reconnect backoff: doubles per failure with ±10% jitter. Normal network
    // drops cap at 60 s; auth/subscription rejections (the {"error":...} path)
    // cap at 300 s — retrying a bad key fast is pointless.
    private const int NetworkBackoffCapSeconds = 60;
    private const int RejectionBackoffCapSeconds = 300;
    private long _reconnectCount;
    private volatile int _lastBackoffSeconds;

    /// <summary>aisstream rejected the subscription (bad key, bad boxes) — not a transient network fault.</summary>
    private sealed class SubscriptionRejectedException(string message) : IOException(message);

    // Recent-position cache (newest-last, capped per vessel), keyed by MMSI. It
    // powers the periodic re-emit loop so a freshly-loaded web client refills the
    // whole fleet within one cycle instead of waiting for each vessel's next
    // (slow, sporadic) AIS push — the same "refill on reconnect" behaviour the
    // ADS-B plugin gets for free by re-polling its source every cycle.
    private const int MaxCachedPoints = 3;
    private const int ReemitSeconds = 20;
    private readonly Dictionary<long, CachedVessel> _cache = [];
    private Task? _reemitTask;

    private sealed class CachedVessel
    {
        public string Callsign = "";
        public double? SogKnots;
        public double? CogDegrees;
        public DateTimeOffset HeardAt;
        public readonly List<(double Lat, double Lon)> Points = new(MaxCachedPoints);
    }

    public PluginManifest Manifest { get; } = new()
    {
        Id = "ais",
        Name = "AIS Vessel Feed",
        Version = "1.0.0",
        Author = "Frost Technologies",
        Description = "Creates the _AIS_ channel and streams live ship positions (aisstream.io) into it as CoT surface tracks.",
        Settings =
        [
            new PluginSettingField("apiKey", "aisstream.io API key", "password",
                Help: "Free key from aisstream.io. Leave empty to run demo mode only."),
            new PluginSettingField("boundingBoxes", "Bounding boxes", "textarea",
                Placeholder: "[[[-90,-180],[90,180]]]",
                Help: "JSON list of [[lat1,lon1],[lat2,lon2]] boxes to subscribe to. Default is worldwide (high traffic)."),
            new PluginSettingField("channel", "Channel", "text", Default: "_AIS_",
                Help: "TAK channel the vessel tracks are published into (created automatically)."),
            new PluginSettingField("cotType", "CoT type", "text", Default: "a-n-S-X-M",
                Help: "CoT type for vessels. a-n-S-X-M = neutral surface merchant."),
            new PluginSettingField("staleMinutes", "Stale after (minutes)", "number", Default: "10"),
            new PluginSettingField("updateSecondsPerVessel", "Min seconds between updates per vessel", "number", Default: "15"),
            new PluginSettingField("mapIcon", "Map icon", "select", Default: "dot", Options: "dot,vessel,aircraft,symbol",
                Help: "How vessels render on the web map. dot = coloured dot · vessel = ship glyph · aircraft = plane · symbol = MIL-STD-2525."),
            new PluginSettingField("iconColor", "Icon colour", "text", Default: "#7CFC00",
                Help: "Hex colour for the dot/glyph, e.g. #7CFC00. Leave blank for the default affiliation colour."),
            new PluginSettingField("persistHistory", "Persist to history", "boolean", Default: "false",
                Help: "Off = live only (vessels show on the map but are NOT written to the CoT store — keeps the database small). On = keep a track history."),
            new PluginSettingField("demoMode", "Demo mode (simulated vessels, no key needed)", "boolean", Default: "false"),
        ],
    };

    public sealed class AisSettings
    {
        public string ApiKey { get; set; } = "";
        public string BoundingBoxes { get; set; } = "[[[-90,-180],[90,180]]]";
        public string Channel { get; set; } = "_AIS_";
        public string CotType { get; set; } = "a-n-S-X-M";
        public int StaleMinutes { get; set; } = 10;
        public int UpdateSecondsPerVessel { get; set; } = 15;
        public string MapIcon { get; set; } = "dot";
        public string IconColor { get; set; } = "#7CFC00";
        public bool PersistHistory { get; set; }
        public bool DemoMode { get; set; }
    }

    public async Task StartAsync(IPluginContext context, CancellationToken ct)
    {
        _context = context;
        if (_cts is not null)
        {
            return; // already running — never orphan a loop
        }

        await EnsureChannelAsync(context, ct);

        var cts = new CancellationTokenSource();
        var token = cts.Token; // locals: immune to field mutation races
        _cts = cts;
        _runTask = Task.Run(() => RunAsync(token), CancellationToken.None);
        _reemitTask = Task.Run(() => ReemitLoopAsync(token), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        // Atomically detach so overlapping stops can never double-dispose or
        // orphan a loop whose CTS reference was overwritten.
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null)
        {
            return;
        }

        var task = Interlocked.Exchange(ref _runTask, null);
        var reemit = Interlocked.Exchange(ref _reemitTask, null);
        await cts.CancelAsync();
        if (task is not null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(5), ct); }
            catch { /* best-effort shutdown */ }
        }

        if (reemit is not null)
        {
            try { await reemit.WaitAsync(TimeSpan.FromSeconds(5), ct); }
            catch { /* best-effort shutdown */ }
        }

        cts.Dispose();
        _connected = false;
        lock (_lastSentByMmsi) { _lastSentByMmsi.Clear(); }
        lock (_cache) { _cache.Clear(); }
    }

    public async Task OnSettingsChangedAsync(CancellationToken ct)
    {
        // Settings affect the subscription itself — restart the stream loop.
        if (_context is { } context)
        {
            await StopAsync(ct);
            await StartAsync(context, ct);
        }
    }

    public object? GetStatus() => new
    {
        connected = _connected,
        messagesReceived = Interlocked.Read(ref _messagesReceived),
        vesselsTracked = VesselCount(),
        cachedVessels = CachedCount(),
        lastMessageAt = _lastMessageAt,
        lastError = _lastError,
        reconnectCount = Interlocked.Read(ref _reconnectCount),
        lastBackoffSeconds = _lastBackoffSeconds,
    };

    private int CachedCount()
    {
        lock (_cache) { return _cache.Count; }
    }

    private int VesselCount()
    {
        // "Tracked" means heard within the stale window — and pruning here keeps
        // the throttle map from growing without bound on a worldwide feed.
        var staleMinutes = Math.Max(1, _context?.GetSettings<AisSettings>().StaleMinutes ?? 10);
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(staleMinutes);
        lock (_lastSentByMmsi)
        {
            foreach (var mmsi in _lastSentByMmsi.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
            {
                _lastSentByMmsi.Remove(mmsi);
            }

            return _lastSentByMmsi.Count;
        }
    }

    private async Task EnsureChannelAsync(IPluginContext context, CancellationToken ct)
    {
        var settings = context.GetSettings<AisSettings>();
        var name = string.IsNullOrWhiteSpace(settings.Channel) ? "_AIS_" : settings.Channel.Trim();
        var groups = context.Services.GetRequiredService<IAdminStore<Domain.Access.Group>>();
        if (await groups.GetAsync(name, ct) is null)
        {
            await groups.AddAsync(new Domain.Access.Group
            {
                Id = name,
                Name = name,
                Type = "channel",
                Description = "AIS vessel feed (created by the AIS plugin)",
            }, ct);
            await context.RefreshChannelRoutingAsync(ct);
            context.Logger.LogInformation("AIS plugin created channel {Channel}", name);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var context = _context!;
        var backoff = TimeSpan.FromSeconds(1);

        while (!ct.IsCancellationRequested)
        {
            var settings = context.GetSettings<AisSettings>();
            try
            {
                if (settings.DemoMode)
                {
                    await RunDemoAsync(context, settings, ct);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(settings.ApiKey))
                {
                    _lastError = "No aisstream.io API key configured (enable demo mode to test without one)";
                    await Task.Delay(TimeSpan.FromSeconds(15), ct);
                    continue;
                }

                await StreamAsync(context, settings, ct);
                backoff = TimeSpan.FromSeconds(1); // clean exit — reset backoff
                _lastBackoffSeconds = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _connected = false;
                _lastError = ex.Message;
                Interlocked.Increment(ref _reconnectCount);

                // backoff itself grows 2x unbounded toward the rejection cap;
                // each wait is then clamped to the cap this failure deserves, so
                // ordinary drops never wait more than 60 s while a rejected key
                // (which will not fix itself) climbs to 300 s.
                var cap = ex is SubscriptionRejectedException ? RejectionBackoffCapSeconds : NetworkBackoffCapSeconds;
                var wait = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds, cap));
                _lastBackoffSeconds = (int)wait.TotalSeconds;
                context.Logger.LogWarning(ex, "AIS stream error; reconnecting in {Backoff}", wait);
                try { await Task.Delay(Jitter(wait), ct); }
                catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, RejectionBackoffCapSeconds));
            }
        }
    }

    private async Task StreamAsync(IPluginContext context, AisSettings settings, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(StreamUrl), ct);

        object boxes;
        try
        {
            boxes = JsonSerializer.Deserialize<JsonElement>(settings.BoundingBoxes);
        }
        catch (JsonException)
        {
            _lastError = "Invalid bounding boxes JSON — using worldwide";
            boxes = JsonSerializer.Deserialize<JsonElement>("[[[-90,-180],[90,180]]]");
        }

        // aisstream requires the subscription within 3 seconds of connecting.
        var subscription = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["APIKey"] = settings.ApiKey.Trim(),
            ["BoundingBoxes"] = boxes,
            ["FilterMessageTypes"] = new[] { "PositionReport" },
        });
        await socket.SendAsync(Encoding.UTF8.GetBytes(subscription), WebSocketMessageType.Text, true, ct);
        _connected = true;
        _lastError = null;
        context.Logger.LogInformation("AIS stream connected");

        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    _connected = false;
                    throw new IOException($"AIS stream closed: {socket.CloseStatusDescription ?? "server close"}");
                }

                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            await HandleStreamMessageAsync(context, settings, message.ToArray(), ct);
        }

        _connected = false;
    }

    private async Task HandleStreamMessageAsync(IPluginContext context, AisSettings settings, byte[] payload, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var messageType = root.TryGetProperty("MessageType", out var mt) ? mt.GetString() : null;
        if (!string.Equals(messageType, "PositionReport", StringComparison.OrdinalIgnoreCase))
        {
            // Subscription errors arrive as {"error": "..."} — surface them.
            if (root.TryGetProperty("error", out var err))
            {
                _lastError = err.GetString();
                throw new SubscriptionRejectedException($"AIS subscription rejected: {_lastError}");
            }

            return;
        }

        Interlocked.Increment(ref _messagesReceived);
        _lastMessageAt = DateTimeOffset.UtcNow;

        if (!root.TryGetProperty("Message", out var msg) ||
            !msg.TryGetProperty("PositionReport", out var report))
        {
            return;
        }

        var mmsi = report.TryGetProperty("UserID", out var uid) ? uid.GetInt64() : 0;
        if (mmsi == 0)
        {
            return;
        }

        // Per-vessel throttle: AIS class A transmits every 2-10 s; don't flood TAK.
        var now = DateTimeOffset.UtcNow;
        lock (_lastSentByMmsi)
        {
            if (_lastSentByMmsi.TryGetValue(mmsi, out var last) &&
                (now - last).TotalSeconds < Math.Max(1, settings.UpdateSecondsPerVessel))
            {
                return;
            }

            _lastSentByMmsi[mmsi] = now;

            // Bound the throttle map on high-traffic feeds: evict vessels not
            // heard within the stale window once the map grows large.
            if (_lastSentByMmsi.Count > 10_000)
            {
                var cutoff = now - TimeSpan.FromMinutes(Math.Max(1, settings.StaleMinutes));
                foreach (var old in _lastSentByMmsi.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
                {
                    _lastSentByMmsi.Remove(old);
                }
            }
        }

        var lat = report.GetProperty("Latitude").GetDouble();
        var lon = report.GetProperty("Longitude").GetDouble();
        double? sog = report.TryGetProperty("Sog", out var s) ? s.GetDouble() : null;       // knots; 102.3 = n/a
        double? cog = report.TryGetProperty("Cog", out var c) ? c.GetDouble() : null;       // degrees; 360 = n/a
        if (sog is >= 102.2) { sog = null; }
        if (cog is >= 360) { cog = null; }

        string? shipName = null;
        if (root.TryGetProperty("MetaData", out var meta) && meta.TryGetProperty("ShipName", out var sn))
        {
            shipName = sn.GetString()?.Trim();
        }

        await PublishVesselAsync(context, settings, mmsi, shipName, lat, lon, sog, cog, ct);
    }

    private async Task PublishVesselAsync(
        IPluginContext context, AisSettings settings, long mmsi, string? shipName,
        double lat, double lon, double? sogKnots, double? cogDegrees, CancellationToken ct)
    {
        var callsign = string.IsNullOrWhiteSpace(shipName) ? $"MMSI {mmsi}" : shipName;
        var now = DateTimeOffset.UtcNow;

        // Cache the latest few points so the re-emit loop can refresh new viewers.
        lock (_cache)
        {
            if (!_cache.TryGetValue(mmsi, out var cv))
            {
                cv = new CachedVessel();
                _cache[mmsi] = cv;
            }

            cv.Callsign = callsign;
            cv.SogKnots = sogKnots;
            cv.CogDegrees = cogDegrees;
            cv.HeardAt = now;
            cv.Points.Add((lat, lon));
            if (cv.Points.Count > MaxCachedPoints)
            {
                cv.Points.RemoveAt(0);
            }
        }

        var xml = BuildVesselCot(settings, mmsi, callsign, lat, lon, sogKnots, cogDegrees, now);

        var channel = string.IsNullOrWhiteSpace(settings.Channel) ? null : new[] { settings.Channel.Trim() };
        var ingest = context.Services
            .GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
        await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, channel, settings.PersistHistory), ct);
    }

    // Periodically re-publish the latest cached position for every vessel heard
    // within the stale window, so a client that just connected (e.g. a page
    // reload) sees the whole fleet within one cycle instead of waiting for each
    // vessel's next sporadic AIS push. Re-emits are live-only (never persisted) —
    // they refresh viewers, they are not new track history.
    private async Task ReemitLoopAsync(CancellationToken ct)
    {
        var context = _context!;
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(ReemitSeconds), ct); }
            catch (OperationCanceledException) { return; }

            try
            {
                var settings = context.GetSettings<AisSettings>();
                var now = DateTimeOffset.UtcNow;
                var cutoff = now - TimeSpan.FromMinutes(Math.Max(1, settings.StaleMinutes));

                List<(long Mmsi, string Callsign, double Lat, double Lon, double? Sog, double? Cog)> snapshot;
                lock (_cache)
                {
                    // Drop vessels not heard within the stale window — they should
                    // fall off the map, not be kept alive by the refresh.
                    foreach (var old in _cache.Where(kv => kv.Value.HeardAt < cutoff).Select(kv => kv.Key).ToList())
                    {
                        _cache.Remove(old);
                    }

                    snapshot = _cache
                        .Where(kv => kv.Value.Points.Count > 0)
                        .Select(kv =>
                        {
                            var p = kv.Value.Points[^1];
                            return (kv.Key, kv.Value.Callsign, p.Lat, p.Lon, kv.Value.SogKnots, kv.Value.CogDegrees);
                        })
                        .ToList();
                }

                if (snapshot.Count == 0)
                {
                    continue;
                }

                var channel = string.IsNullOrWhiteSpace(settings.Channel) ? null : new[] { settings.Channel.Trim() };
                var ingest = context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
                foreach (var v in snapshot)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    var xml = BuildVesselCot(settings, v.Mmsi, v.Callsign, v.Lat, v.Lon, v.Sog, v.Cog, now);
                    await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, channel, Persist: false), ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                context.Logger.LogWarning(ex, "AIS re-emit cycle failed");
            }
        }
    }

    private static string BuildVesselCot(
        AisSettings settings, long mmsi, string callsign,
        double lat, double lon, double? sogKnots, double? cogDegrees, DateTimeOffset now)
    {
        var t = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var stale = now.AddMinutes(Math.Max(1, settings.StaleMinutes)).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var speedMs = sogKnots is { } kn ? (kn * 0.514444).ToString("0.##", CultureInfo.InvariantCulture) : null;
        var course = cogDegrees?.ToString("0.#", CultureInfo.InvariantCulture);
        var track = speedMs is null && course is null
            ? ""
            : $"<track course=\"{course ?? "0"}\" speed=\"{speedMs ?? "0"}\"/>";
        var type = string.IsNullOrWhiteSpace(settings.CotType) ? "a-n-S-X-M" : settings.CotType.Trim();
        var mapIcon = string.IsNullOrWhiteSpace(settings.MapIcon) ? "dot" : settings.MapIcon.Trim().ToLowerInvariant();
        var colorAttr = string.IsNullOrWhiteSpace(settings.IconColor) ? "" : $" color=\"{X(settings.IconColor.Trim())}\"";
        var fticon = mapIcon is "symbol" && string.IsNullOrWhiteSpace(settings.IconColor)
            ? ""
            : $"<fticon value=\"{X(mapIcon)}\"{colorAttr}/>";

        return $"<event version=\"2.0\" uid=\"AIS-{mmsi}\" type=\"{X(type)}\" how=\"m-g\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{stale}\">" +
               $"<point lat=\"{N(lat)}\" lon=\"{N(lon)}\" hae=\"0\" ce=\"60\" le=\"9999999\"/>" +
               "<detail>" +
               $"<contact callsign=\"{X(callsign)}\"/>" +
               fticon +
               track +
               $"<remarks>AIS MMSI {mmsi}{(sogKnots is { } v ? $" SOG {v:0.#} kn" : "")}{(cogDegrees is { } g ? $" COG {g:0}°" : "")}</remarks>" +
               "</detail></event>";
    }

    private async Task RunDemoAsync(IPluginContext context, AisSettings settings, CancellationToken ct)
    {
        _connected = true;
        _lastError = null;
        context.Logger.LogInformation("AIS plugin running in demo mode (simulated vessels)");

        // Three vessels holding station off the Solent. Radius is the orbit in
        // DEGREES (~111 km/deg): kept small (≈200-440 m) so the ships stay put
        // with gentle, realistic movement — the old 0.02-0.025 radius swam them
        // in 2 km circles at ~70 kn, which read as "never retains position".
        // Positions are in OPEN WATER (the old 50.72/-1.25 etc. sat ON the Isle
        // of Wight): south of the island in the Channel, and east of it in the
        // Spithead/Nab shipping approaches. Island landmass is ~50.58-50.76 N,
        // -1.57--1.07 W, so these (lat<50.58 or lon>-1.07) are all offshore.
        var demo = new[]
        {
            (Mmsi: 999000001L, Name: "FROST TRADER", Lat: 50.55, Lon: -1.25, Radius: 0.003, Speed: 12.0),
            (Mmsi: 999000002L, Name: "SOLENT STAR", Lat: 50.70, Lon: -1.02, Radius: 0.002, Speed: 8.0),
            (Mmsi: 999000003L, Name: "CHANNEL PILOT", Lat: 50.60, Lon: -1.03, Radius: 0.004, Speed: 15.0),
        };

        while (!ct.IsCancellationRequested)
        {
            // Slow the orbit (period ≈ 2π·180 s ≈ 19 min) so, with the small
            // radius, linear speed lands at a realistic few knots.
            var angle = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 180.0;
            foreach (var v in demo)
            {
                var lat = v.Lat + v.Radius * Math.Sin(angle + v.Mmsi % 7);
                var lon = v.Lon + v.Radius * Math.Cos(angle + v.Mmsi % 7);
                var cog = ((angle + v.Mmsi % 7) * 180 / Math.PI + 90) % 360;
                lock (_lastSentByMmsi) { _lastSentByMmsi[v.Mmsi] = DateTimeOffset.UtcNow; }
                Interlocked.Increment(ref _messagesReceived);
                _lastMessageAt = DateTimeOffset.UtcNow;
                await PublishVesselAsync(context, settings, v.Mmsi, v.Name, lat, lon, v.Speed, cog, ct);
            }

            await Task.Delay(TimeSpan.FromSeconds(10), ct);

            // Settings may have switched demo mode off — bounce back to the main loop.
            if (!context.GetSettings<AisSettings>().DemoMode)
            {
                _connected = false;
                return;
            }
        }
    }

    /// <summary>±10% jitter so multiple servers don't reconnect in lock-step.</summary>
    private static TimeSpan Jitter(TimeSpan delay) =>
        delay * (0.9 + Random.Shared.NextDouble() * 0.2);

    private static string X(string value) => System.Security.SecurityElement.Escape(value) ?? "";

    private static string N(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
