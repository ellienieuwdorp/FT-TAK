using System.Text.RegularExpressions;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Messaging;
using FrostTak.Application.Presence;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Presence;
using FrostTak.Plugins.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FrostTak.Plugins.BuiltIn;

/// <summary>
/// A worked reference that exercises EVERY plugin capability in one place. It is
/// a built-in default (so it shows up in the admin Plugins list) but ships
/// DISABLED — enable it from the admin console to see it work, and read it as the
/// canonical "how do I …" for plugin authors. Pair it with
/// <c>docs/PLUGIN-DEVELOPMENT.md</c> and the admin Development page.
///
/// What it demonstrates, each tagged below with the capability name:
///   • SETTINGS   — a schema-driven settings page, read via GetSettings&lt;T&gt;().
///   • ENDPOINTS  — three HTTP endpoints under /api/plugins/example/x/….
///   • JOBS       — a scheduled job on the admin Schedules page.
///   • MAP        — placing a marker on the live map via CoT ingest.
///   • COMMS      — reading the CoT stream and replying to "@example" in chat.
///   • USERS      — reading the account store (full CRUD is available the same way).
///   • ROSTER     — listing online EUDs via a query handler.
///   • STATE      — persisting a counter to the per-plugin data directory.
///
/// Everything beyond the four first-class context methods is reached by resolving
/// host services from <c>context.Services</c> — that is the real power of the SDK.
/// </summary>
public sealed class ExamplePlugin : IFtPlugin, IPluginJobRunner
{
    // SETTINGS: the Settings list drives a server-rendered form on the plugin's
    // page — no frontend code required. Values arrive via GetSettings<T>() keyed
    // by these field keys.
    public PluginManifest Manifest { get; } = new()
    {
        Id = "example",
        Name = "Example Plugin",
        Version = "1.0.0",
        Author = "FT-TAK",
        Description = "A worked reference exercising every plugin capability. Disabled by default; enable to explore.",
        Settings =
        [
            new PluginSettingField("greeting", "Chat reply", Type: "text",
                Placeholder: "Hello from the example plugin!",
                Help: "What the plugin replies when someone says @example in chat.", Default: "Hello from the example plugin!"),
            new PluginSettingField("dropMarkerOnStart", "Drop a demo marker on start", Type: "boolean",
                Help: "Place a marker near 0,0 when the plugin starts.", Default: "false"),
            new PluginSettingField("markerLat", "Demo marker latitude", Type: "number", Default: "52.3676"),
            new PluginSettingField("markerLon", "Demo marker longitude", Type: "number", Default: "4.9041"),
        ],
    };

    /// <summary>POCO the settings JSON deserializes into (keys match the field keys).</summary>
    private sealed class ExampleSettings
    {
        public string Greeting { get; set; } = "Hello from the example plugin!";
        public bool DropMarkerOnStart { get; set; }
        public double MarkerLat { get; set; } = 52.3676;
        public double MarkerLon { get; set; } = 4.9041;
    }

    private const string SourceId = "plugin:example";
    private const string MarkerUid = "example-plugin-marker";

    private IPluginContext _context = null!;
    private CancellationTokenSource? _cts;
    private Task? _chatLoop;
    private int _chatReplies;
    private int _jobRuns;
    private DateTimeOffset? _startedAt;

    public async Task StartAsync(IPluginContext context, CancellationToken ct)
    {
        _context = context;
        _startedAt = Now();
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // STATE: a per-plugin writable directory survives restarts. Here we keep a
        // lifetime "start count"; any files (SQLite, caches, downloads) can live here.
        var starts = BumpCounter("starts.txt");
        context.Logger.LogInformation("Example plugin starting (lifetime start #{N})", starts);

        // ENDPOINTS: register a small REST surface. These serve at
        //   /api/plugins/example/x/{route}
        // and require a valid auth token (RequireAdmin tightens to admins only).
        context.MapEndpoint(
            new PluginEndpointSpec("GET", "status", RequireAdmin: false, Description: "Live plugin status as JSON."),
            HandleStatusAsync);
        context.MapEndpoint(
            new PluginEndpointSpec("POST", "marker", RequireAdmin: true, Description: "Drop a map marker: {name,lat,lon}."),
            HandleMarkerAsync);
        context.MapEndpoint(
            new PluginEndpointSpec("GET", "online", RequireAdmin: true, Description: "List currently-online EUDs."),
            HandleOnlineAsync);

        // JOBS: put a recurring job on the admin Schedules page. This class is the
        // runner (implements IPluginJobRunner); the host calls RunAsync on interval
        // or when an admin clicks "Run now", and unregisters it when we stop.
        await context.RegisterScheduledJobAsync(
            new PluginJobSpec(
                Id: "heartbeat",
                Name: "Example heartbeat",
                Description: "Writes a timestamped heartbeat to the plugin data dir.",
                EnabledByDefault: false,
                IntervalMinutes: 60),
            this, ct);

        // MAP: optionally place a marker on the live map at startup.
        var settings = context.GetSettings<ExampleSettings>();
        if (settings.DropMarkerOnStart)
        {
            await PlaceMarkerAsync("Example Plugin", settings.MarkerLat, settings.MarkerLon, _cts.Token);
        }

        // COMMS: subscribe to the CoT stream in a background loop (StartAsync must
        // not block). We watch GeoChat and reply to "@example".
        _chatLoop = Task.Run(() => ChatLoopAsync(_cts.Token), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        // Tear down everything StartAsync spun up. The host separately unregisters
        // our endpoints and scheduled jobs — we only own the background loop.
        if (_cts is not null)
        {
            await _cts.CancelAsync();
        }

        if (_chatLoop is not null)
        {
            try { await _chatLoop; } catch (OperationCanceledException) { /* expected */ }
        }

        _cts?.Dispose();
        _cts = null;
        _chatLoop = null;
    }

    // Re-read settings live when an admin saves the form. Nothing to restart here;
    // the chat loop reads settings per message.
    public Task OnSettingsChangedAsync(CancellationToken ct) => Task.CompletedTask;

    // STATUS: surfaced on the plugin's settings page and in the admin Development
    // page. Keep it cheap — it is polled.
    public object? GetStatus() => new
    {
        startedAt = _startedAt,
        chatReplies = _chatReplies,
        jobRuns = _jobRuns,
    };

    // ---- ENDPOINT handlers ----------------------------------------------------

    private Task<PluginHttpResponse> HandleStatusAsync(PluginHttpRequest req, CancellationToken ct) =>
        Task.FromResult(PluginHttpResponse.Json(new
        {
            plugin = Manifest.Id,
            caller = req.CallerUsername,
            startedAt = _startedAt,
            chatReplies = _chatReplies,
            jobRuns = _jobRuns,
        }));

    private sealed record MarkerBody(string? Name, double Lat, double Lon);

    private async Task<PluginHttpResponse> HandleMarkerAsync(PluginHttpRequest req, CancellationToken ct)
    {
        var body = req.Json<MarkerBody>();
        if (body is null)
        {
            return PluginHttpResponse.Error("expected JSON body { name, lat, lon }");
        }

        await PlaceMarkerAsync(body.Name ?? "Example marker", body.Lat, body.Lon, ct);
        return PluginHttpResponse.Json(new { ok = true, placedBy = req.CallerUsername });
    }

    private async Task<PluginHttpResponse> HandleOnlineAsync(PluginHttpRequest req, CancellationToken ct)
    {
        // ROSTER: resolve a query handler from DI and ask for the online devices.
        var handler = _context.Services.GetRequiredService<IQueryHandler<GetOnlineEudsQuery, IReadOnlyList<Eud>>>();
        var euds = await handler.HandleAsync(new GetOnlineEudsQuery(), ct);
        return PluginHttpResponse.Json(euds.Select(e => new { e.Uid, e.Callsign, e.TeamName }).ToList());
    }

    // ---- MAP ------------------------------------------------------------------

    // MAP: build CoT with the static CotFactory, then feed it to the ingest
    // command handler. CoT injected this way is persisted and fanned out to
    // connected TAK clients and the web map exactly like device traffic.
    private async Task PlaceMarkerAsync(string name, double lat, double lon, CancellationToken ct)
    {
        var xml = CotFactory.BuildMarker(MarkerUid, "a-f-G", name, lat, lon, Now());
        var ingest = _context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
        await ingest.HandleAsync(new IngestCotCommand(xml, SourceId), ct);
        _context.Logger.LogInformation("Example plugin placed marker '{Name}' at {Lat},{Lon}", name, lat, lon);
    }

    // ---- COMMS ----------------------------------------------------------------

    private async Task ChatLoopAsync(CancellationToken ct)
    {
        var broker = _context.Services.GetRequiredService<ICotBroker>();
        await using var sub = broker.Subscribe();
        try
        {
            await foreach (var env in sub.ReadAllAsync(ct))
            {
                // Only GeoChat (b-t-f), and never our own echoes.
                if (env.SourceId == SourceId || env.Event.Type != "b-t-f")
                {
                    continue;
                }

                var (sender, senderUid, text) = ParseChat(env.Event.RawXml);
                if (text is null || !text.Contains("@example", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var greeting = _context.GetSettings<ExampleSettings>().Greeting;
                // COMMS: reply as a direct message back to the sender. Build a
                // GeoChat addressed to their callsign+uid and ingest it.
                var reply = CotFactory.BuildGeoChat(
                    senderUid: "example-plugin",
                    senderCallsign: "Example",
                    text: greeting,
                    now: Now(),
                    destCallsign: sender,
                    destUid: senderUid);
                var ingest = _context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
                await ingest.HandleAsync(new IngestCotCommand(reply, SourceId), ct);
                _chatReplies++;
            }
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
        catch (Exception ex)
        {
            _context.Logger.LogError(ex, "Example plugin chat loop failed");
        }
    }

    // Minimal GeoChat extraction. (The Claude plugin has a fuller parser; this is
    // enough to demonstrate reading the stream.)
    private static (string? Sender, string? SenderUid, string? Text) ParseChat(string rawXml)
    {
        var text = Match(rawXml, "<remarks[^>]*>(.*?)</remarks>");
        var sender = Attr(rawXml, "senderCallsign");
        var uid = Attr(rawXml, "uid0");
        return (sender, uid, text is null ? null : System.Net.WebUtility.HtmlDecode(text));
    }

    private static string? Match(string s, string pattern)
    {
        var m = Regex.Match(s, pattern, RegexOptions.Singleline);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string? Attr(string s, string name)
    {
        var m = Regex.Match(s, $"{name}=\"([^\"]*)\"");
        return m.Success ? m.Groups[1].Value : null;
    }

    // ---- JOBS (IPluginJobRunner) ----------------------------------------------

    // JOBS: the scheduler calls this when the heartbeat job is due. The returned
    // string is recorded as the job's "last result" on the Schedules page.
    public async Task<string> RunAsync(FrostTak.Domain.Jobs.ScheduledJob job, CancellationToken ct)
    {
        _jobRuns++;
        var stamp = Now().ToString("O");

        // USERS: show reading the account store (the same IAdminStore<T> pattern
        // gives full CRUD on users, groups, roles and channel subscriptions).
        var users = _context.Services.GetRequiredService<IAdminStore<User>>();
        var userCount = (await users.ListAsync(ct)).Count;

        await File.AppendAllTextAsync(Path.Combine(_context.DataDir, "heartbeat.log"), $"{stamp}\n", ct);
        return $"heartbeat #{_jobRuns} at {stamp}; {userCount} users; {_chatReplies} chat replies so far";
    }

    // ---- STATE helpers --------------------------------------------------------

    private int BumpCounter(string file)
    {
        var path = Path.Combine(_context.DataDir, file);
        var n = 0;
        if (File.Exists(path) && int.TryParse(File.ReadAllText(path), out var parsed))
        {
            n = parsed;
        }

        n++;
        File.WriteAllText(path, n.ToString());
        return n;
    }

    private DateTimeOffset Now() =>
        _context.Services.GetRequiredService<ISystemClock>().UtcNow;
}
