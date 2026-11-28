using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FrostTak.Application.Messaging;
using FrostTak.Plugins.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FrostTak.Plugins.BuiltIn;

/// <summary>
/// Built-in notification bridge: forwards operationally urgent traffic —
/// emergency alerts (<c>b-a-*</c>, which includes the core geofence
/// evaluator's <c>b-a-g</c> breaches), CasEvac requests, and GeoChat lines
/// that start with a configured prefix (the Watchlist plugin's alerts) — out
/// of the TAK net to ntfy, Telegram, and/or a generic JSON webhook, so the
/// people NOT staring at a map still hear about it.
/// </summary>
public sealed class NotificationBridgePlugin : IFtPlugin
{
    private const string SourceId = "plugin:notify";

    private IPluginContext? _context;
    private CancellationTokenSource? _cts;
    private Task? _runTask;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    // status
    private long _forwarded;
    private long _failed;
    private DateTimeOffset? _lastForwardAt;
    private volatile string? _lastMessage;
    private volatile string? _lastError;
    private readonly Dictionary<string, DateTimeOffset> _recent = new(StringComparer.Ordinal);

    public PluginManifest Manifest { get; } = new()
    {
        Id = "notify",
        Name = "Notification Bridge",
        Version = "1.0.0",
        Author = "Frost Technologies",
        Description = "Forwards emergency alerts, geofence breaches, CasEvac, and watchlist chat out to ntfy, Telegram, and webhooks.",
        Settings =
        [
            new PluginSettingField("ntfyUrl", "ntfy topic URL", "text",
                Placeholder: "https://ntfy.sh/my-team-alerts",
                Help: "Full topic URL on ntfy.sh or a self-hosted ntfy. Empty = disabled."),
            new PluginSettingField("telegramBotToken", "Telegram bot token", "password",
                Help: "From @BotFather. Empty = disabled."),
            new PluginSettingField("telegramChatId", "Telegram chat id", "text",
                Placeholder: "-1001234567890",
                Help: "Group/channel/user id the bot posts to."),
            new PluginSettingField("webhookUrl", "Webhook URL", "text",
                Placeholder: "https://ops.example.com/hooks/tak",
                Help: "Receives JSON: { kind, title, text, uid, callsign, lat, lon, time }. Empty = disabled."),
            new PluginSettingField("forwardAlerts", "Forward emergency alerts (b-a-*, incl. geofence breaches)", "boolean", Default: "true"),
            new PluginSettingField("forwardCasevac", "Forward CasEvac requests", "boolean", Default: "true"),
            new PluginSettingField("chatPrefixes", "Forward chat starting with (one per line)", "textarea",
                Default: "WATCHLIST:",
                Help: "GeoChat lines starting with any of these prefixes are forwarded (the Watchlist plugin uses WATCHLIST:)."),
            new PluginSettingField("cooldownSeconds", "Per-source cooldown (seconds)", "number", Default: "60",
                Help: "Repeat alerts from the same uid within this window are suppressed."),
        ],
    };

    public sealed class NotifySettings
    {
        public string NtfyUrl { get; set; } = "";
        public string TelegramBotToken { get; set; } = "";
        public string TelegramChatId { get; set; } = "";
        public string WebhookUrl { get; set; } = "";
        public bool ForwardAlerts { get; set; } = true;
        public bool ForwardCasevac { get; set; } = true;
        public string ChatPrefixes { get; set; } = "WATCHLIST:";
        public int CooldownSeconds { get; set; } = 60;
    }

    public Task StartAsync(IPluginContext context, CancellationToken ct)
    {
        _context = context;
        if (_cts is not null)
        {
            return Task.CompletedTask;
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
        lock (_recent) { _recent.Clear(); }
    }

    public object? GetStatus() => new
    {
        forwarded = Interlocked.Read(ref _forwarded),
        failed = Interlocked.Read(ref _failed),
        lastForwardAt = _lastForwardAt,
        lastMessage = _lastMessage,
        lastError = _lastError,
        sinks = Sinks(_context?.GetSettings<NotifySettings>()),
    };

    private static string[] Sinks(NotifySettings? s) => s is null
        ? []
        : new[]
        {
            string.IsNullOrWhiteSpace(s.NtfyUrl) ? null : "ntfy",
            string.IsNullOrWhiteSpace(s.TelegramBotToken) || string.IsNullOrWhiteSpace(s.TelegramChatId) ? null : "telegram",
            string.IsNullOrWhiteSpace(s.WebhookUrl) ? null : "webhook",
        }.Where(x => x is not null).Cast<string>().ToArray();

    private async Task RunAsync(CancellationToken ct)
    {
        var context = _context!;
        var broker = context.Services.GetRequiredService<ICotBroker>();
        await using var subscription = broker.Subscribe();

        try
        {
            await foreach (var envelope in subscription.ReadAllAsync(ct))
            {
                try
                {
                    await HandleAsync(context, envelope, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _failed);
                    _lastError = ex.Message;
                    context.Logger.LogWarning(ex, "Notification bridge failed to process an event");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // normal shutdown
        }
    }

    private async Task HandleAsync(IPluginContext context, CotEnvelope envelope, CancellationToken ct)
    {
        var settings = context.GetSettings<NotifySettings>();
        if (Sinks(settings).Length == 0)
        {
            return;
        }

        var evt = envelope.Event;
        string? kind = null;
        string? title = null;
        string? text = null;

        if (settings.ForwardAlerts && evt.Type.StartsWith("b-a-", StringComparison.Ordinal))
        {
            var isGeofence = evt.Uid.StartsWith("GEOFENCE-", StringComparison.OrdinalIgnoreCase);
            kind = isGeofence ? "geofence" : "alert";
            title = isGeofence ? "Geofence breach" : $"EMERGENCY ({evt.Type})";
            text = $"{evt.Callsign ?? evt.Uid} at {Pos(evt)}";
            var remarks = Remarks(evt.DetailXml);
            if (!string.IsNullOrWhiteSpace(remarks))
            {
                text += $" — {remarks}";
            }
        }
        else if (settings.ForwardCasevac && evt.Type.StartsWith("b-r-f-h-c", StringComparison.Ordinal))
        {
            kind = "casevac";
            title = "CasEvac request";
            text = $"{evt.Callsign ?? evt.Uid} at {Pos(evt)}";
        }
        else if (evt.Type.StartsWith("b-t-f", StringComparison.Ordinal))
        {
            var chatText = Remarks(evt.DetailXml);
            if (string.IsNullOrWhiteSpace(chatText))
            {
                return;
            }

            var prefixes = settings.ChatPrefixes
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!prefixes.Any(p => chatText.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            kind = "chat";
            title = "TAK net";
            text = chatText;
        }

        if (kind is null || text is null)
        {
            return;
        }

        // Cooldown: the same source uid repeating within the window is noise
        // (position-updating alerts re-ingest constantly).
        var cooldownKey = $"{kind}:{evt.Uid}";
        var now = DateTimeOffset.UtcNow;
        lock (_recent)
        {
            if (_recent.TryGetValue(cooldownKey, out var last) &&
                (now - last).TotalSeconds < Math.Max(0, settings.CooldownSeconds))
            {
                return;
            }

            _recent[cooldownKey] = now;
            if (_recent.Count > 2000)
            {
                foreach (var old in _recent.Where(kv => (now - kv.Value).TotalHours > 1).Select(kv => kv.Key).ToList())
                {
                    _recent.Remove(old);
                }
            }
        }

        await ForwardAsync(context, settings, kind, title ?? kind, text, evt, ct);
    }

    private async Task ForwardAsync(
        IPluginContext context, NotifySettings settings, string kind, string title,
        string text, Domain.Cot.CotEvent evt, CancellationToken ct)
    {
        var any = false;

        if (!string.IsNullOrWhiteSpace(settings.NtfyUrl))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, settings.NtfyUrl.Trim())
                {
                    Content = new StringContent(text, Encoding.UTF8, "text/plain"),
                };
                req.Headers.TryAddWithoutValidation("Title", title);
                req.Headers.TryAddWithoutValidation("Priority", kind == "chat" ? "default" : "high");
                req.Headers.TryAddWithoutValidation("Tags", kind switch
                {
                    "geofence" => "warning",
                    "alert" => "rotating_light",
                    "casevac" => "ambulance",
                    _ => "speech_balloon",
                });
                (await _http.SendAsync(req, ct)).EnsureSuccessStatusCode();
                any = true;
            }
            catch (Exception ex) { Fail(context, "ntfy", ex); }
        }

        if (!string.IsNullOrWhiteSpace(settings.TelegramBotToken) && !string.IsNullOrWhiteSpace(settings.TelegramChatId))
        {
            try
            {
                var url = $"https://api.telegram.org/bot{settings.TelegramBotToken.Trim()}/sendMessage";
                var payload = JsonSerializer.Serialize(new
                {
                    chat_id = settings.TelegramChatId.Trim(),
                    text = $"[{title}] {text}",
                });
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                (await _http.PostAsync(url, content, ct)).EnsureSuccessStatusCode();
                any = true;
            }
            catch (Exception ex) { Fail(context, "telegram", ex); }
        }

        if (!string.IsNullOrWhiteSpace(settings.WebhookUrl))
        {
            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    kind,
                    title,
                    text,
                    uid = evt.Uid,
                    callsign = evt.Callsign,
                    lat = evt.Point.Lat,
                    lon = evt.Point.Lon,
                    time = evt.Time,
                });
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                (await _http.PostAsync(settings.WebhookUrl.Trim(), content, ct)).EnsureSuccessStatusCode();
                any = true;
            }
            catch (Exception ex) { Fail(context, "webhook", ex); }
        }

        if (any)
        {
            Interlocked.Increment(ref _forwarded);
            _lastForwardAt = DateTimeOffset.UtcNow;
            _lastMessage = $"[{title}] {text}";
            _lastError = null;
        }
    }

    private void Fail(IPluginContext context, string sink, Exception ex)
    {
        Interlocked.Increment(ref _failed);
        _lastError = $"{sink}: {ex.Message}";
        context.Logger.LogWarning(ex, "Notification bridge {Sink} delivery failed", sink);
    }

    private static string Pos(Domain.Cot.CotEvent evt) =>
        $"{evt.Point.Lat.ToString("0.####", CultureInfo.InvariantCulture)}, " +
        $"{evt.Point.Lon.ToString("0.####", CultureInfo.InvariantCulture)}";

    /// <summary>The remarks text of a CoT detail blob, or null.</summary>
    private static string? Remarks(string? detailXml)
    {
        if (string.IsNullOrEmpty(detailXml))
        {
            return null;
        }

        try
        {
            return XElement.Parse($"<detail>{detailXml}</detail>").Element("remarks")?.Value?.Trim();
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }
}
