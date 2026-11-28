using System.Globalization;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Messaging;
using FrostTak.Plugins.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FrostTak.Plugins.BuiltIn;

/// <summary>
/// Built-in watchlist plugin: watches for specific track identifiers (uid,
/// callsign, or a trailing-* prefix — MMSI, ICAO hex, device uid, callsign)
/// and raises a GeoChat broadcast when a watched track APPEARS or goes STALE
/// (dead-man alerting: "VIKING-01 not heard for 30 min"). Watch state lives in
/// memory — a restart re-arms the appear alerts.
/// </summary>
public sealed class WatchlistPlugin : IFtPlugin
{
    private const string SourceId = "plugin:watchlist";

    private IPluginContext? _context;
    private CancellationTokenSource? _cts;
    private Task? _runTask;

    // watch state: entry pattern -> (lastSeen, lastUid, lastCallsign, staleAlerted)
    private readonly object _gate = new();
    private readonly Dictionary<string, WatchState> _state = new(StringComparer.OrdinalIgnoreCase);
    private long _alertsRaised;
    private DateTimeOffset? _lastAlertAt;
    private volatile string? _lastAlert;

    private sealed class WatchState
    {
        public DateTimeOffset? LastSeen;
        public string? LastUid;
        public string? LastCallsign;
        public double Lat;
        public double Lon;
        public bool StaleAlerted;
        public bool Appeared;
    }

    public PluginManifest Manifest { get; } = new()
    {
        Id = "watchlist",
        Name = "Watchlist",
        Version = "1.0.0",
        Author = "Frost Technologies",
        Description = "Alerts the net (GeoChat broadcast) when a watched uid/callsign appears on the board or goes stale — dead-man alerting for lone workers and contact-of-interest tracking.",
        Settings =
        [
            new PluginSettingField("entries", "Watch entries (one per line)", "textarea",
                Placeholder: "VIKING-01\nADSB-3C65A1\nAIS-244foo\nANDROID-*",
                Help: "uid or callsign, case-insensitive. A trailing * matches a prefix (e.g. ADSB-* = every aircraft)."),
            new PluginSettingField("staleMinutes", "Stale after (minutes)", "number", Default: "30",
                Help: "Raise an alert when a watched track hasn't reported for this long (0 disables stale alerts)."),
            new PluginSettingField("alertOnAppear", "Alert when a watched track appears", "boolean", Default: "true"),
            new PluginSettingField("alertPrefix", "Alert message prefix", "text", Default: "WATCHLIST",
                Help: "Chat alerts are sent as '<prefix>: …' — the notification bridge forwards messages with this prefix."),
        ],
    };

    public sealed class WatchlistSettings
    {
        public string Entries { get; set; } = "";
        public int StaleMinutes { get; set; } = 30;
        public bool AlertOnAppear { get; set; } = true;
        public string AlertPrefix { get; set; } = "WATCHLIST";
    }

    public Task StartAsync(IPluginContext context, CancellationToken ct)
    {
        _context = context;
        if (_cts is not null)
        {
            return Task.CompletedTask; // already running
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token;
        _cts = cts;
        _runTask = Task.Run(() => RunAsync(token), CancellationToken.None);
        return Task.CompletedTask;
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
        lock (_gate) { _state.Clear(); }
    }

    public Task OnSettingsChangedAsync(CancellationToken ct)
    {
        // Entry list changed: drop state for entries that no longer exist, keep
        // the rest so appear/stale edges don't re-fire for unchanged entries.
        if (_context is { } context)
        {
            var entries = ParseEntries(context.GetSettings<WatchlistSettings>().Entries);
            lock (_gate)
            {
                foreach (var gone in _state.Keys.Where(k => !entries.Contains(k)).ToList())
                {
                    _state.Remove(gone);
                }
            }
        }

        return Task.CompletedTask;
    }

    public object? GetStatus()
    {
        lock (_gate)
        {
            return new
            {
                watched = _state.Count,
                alertsRaised = Interlocked.Read(ref _alertsRaised),
                lastAlertAt = _lastAlertAt,
                lastAlert = _lastAlert,
                entries = _state.Select(kv => new
                {
                    pattern = kv.Key,
                    lastSeen = kv.Value.LastSeen,
                    uid = kv.Value.LastUid,
                    callsign = kv.Value.LastCallsign,
                    stale = kv.Value.StaleAlerted,
                }).ToArray(),
            };
        }
    }

    private static HashSet<string> ParseEntries(string raw) =>
        raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private async Task RunAsync(CancellationToken ct)
    {
        var context = _context!;
        var broker = context.Services.GetRequiredService<ICotBroker>();
        await using var subscription = broker.Subscribe();

        var sweep = Task.Run(() => StaleSweepAsync(context, ct), CancellationToken.None);
        try
        {
            await foreach (var envelope in subscription.ReadAllAsync(ct))
            {
                try
                {
                    if (envelope.SourceId == SourceId)
                    {
                        continue; // our own alert chat
                    }

                    var settings = context.GetSettings<WatchlistSettings>();
                    var entries = ParseEntries(settings.Entries);
                    if (entries.Count == 0)
                    {
                        continue;
                    }

                    var evt = envelope.Event;
                    var uid = evt.Uid;
                    var callsign = evt.Callsign;
                    var match = entries.FirstOrDefault(e => Matches(e, uid, callsign));
                    if (match is null)
                    {
                        continue;
                    }

                    var now = DateTimeOffset.UtcNow;
                    bool appeared;
                    bool recovered;
                    lock (_gate)
                    {
                        if (!_state.TryGetValue(match, out var state))
                        {
                            state = new WatchState();
                            _state[match] = state;
                        }

                        appeared = !state.Appeared;
                        recovered = state.StaleAlerted;
                        state.Appeared = true;
                        state.StaleAlerted = false;
                        state.LastSeen = now;
                        state.LastUid = uid;
                        state.LastCallsign = callsign;
                        state.Lat = evt.Point.Lat;
                        state.Lon = evt.Point.Lon;
                    }

                    if (appeared && settings.AlertOnAppear)
                    {
                        await RaiseAsync(context, settings,
                            $"{Who(uid, callsign)} appeared on the board at {Pos(evt.Point.Lat, evt.Point.Lon)}", ct);
                    }
                    else if (recovered)
                    {
                        await RaiseAsync(context, settings,
                            $"{Who(uid, callsign)} is reporting again ({Pos(evt.Point.Lat, evt.Point.Lon)})", ct);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    context.Logger.LogWarning(ex, "Watchlist failed to process an event");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // normal shutdown
        }
        finally
        {
            try { await sweep.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
            catch { /* best-effort */ }
        }
    }

    private async Task StaleSweepAsync(IPluginContext context, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
            catch (OperationCanceledException) { return; }

            try
            {
                var settings = context.GetSettings<WatchlistSettings>();
                if (settings.StaleMinutes <= 0)
                {
                    continue;
                }

                var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(settings.StaleMinutes);
                List<(string Pattern, WatchState State)> stale;
                lock (_gate)
                {
                    stale = _state
                        .Where(kv => kv.Value.Appeared && !kv.Value.StaleAlerted &&
                                     kv.Value.LastSeen is { } seen && seen < cutoff)
                        .Select(kv => (kv.Key, kv.Value))
                        .ToList();
                    foreach (var (_, state) in stale)
                    {
                        state.StaleAlerted = true;
                    }
                }

                foreach (var (pattern, state) in stale)
                {
                    var minutes = (int)(DateTimeOffset.UtcNow - state.LastSeen!.Value).TotalMinutes;
                    await RaiseAsync(context, settings,
                        $"{Who(state.LastUid, state.LastCallsign)} has NOT reported for {minutes} min " +
                        $"(last seen {Pos(state.Lat, state.Lon)})", ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                context.Logger.LogWarning(ex, "Watchlist stale sweep failed");
            }
        }
    }

    private async Task RaiseAsync(IPluginContext context, WatchlistSettings settings, string message, CancellationToken ct)
    {
        Interlocked.Increment(ref _alertsRaised);
        _lastAlertAt = DateTimeOffset.UtcNow;
        var prefix = string.IsNullOrWhiteSpace(settings.AlertPrefix) ? "WATCHLIST" : settings.AlertPrefix.Trim();
        var text = $"{prefix}: {message}";
        _lastAlert = text;
        context.Logger.LogInformation("{Alert}", text);

        var clock = context.Services.GetRequiredService<FrostTak.Application.Abstractions.ISystemClock>();
        var xml = CotFactory.BuildGeoChat("FT-TAK-WATCHLIST", "Watchlist", text, clock.UtcNow);
        var ingest = context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
        // All channels + __ANON__ so channel-scoped clients hear the net alert.
        var groups = context.Services.GetRequiredService<FrostTak.Application.Admin.IAdminStore<Domain.Access.Group>>();
        var channels = (await groups.ListAsync(ct)).Select(g => g.Name).Append("__ANON__").Distinct().ToArray();
        await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, channels), ct);
    }

    private static bool Matches(string entry, string? uid, string? callsign)
    {
        if (entry.EndsWith('*'))
        {
            var prefix = entry[..^1];
            return (uid?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ?? false)
                || (callsign?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ?? false);
        }

        return string.Equals(entry, uid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry, callsign, StringComparison.OrdinalIgnoreCase);
    }

    private static string Who(string? uid, string? callsign) =>
        !string.IsNullOrWhiteSpace(callsign) && !string.Equals(callsign, uid, StringComparison.OrdinalIgnoreCase)
            ? $"{callsign} ({uid})"
            : uid ?? callsign ?? "unknown";

    private static string Pos(double lat, double lon) =>
        lat == 0 && lon == 0
            ? "unknown position"
            : $"{lat.ToString("0.####", CultureInfo.InvariantCulture)}, {lon.ToString("0.####", CultureInfo.InvariantCulture)}";
}
