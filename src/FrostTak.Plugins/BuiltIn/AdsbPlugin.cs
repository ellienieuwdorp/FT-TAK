using System.Globalization;
using System.Net;
using System.Text.Json;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Plugins.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FrostTak.Plugins.BuiltIn;

/// <summary>
/// Built-in ADS-B feed plugin: ensures the <c>_ADS-B_</c> channel exists and
/// publishes live aircraft as air-track CoT into it. Three sources, first
/// match wins: demo mode (simulated traffic, nothing needed), a local
/// receiver's <c>aircraft.json</c> (readsb / tar1090 / dump1090-fa), or a free
/// public point-query API (adsb.lol / airplanes.live format) around a
/// configured position.
/// </summary>
public sealed class AdsbPlugin : IFtPlugin
{
    private const string SourceId = "plugin:adsb";

    private IPluginContext? _context;
    private CancellationTokenSource? _cts;
    private Task? _runTask;

    // status
    private volatile bool _connected;
    private volatile string? _source;
    private long _positionsPublished;
    private DateTimeOffset? _lastMessageAt;
    private volatile string? _lastError;
    private readonly Dictionary<string, DateTimeOffset> _lastSentByHex = [];

    // Rate-limit awareness: the public APIs (adsb.lol etc.) 429 aggressively.
    // _effectivePollSeconds doubles on every 429 (cap 300 s) and halves back
    // toward the configured floor after 10 clean polls, so one success never
    // snaps us straight back into hammering the API.
    private const int MaxPollSeconds = 300;
    private const int ReceiverFloorSeconds = 2;
    // Public-API polling is quota-driven: adsb.lol budgets requests per rolling
    // 24 h (unkeyed/anonymous 500/day per IP — what got this server 429-banned —
    // adhoc 1,000/day, feeder 7,200/day). The poll floor spreads the configured
    // dailyQuota over 24 h with 10% headroom (500/day → ~192 s; 7,200/day →
    // 12 s), never faster than an absolute 5 s courtesy minimum.
    private const int PublicApiMinSeconds = 5;
    private const int SuccessesBeforeDecay = 10;
    private long _rateLimited429Count;
    private volatile int _effectivePollSeconds;

    // Quota-window tracking: adsb.lol's bucket is a rolling 24 h window from
    // the first request, not midnight UTC.
    private long _quotaWindowStartTicks; // UTC ticks; 0 = no window yet
    private long _requestsInWindow;

    public PluginManifest Manifest { get; } = new()
    {
        Id = "adsb",
        Name = "ADS-B Aircraft Feed",
        Version = "1.0.0",
        Author = "Frost Technologies",
        Description = "Creates the _ADS-B_ channel and publishes live aircraft as CoT air tracks — from a local readsb/tar1090 receiver, a free public API, or demo traffic.",
        Settings =
        [
            new PluginSettingField("receiverUrl", "Local receiver aircraft.json URL", "text",
                Placeholder: "http://adsb-pi:8080/data/aircraft.json",
                Help: "readsb / tar1090 / dump1090-fa JSON endpoint. Takes priority over the public API when set."),
            new PluginSettingField("apiBase", "Public API base", "text", Default: "https://api.adsb.lol",
                Help: "adsb.lol or airplanes.live compatible (/v2/point). Used when no receiver URL is set."),
            new PluginSettingField("apiKey", "adsb.lol API key", "password",
                Help: "Optional. Sent as x-api-key. Unkeyed = 500 req/day per IP; free tiers (anonymous/adhoc/feeder) raise it — see adsb.lol. Only used for the public API, not a local receiver."),
            new PluginSettingField("dailyQuota", "Daily request quota", "number", Default: "500",
                Help: "Your adsb.lol tier's requests/day: 500 unkeyed/anonymous, 1000 adhoc, 7200 feeder. Poll rate is auto-floored to fit the quota across 24h."),
            new PluginSettingField("lat", "Centre latitude", "number", Default: "50.95",
                Help: "Centre of the public-API query circle."),
            new PluginSettingField("lon", "Centre longitude", "number", Default: "5.45"),
            new PluginSettingField("radiusNm", "Radius (nautical miles)", "number", Default: "100",
                Help: "Public API max is 250 nm."),
            new PluginSettingField("pollSeconds", "Poll every (seconds)", "number", Default: "10",
                Help: "Local receivers tolerate 2-5 s. The public API is auto-floored so the daily request quota lasts a full 24 h (10% headroom, e.g. 500/day → ~192 s; absolute minimum 5 s), and backs off further on 429 Too Many Requests."),
            new PluginSettingField("channel", "Channel", "text", Default: "_ADS-B_",
                Help: "TAK channel the aircraft tracks are published into (created automatically)."),
            new PluginSettingField("cotType", "CoT type", "text", Default: "a-n-A-C-F",
                Help: "CoT type for aircraft. a-n-A-C-F = neutral civilian fixed-wing."),
            new PluginSettingField("staleMinutes", "Stale after (minutes)", "number", Default: "5"),
            new PluginSettingField("updateSecondsPerAircraft", "Min seconds between updates per aircraft", "number", Default: "5"),
            new PluginSettingField("mapIcon", "Map icon", "select", Default: "dot", Options: "dot,aircraft,vessel,symbol",
                Help: "How aircraft render on the web map. dot = coloured dot · aircraft = plane glyph · vessel = ship · symbol = MIL-STD-2525."),
            new PluginSettingField("iconColor", "Icon colour", "text", Default: "#38bdf8",
                Help: "Hex colour for the dot/glyph, e.g. #38bdf8. Leave blank for the default affiliation colour."),
            new PluginSettingField("persistHistory", "Persist to history", "boolean", Default: "false",
                Help: "Off = live only (aircraft show on the map but are NOT written to the CoT store — keeps the database small). On = keep a track history."),
            new PluginSettingField("demoMode", "Demo mode (simulated aircraft, no receiver needed)", "boolean", Default: "false"),
        ],
    };

    public sealed class AdsbSettings
    {
        public string ReceiverUrl { get; set; } = "";
        public string ApiBase { get; set; } = "https://api.adsb.lol";
        public string ApiKey { get; set; } = "";
        public int DailyQuota { get; set; } = 500;
        public double Lat { get; set; } = 50.95;
        public double Lon { get; set; } = 5.45;
        public double RadiusNm { get; set; } = 100;
        public int PollSeconds { get; set; } = 10;
        public string Channel { get; set; } = "_ADS-B_";
        public string CotType { get; set; } = "a-n-A-C-F";
        public int StaleMinutes { get; set; } = 5;
        public int UpdateSecondsPerAircraft { get; set; } = 5;
        public string MapIcon { get; set; } = "dot";
        public string IconColor { get; set; } = "#38bdf8";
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
    }

    public async Task StopAsync(CancellationToken ct)
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null)
        {
            return;
        }

        var task = Interlocked.Exchange(ref _runTask, null);
        await cts.CancelAsync();
        if (task is not null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(5), ct); }
            catch { /* best-effort shutdown */ }
        }

        cts.Dispose();
        _connected = false;
        lock (_lastSentByHex) { _lastSentByHex.Clear(); }
    }

    public async Task OnSettingsChangedAsync(CancellationToken ct)
    {
        // Source/channel settings shape the poll loop itself — restart it.
        if (_context is { } context)
        {
            await StopAsync(ct);
            await StartAsync(context, ct);
        }
    }

    public object? GetStatus()
    {
        var settings = _context?.GetSettings<AdsbSettings>();
        var quota = settings?.DailyQuota ?? 500;
        var windowStart = Interlocked.Read(ref _quotaWindowStartTicks);
        return new
        {
            connected = _connected,
            source = _source,
            positionsPublished = Interlocked.Read(ref _positionsPublished),
            aircraftTracked = AircraftCount(),
            lastMessageAt = _lastMessageAt,
            lastError = _lastError,
            keyed = !string.IsNullOrWhiteSpace(settings?.ApiKey),
            dailyQuota = quota,
            requestsToday = Interlocked.Read(ref _requestsInWindow),
            quotaWindowResetsAt = windowStart == 0
                ? (DateTimeOffset?)null
                : new DateTimeOffset(windowStart, TimeSpan.Zero).AddHours(24),
            budgetFloorSeconds = BudgetFloorSeconds(quota),
            rateLimited429Count = Interlocked.Read(ref _rateLimited429Count),
            effectivePollSeconds = _effectivePollSeconds,
        };
    }

    /// <summary>
    /// Slowest-sustainable cadence for the configured daily quota: spread the
    /// requests over 24 h and keep 10% headroom (500/day → 192 s, 1,000/day →
    /// 96 s, 7,200/day → 14 s).
    /// </summary>
    private static int BudgetFloorSeconds(int dailyQuota) =>
        (int)Math.Ceiling(86400.0 / Math.Max(1.0, dailyQuota * 0.9));

    /// <summary>
    /// Count a public-API request against the rolling 24 h quota window.
    /// adsb.lol uses a fixed 24 h bucket from the first request, not midnight
    /// UTC, so the window restarts 24 h after its first request.
    /// </summary>
    private void CountApiRequest()
    {
        var now = DateTimeOffset.UtcNow;
        var start = Interlocked.Read(ref _quotaWindowStartTicks);
        if (start == 0 || now.UtcTicks - start >= TimeSpan.TicksPerDay)
        {
            Interlocked.Exchange(ref _quotaWindowStartTicks, now.UtcTicks);
            Interlocked.Exchange(ref _requestsInWindow, 0);
        }

        Interlocked.Increment(ref _requestsInWindow);
    }

    private int AircraftCount()
    {
        var staleMinutes = Math.Max(1, _context?.GetSettings<AdsbSettings>().StaleMinutes ?? 5);
        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(staleMinutes);
        lock (_lastSentByHex)
        {
            foreach (var hex in _lastSentByHex.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
            {
                _lastSentByHex.Remove(hex);
            }

            return _lastSentByHex.Count;
        }
    }

    private async Task EnsureChannelAsync(IPluginContext context, CancellationToken ct)
    {
        var settings = context.GetSettings<AdsbSettings>();
        var name = string.IsNullOrWhiteSpace(settings.Channel) ? "_ADS-B_" : settings.Channel.Trim();
        var groups = context.Services.GetRequiredService<IAdminStore<Domain.Access.Group>>();
        if (await groups.GetAsync(name, ct) is null)
        {
            await groups.AddAsync(new Domain.Access.Group
            {
                Id = name,
                Name = name,
                Type = "channel",
                Description = "ADS-B aircraft feed (created by the ADS-B plugin)",
            }, ct);
            await context.RefreshChannelRoutingAsync(ct);
            context.Logger.LogInformation("ADS-B plugin created channel {Channel}", name);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var context = _context!;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("FT-TAK-ADSB/1.0");
        var backoff = TimeSpan.FromSeconds(1);
        var consecutiveSuccesses = 0;
        _effectivePollSeconds = 0; // (re)initialise from the floor on first pass

        while (!ct.IsCancellationRequested)
        {
            var settings = context.GetSettings<AdsbSettings>();
            try
            {
                if (settings.DemoMode)
                {
                    await RunDemoAsync(context, settings, ct);
                    continue;
                }

                string url;
                if (!string.IsNullOrWhiteSpace(settings.ReceiverUrl))
                {
                    _source = "receiver";
                    url = settings.ReceiverUrl.Trim();
                }
                else
                {
                    _source = "api";
                    var radius = Math.Clamp(settings.RadiusNm, 1, 250);
                    url = $"{settings.ApiBase.TrimEnd('/')}/v2/point/{N(settings.Lat)}/{N(settings.Lon)}/{N(radius)}";
                }

                // The floor is the fastest we will EVER poll this source, no
                // matter what the setting says: receivers 2 s; the public API
                // is budgeted so the daily quota survives a full 24 h (10%
                // headroom, absolute 5 s minimum) — never burn the free plan
                // in a day.
                var keyed = !string.IsNullOrWhiteSpace(settings.ApiKey);
                var floor = Math.Max(
                    _source == "receiver"
                        ? ReceiverFloorSeconds
                        : Math.Max(PublicApiMinSeconds, BudgetFloorSeconds(settings.DailyQuota)),
                    settings.PollSeconds);
                if (_effectivePollSeconds < floor)
                {
                    _effectivePollSeconds = floor;
                }

                // Per-request header (not DefaultRequestHeaders): the key must
                // never leak to a local receiver URL, and settings can change
                // between polls.
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (_source == "api")
                {
                    if (keyed)
                    {
                        request.Headers.TryAddWithoutValidation("x-api-key", settings.ApiKey.Trim());
                    }

                    CountApiRequest(); // even a 429 response costs a request
                }

                using var response = await http.SendAsync(request, ct);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    Interlocked.Increment(ref _rateLimited429Count);
                    consecutiveSuccesses = 0;
                    _connected = false;
                    // Double, cap at 300 s — but never clamp below the quota
                    // floor (a small quota can legitimately exceed the cap).
                    _effectivePollSeconds = Math.Max(floor, Math.Min(_effectivePollSeconds * 2, MaxPollSeconds));
                    var wait = RetryAfter(response) ?? TimeSpan.FromSeconds(_effectivePollSeconds);
                    _lastError = $"429 Too Many Requests — waiting {wait.TotalSeconds:0} s, poll interval now {_effectivePollSeconds} s";
                    context.Logger.LogWarning(
                        "ADS-B rate limited (429); waiting {Wait:0}s, effective poll interval now {Effective}s",
                        wait.TotalSeconds, _effectivePollSeconds);
                    await Task.Delay(Jitter(wait), ct);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                var json = await response.Content.ReadAsStringAsync(ct);
                _connected = true;
                _lastError = null;
                await HandleAircraftJsonAsync(context, settings, json, ct);
                backoff = TimeSpan.FromSeconds(1);

                // Decay a 429-inflated interval only after a sustained run of
                // clean polls — a single success must not re-trigger the limiter.
                if (++consecutiveSuccesses >= SuccessesBeforeDecay)
                {
                    consecutiveSuccesses = 0;
                    if (_effectivePollSeconds > floor)
                    {
                        _effectivePollSeconds = Math.Max(floor, _effectivePollSeconds / 2);
                        context.Logger.LogInformation(
                            "ADS-B rate-limit backoff easing; effective poll interval now {Effective}s",
                            _effectivePollSeconds);
                    }
                }

                await Task.Delay(Jitter(TimeSpan.FromSeconds(_effectivePollSeconds)), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _connected = false;
                _lastError = ex.Message;
                consecutiveSuccesses = 0;
                context.Logger.LogWarning(ex, "ADS-B poll error; retrying in {Backoff}", backoff);
                try { await Task.Delay(Jitter(backoff), ct); }
                catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
        }
    }

    /// <summary>Honour a Retry-After header: delta-seconds or HTTP-date, clamped to 1-300 s.</summary>
    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        TimeSpan? wait = header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        return wait is { } w
            ? TimeSpan.FromSeconds(Math.Clamp(w.TotalSeconds, 1, MaxPollSeconds))
            : null;
    }

    /// <summary>±10% jitter so multiple servers don't sync-hammer the same API.</summary>
    private static TimeSpan Jitter(TimeSpan delay) =>
        delay * (0.9 + Random.Shared.NextDouble() * 0.2);

    private async Task HandleAircraftJsonAsync(IPluginContext context, AdsbSettings settings, string json, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // readsb/tar1090 use "aircraft"; adsb.lol / airplanes.live use "ac".
        if (!root.TryGetProperty("aircraft", out var list) && !root.TryGetProperty("ac", out list))
        {
            return;
        }

        if (list.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var plane in list.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();

            var hex = Str(plane, "hex")?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(hex))
            {
                continue;
            }

            // No position (surface/No-TIS-B rows) — nothing to plot.
            if (!TryNum(plane, "lat", out var lat) || !TryNum(plane, "lon", out var lon))
            {
                continue;
            }

            var now = DateTimeOffset.UtcNow;
            lock (_lastSentByHex)
            {
                if (_lastSentByHex.TryGetValue(hex, out var last) &&
                    (now - last).TotalSeconds < Math.Max(1, settings.UpdateSecondsPerAircraft))
                {
                    continue;
                }

                _lastSentByHex[hex] = now;
            }

            // alt_baro is feet, or the string "ground" for surface traffic.
            double altFt = 0;
            if (plane.TryGetProperty("alt_baro", out var alt))
            {
                if (alt.ValueKind == JsonValueKind.Number)
                {
                    altFt = alt.GetDouble();
                }
            }

            TryNum(plane, "gs", out var gsKnots);
            var hasTrack = TryNum(plane, "track", out var track);
            var flight = Str(plane, "flight")?.Trim();
            var registration = Str(plane, "r")?.Trim();
            var model = Str(plane, "t")?.Trim();
            var squawk = Str(plane, "squawk")?.Trim();
            var callsign = !string.IsNullOrEmpty(flight) ? flight
                : !string.IsNullOrEmpty(registration) ? registration
                : hex;

            await PublishAircraftAsync(
                context, settings, hex, callsign, lat, lon, altFt,
                gsKnots, hasTrack ? track : null, squawk, registration, model, ct);
        }
    }

    private async Task PublishAircraftAsync(
        IPluginContext context, AdsbSettings settings, string hex, string callsign,
        double lat, double lon, double altFt, double gsKnots, double? trackDeg,
        string? squawk, string? registration, string? model, CancellationToken ct)
    {
        Interlocked.Increment(ref _positionsPublished);
        _lastMessageAt = DateTimeOffset.UtcNow;

        var xml = BuildAircraftCot(settings, hex, callsign, lat, lon, altFt, gsKnots, trackDeg,
            squawk, registration, model, DateTimeOffset.UtcNow);
        var channel = string.IsNullOrWhiteSpace(settings.Channel) ? null : new[] { settings.Channel.Trim() };
        var ingest = context.Services
            .GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
        await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, channel, settings.PersistHistory), ct);
    }

    private static string BuildAircraftCot(
        AdsbSettings settings, string hex, string callsign, double lat, double lon,
        double altFt, double gsKnots, double? trackDeg, string? squawk,
        string? registration, string? model, DateTimeOffset now)
    {
        var t = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var stale = now.AddMinutes(Math.Max(1, settings.StaleMinutes)).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var haeMeters = altFt * 0.3048;
        var speedMs = (gsKnots * 0.514444).ToString("0.##", CultureInfo.InvariantCulture);
        var track = trackDeg is { } deg
            ? $"<track course=\"{deg.ToString("0.#", CultureInfo.InvariantCulture)}\" speed=\"{speedMs}\"/>"
            : "";
        var type = string.IsNullOrWhiteSpace(settings.CotType) ? "a-n-A-C-F" : settings.CotType.Trim();
        var mapIcon = string.IsNullOrWhiteSpace(settings.MapIcon) ? "dot" : settings.MapIcon.Trim().ToLowerInvariant();
        var colorAttr = string.IsNullOrWhiteSpace(settings.IconColor) ? "" : $" color=\"{X(settings.IconColor.Trim())}\"";
        var fticon = mapIcon is "symbol" && string.IsNullOrWhiteSpace(settings.IconColor)
            ? ""
            : $"<fticon value=\"{X(mapIcon)}\"{colorAttr}/>";

        var remarks = $"ICAO {hex}";
        if (!string.IsNullOrEmpty(registration)) { remarks += $" · {registration}"; }
        if (!string.IsNullOrEmpty(model)) { remarks += $" · {model}"; }
        remarks += $" · {altFt:0} ft";
        if (gsKnots > 0) { remarks += $" · {gsKnots:0} kn"; }
        if (!string.IsNullOrEmpty(squawk)) { remarks += $" · squawk {squawk}"; }

        return $"<event version=\"2.0\" uid=\"ADSB-{X(hex)}\" type=\"{X(type)}\" how=\"m-g\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{stale}\">" +
               $"<point lat=\"{N(lat)}\" lon=\"{N(lon)}\" hae=\"{N(haeMeters)}\" ce=\"30\" le=\"9999999\"/>" +
               "<detail>" +
               $"<contact callsign=\"{X(callsign)}\"/>" +
               fticon +
               track +
               $"<remarks>{X(remarks)}</remarks>" +
               "</detail></event>";
    }

    private async Task RunDemoAsync(IPluginContext context, AdsbSettings settings, CancellationToken ct)
    {
        _connected = true;
        _source = "demo";
        _lastError = null;
        context.Logger.LogInformation("ADS-B plugin running in demo mode (simulated aircraft)");

        // Three aircraft orbiting the configured centre at different radii and
        // levels. Radii in degrees (~111 km/deg): 0.1-0.25° orbits at realistic
        // airliner/GA speeds.
        var demo = new[]
        {
            (Hex: "DEMO01", Flight: "FRT101", Radius: 0.25, AltFt: 36000.0, Kn: 450.0, Model: "A320"),
            (Hex: "DEMO02", Flight: "FRT202", Radius: 0.15, AltFt: 12000.0, Kn: 250.0, Model: "DH8D"),
            (Hex: "DEMO03", Flight: "PH-FRT", Radius: 0.08, AltFt: 2500.0, Kn: 110.0, Model: "C172"),
        };

        while (!ct.IsCancellationRequested)
        {
            var angle = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 120.0;
            foreach (var p in demo)
            {
                var phase = angle + p.Hex[^1];
                var lat = settings.Lat + p.Radius * Math.Sin(phase);
                var lon = settings.Lon + p.Radius * Math.Cos(phase);
                var track = (phase * 180 / Math.PI + 90) % 360;
                lock (_lastSentByHex) { _lastSentByHex[p.Hex] = DateTimeOffset.UtcNow; }
                await PublishAircraftAsync(context, settings, p.Hex, p.Flight, lat, lon,
                    p.AltFt, p.Kn, track, "7000", p.Flight, p.Model, ct);
            }

            await Task.Delay(TimeSpan.FromSeconds(5), ct);

            if (!context.GetSettings<AdsbSettings>().DemoMode)
            {
                _connected = false;
                return;
            }
        }
    }

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool TryNum(JsonElement element, string name, out double value)
    {
        if (element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number)
        {
            value = v.GetDouble();
            return true;
        }

        value = 0;
        return false;
    }

    private static string X(string value) => System.Security.SecurityElement.Escape(value) ?? "";

    private static string N(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
