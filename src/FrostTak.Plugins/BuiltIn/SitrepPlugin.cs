using System.Globalization;
using System.Text;
using Anthropic;
using Anthropic.Core;
using Anthropic.Models.Messages;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Ports;
using FrostTak.Plugins.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FrostTak.Plugins.BuiltIn;

/// <summary>
/// Built-in intel summarizer: digests the last N hours of net activity —
/// GeoChat traffic, emergency alerts, and track volumes by feed — into a short
/// SITREP written by Claude, posted as a shared operator note (the comms
/// panel's Notes channel) and optionally to the chat net itself. The cadence
/// lives on the admin Schedules page: the plugin registers an "Intel SITREP"
/// job there (disabled by default) with Run now / enable / reschedule.
/// </summary>
public sealed class SitrepPlugin : IFtPlugin, IPluginJobRunner
{
    private const string SourceId = "plugin:sitrep";

    private IPluginContext? _context;
    private AnthropicClient? _client;
    private string? _clientKey;

    // status
    private DateTimeOffset? _lastRunAt;
    private volatile string? _lastResult;
    private volatile string? _lastError;
    private long _sitrepsPosted;

    public PluginManifest Manifest { get; } = new()
    {
        Id = "sitrep",
        Name = "Intel Summarizer (SITREP)",
        Version = "1.0.0",
        Author = "Frost Technologies",
        Description = "Scheduled Claude digest of recent chat, alerts, and track activity — posted as a shared note (and optionally to chat) at shift change.",
        Settings =
        [
            new PluginSettingField("anthropicApiKey", "Anthropic API key", "password",
                Help: "console.anthropic.com — the summarizer needs its own key entry."),
            new PluginSettingField("model", "Model", "text", Default: "claude-opus-4-8"),
            new PluginSettingField("lookbackHours", "Summarize the last (hours)", "number", Default: "8"),
            new PluginSettingField("postAsNote", "Post as a shared note", "boolean", Default: "true"),
            new PluginSettingField("postToChat", "Also post to All Chat Rooms", "boolean", Default: "false"),
            new PluginSettingField("extraGuidance", "Extra guidance", "textarea",
                Placeholder: "Focus on maritime traffic. Mention the weather window.",
                Help: "Appended to the summarizer's instructions."),
        ],
    };

    public sealed class SitrepSettings
    {
        public string AnthropicApiKey { get; set; } = "";
        public string Model { get; set; } = "claude-opus-4-8";
        public int LookbackHours { get; set; } = 8;
        public bool PostAsNote { get; set; } = true;
        public bool PostToChat { get; set; }
        public string ExtraGuidance { get; set; } = "";
    }

    public async Task StartAsync(IPluginContext context, CancellationToken ct)
    {
        _context = context;
        // The schedule lives on the admin Schedules page (Run now / enable /
        // interval); the host calls back into RunAsync below when it fires.
        await context.RegisterScheduledJobAsync(
            new PluginJobSpec(
                "sitrep",
                "Intel SITREP (Claude)",
                "Digests recent chat, alerts, and track activity into a shift-change SITREP posted as a shared note.",
                EnabledByDefault: false,
                IntervalMinutes: 480),
            this, ct);
    }

    public Task StopAsync(CancellationToken ct)
    {
        // Nothing to tear down — the host unregisters the scheduled job.
        return Task.CompletedTask;
    }

    public object? GetStatus() => new
    {
        lastRunAt = _lastRunAt,
        sitrepsPosted = Interlocked.Read(ref _sitrepsPosted),
        lastResult = _lastResult,
        lastError = _lastError,
        schedule = "managed on the Schedules page (job: Intel SITREP)",
    };

    /// <summary>The scheduler's callback — produce and post one SITREP.</summary>
    public async Task<string> RunAsync(FrostTak.Domain.Jobs.ScheduledJob job, CancellationToken ct)
    {
        var context = _context ?? throw new InvalidOperationException("plugin not started");
        try
        {
            var settings = context.GetSettings<SitrepSettings>();
            if (string.IsNullOrWhiteSpace(settings.AnthropicApiKey))
            {
                _lastError = "No Anthropic API key configured";
                _lastRunAt = DateTimeOffset.UtcNow;
                return "skipped: no Anthropic API key configured on the SITREP plugin";
            }

            var sitrep = await ProduceAsync(context, settings, ct);
            await PostAsync(context, settings, sitrep, ct);

            Interlocked.Increment(ref _sitrepsPosted);
            _lastRunAt = DateTimeOffset.UtcNow;
            _lastResult = sitrep.Length > 200 ? sitrep[..200] + "…" : sitrep;
            _lastError = null;
            context.Logger.LogInformation("SITREP posted ({Length} chars)", sitrep.Length);
            var dests = (settings.PostAsNote ? "note" : "") +
                        (settings.PostAsNote && settings.PostToChat ? "+" : "") +
                        (settings.PostToChat ? "chat" : "");
            return $"SITREP posted to {(dests.Length == 0 ? "nowhere (both outputs disabled)" : dests)} ({sitrep.Length} chars)";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            _lastRunAt = DateTimeOffset.UtcNow;
            context.Logger.LogWarning(ex, "SITREP generation failed");
            return $"failed: {ex.Message}";
        }
    }

    private async Task<string> ProduceAsync(IPluginContext context, SitrepSettings settings, CancellationToken ct)
    {
        var store = context.Services.GetRequiredService<ICotStore>();
        var since = DateTimeOffset.UtcNow.AddHours(-Math.Max(1, settings.LookbackHours));

        var chat = (await store.GetRecentByTypePrefixAsync("b-t-f", 300, ct))
            .Where(e => e.Time >= since).ToList();
        var alerts = (await store.GetRecentByTypePrefixAsync("b-a-", 100, ct))
            .Where(e => e.Time >= since).ToList();
        var casevac = (await store.GetRecentByTypePrefixAsync("b-r-f-h-c", 50, ct))
            .Where(e => e.Time >= since).ToList();
        var tracks = (await store.GetRecentByTypePrefixAsync("a-", 1000, ct))
            .Where(e => e.Time >= since).ToList();

        var trackSummary = tracks
            .GroupBy(e => e.Uid.StartsWith("ADSB-") ? "aircraft (ADS-B)"
                : e.Uid.StartsWith("AIS-") ? "vessels (AIS)"
                : "ground/own units")
            .Select(g => $"{g.Key}: {g.Select(e => e.Uid).Distinct().Count()} distinct, {g.Count()} reports")
            .ToList();

        var data = new StringBuilder();
        data.AppendLine($"Window: last {settings.LookbackHours}h (since {since:yyyy-MM-dd HH:mm}Z). Now: {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm}Z.");
        data.AppendLine($"Track activity: {(trackSummary.Count == 0 ? "none" : string.Join("; ", trackSummary))}.");

        data.AppendLine($"Emergency alerts ({alerts.Count}):");
        foreach (var a in alerts.Take(20))
        {
            data.AppendLine($"- {a.Time:HH:mm}Z {a.Type} {a.Callsign ?? a.Uid} at {a.Point.Lat.ToString("0.####", CultureInfo.InvariantCulture)},{a.Point.Lon.ToString("0.####", CultureInfo.InvariantCulture)}");
        }

        data.AppendLine($"CasEvac ({casevac.Count}):");
        foreach (var c in casevac.Take(10))
        {
            data.AppendLine($"- {c.Time:HH:mm}Z {c.Callsign ?? c.Uid}");
        }

        data.AppendLine($"Chat traffic ({chat.Count} messages, oldest first):");
        foreach (var m in chat.OrderBy(e => e.Time).TakeLast(150))
        {
            var text = ChatText(m.DetailXml);
            if (!string.IsNullOrWhiteSpace(text))
            {
                data.AppendLine($"- {m.Time:HH:mm}Z {m.Callsign ?? "?"}: {text}");
            }
        }

        var system =
            "You write shift-change SITREPs for a small tactical operations team using a TAK server. " +
            "Summarize the provided window of net activity into a terse, plain-text SITREP an incoming " +
            "shift can absorb in under a minute. Structure: 1) SIGNIFICANT EVENTS (emergencies, casevac, " +
            "watchlist/geofence alerts, decisions made in chat), 2) ACTIVITY (track volumes, who was active), " +
            "3) OPEN ITEMS (anything unresolved an incoming shift must pick up). No markdown, no headers " +
            "other than those three uppercase labels, no speculation beyond the data. Times in Zulu."
            + (string.IsNullOrWhiteSpace(settings.ExtraGuidance) ? "" : "\nOperator guidance: " + settings.ExtraGuidance.Trim());

        var key = settings.AnthropicApiKey.Trim();
        if (_client is null || _clientKey != key)
        {
            _client = new AnthropicClient(new ClientOptions { ApiKey = key });
            _clientKey = key;
        }

        var response = await _client.Messages.Create(new MessageCreateParams
        {
            Model = string.IsNullOrWhiteSpace(settings.Model) ? "claude-opus-4-8" : settings.Model.Trim(),
            MaxTokens = 2048,
            System = system,
            Messages = [new UserMessageParam(data.ToString())],
        }, cancellationToken: ct);

        var text1 = string.Concat(response.Content
            .Select(block => block.TryPickText(out var tb) ? tb.Text : "")).Trim();
        return string.IsNullOrWhiteSpace(text1) ? "(SITREP generation returned no text)" : text1;
    }

    private async Task PostAsync(IPluginContext context, SitrepSettings settings, string sitrep, CancellationToken ct)
    {
        var stamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm'Z'");

        if (settings.PostAsNote)
        {
            var notes = context.Services.GetRequiredService<IAdminStore<Domain.Comms.Note>>();
            await notes.AddAsync(new Domain.Comms.Note
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Author = "SITREP",
                Text = $"SITREP {stamp}\n{sitrep}",
                CreatedAt = DateTimeOffset.UtcNow,
            }, ct);
        }

        if (settings.PostToChat)
        {
            var clock = context.Services.GetRequiredService<FrostTak.Application.Abstractions.ISystemClock>();
            var xml = CotFactory.BuildGeoChat("FT-TAK-SITREP", "SITREP", $"SITREP {stamp}\n{sitrep}", clock.UtcNow);
            var ingest = context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
            var groups = context.Services.GetRequiredService<IAdminStore<Domain.Access.Group>>();
            var channels = (await groups.ListAsync(ct)).Select(g => g.Name).Append("__ANON__").Distinct().ToArray();
            await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, channels), ct);
        }
    }

    private static string? ChatText(string? detailXml)
    {
        if (string.IsNullOrEmpty(detailXml))
        {
            return null;
        }

        try
        {
            return System.Xml.Linq.XElement.Parse($"<detail>{detailXml}</detail>").Element("remarks")?.Value?.Trim();
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }
}
