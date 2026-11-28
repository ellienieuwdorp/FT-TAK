using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Messaging;
using FrostTak.Plugins.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FrostTak.Plugins.BuiltIn;

/// <summary>
/// Built-in chat bridge: mirrors the All Chat Rooms GeoChat net into a
/// Telegram group and back, so the TOC can follow and join net traffic
/// without ATAK open. Direct messages are never mirrored — broadcast only.
/// Telegram-origin senders appear on the net as "Name (TG)".
/// </summary>
public sealed class ChatBridgePlugin : IFtPlugin
{
    private const string SourceId = "plugin:chatbridge";
    private const string TelegramUidPrefix = "TG-";

    private IPluginContext? _context;
    private CancellationTokenSource? _cts;
    private Task? _outTask;
    private Task? _inTask;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(40) };

    // status
    private volatile bool _polling;
    private long _toTelegram;
    private long _toTak;
    private DateTimeOffset? _lastBridgedAt;
    private volatile string? _lastError;

    public PluginManifest Manifest { get; } = new()
    {
        Id = "chat-bridge",
        Name = "Chat Bridge (Telegram)",
        Version = "1.0.0",
        Author = "Frost Technologies",
        Description = "Mirrors All Chat Rooms GeoChat to a Telegram group and back — net traffic without ATAK open.",
        Settings =
        [
            new PluginSettingField("telegramBotToken", "Telegram bot token", "password",
                Help: "From @BotFather. The bot must be a member of the group."),
            new PluginSettingField("telegramChatId", "Telegram chat id", "text",
                Placeholder: "-1001234567890",
                Help: "The group's chat id (add @RawDataBot to the group to find it)."),
            new PluginSettingField("takToTelegram", "TAK → Telegram", "boolean", Default: "true"),
            new PluginSettingField("telegramToTak", "Telegram → TAK", "boolean", Default: "true"),
        ],
    };

    public sealed class ChatBridgeSettings
    {
        public string TelegramBotToken { get; set; } = "";
        public string TelegramChatId { get; set; } = "";
        public bool TakToTelegram { get; set; } = true;
        public bool TelegramToTak { get; set; } = true;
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
        _outTask = Task.Run(() => OutboundAsync(token), CancellationToken.None);
        _inTask = Task.Run(() => InboundAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct)
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null)
        {
            return;
        }

        var outTask = Interlocked.Exchange(ref _outTask, null);
        var inTask = Interlocked.Exchange(ref _inTask, null);
        await cts.CancelAsync();
        foreach (var task in new[] { outTask, inTask })
        {
            if (task is not null)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(5), ct); }
                catch { /* best-effort shutdown */ }
            }
        }

        cts.Dispose();
        _polling = false;
    }

    public object? GetStatus() => new
    {
        polling = _polling,
        toTelegram = Interlocked.Read(ref _toTelegram),
        toTak = Interlocked.Read(ref _toTak),
        lastBridgedAt = _lastBridgedAt,
        lastError = _lastError,
    };

    private static bool Configured(ChatBridgeSettings s) =>
        !string.IsNullOrWhiteSpace(s.TelegramBotToken) && !string.IsNullOrWhiteSpace(s.TelegramChatId);

    // ---- TAK → Telegram -----------------------------------------------------

    private async Task OutboundAsync(CancellationToken ct)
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
                    var settings = context.GetSettings<ChatBridgeSettings>();
                    if (!settings.TakToTelegram || !Configured(settings))
                    {
                        continue;
                    }

                    if (envelope.SourceId == SourceId ||
                        !envelope.Event.Type.StartsWith("b-t-f", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var chat = ParseChat(envelope.Event.DetailXml);
                    if (chat is null || !string.Equals(chat.Value.Room, CotFactory.AllChatRooms, StringComparison.OrdinalIgnoreCase))
                    {
                        continue; // broadcast net only — DMs stay private
                    }

                    if (chat.Value.SenderUid?.StartsWith(TelegramUidPrefix, StringComparison.Ordinal) == true)
                    {
                        continue; // originated in Telegram — don't echo it back
                    }

                    var who = chat.Value.SenderCallsign ?? chat.Value.SenderUid ?? "net";
                    await SendTelegramAsync(settings, $"{who}: {chat.Value.Text}", ct);
                    Interlocked.Increment(ref _toTelegram);
                    _lastBridgedAt = DateTimeOffset.UtcNow;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    context.Logger.LogWarning(ex, "Chat bridge TAK→Telegram failed");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // normal shutdown
        }
    }

    private async Task SendTelegramAsync(ChatBridgeSettings settings, string text, CancellationToken ct)
    {
        var url = $"https://api.telegram.org/bot{settings.TelegramBotToken.Trim()}/sendMessage";
        var payload = JsonSerializer.Serialize(new { chat_id = settings.TelegramChatId.Trim(), text });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        (await _http.PostAsync(url, content, ct)).EnsureSuccessStatusCode();
    }

    // ---- Telegram → TAK -----------------------------------------------------

    private async Task InboundAsync(CancellationToken ct)
    {
        var context = _context!;
        long offset = 0;
        var backoff = TimeSpan.FromSeconds(1);

        while (!ct.IsCancellationRequested)
        {
            var settings = context.GetSettings<ChatBridgeSettings>();
            if (!settings.TelegramToTak || !Configured(settings))
            {
                _polling = false;
                try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            try
            {
                var url = $"https://api.telegram.org/bot{settings.TelegramBotToken.Trim()}" +
                          $"/getUpdates?timeout=25&allowed_updates=[\"message\"]&offset={offset}";
                var json = await _http.GetStringAsync(url, ct);
                _polling = true;
                _lastError = null;
                backoff = TimeSpan.FromSeconds(1);

                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("result", out var results) ||
                    results.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var update in results.EnumerateArray())
                {
                    offset = Math.Max(offset, update.GetProperty("update_id").GetInt64() + 1);
                    if (!update.TryGetProperty("message", out var message) ||
                        !message.TryGetProperty("text", out var textEl))
                    {
                        continue;
                    }

                    // Only the configured group, and never the bot's own posts.
                    var chatId = message.GetProperty("chat").GetProperty("id").GetRawText();
                    if (!string.Equals(chatId, settings.TelegramChatId.Trim(), StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var from = message.TryGetProperty("from", out var f) ? f : default;
                    if (from.ValueKind == JsonValueKind.Object &&
                        from.TryGetProperty("is_bot", out var isBot) && isBot.GetBoolean())
                    {
                        continue;
                    }

                    var name = from.ValueKind == JsonValueKind.Object
                        ? (from.TryGetProperty("first_name", out var fn) ? fn.GetString() : null)
                          ?? (from.TryGetProperty("username", out var un) ? un.GetString() : null)
                          ?? "Telegram"
                        : "Telegram";
                    var senderId = from.ValueKind == JsonValueKind.Object && from.TryGetProperty("id", out var fid)
                        ? fid.GetRawText()
                        : "0";

                    await PublishToNetAsync(context, $"{TelegramUidPrefix}{senderId}", $"{name} (TG)",
                        textEl.GetString() ?? "", ct);
                    Interlocked.Increment(ref _toTak);
                    _lastBridgedAt = DateTimeOffset.UtcNow;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _polling = false;
                _lastError = ex.Message;
                context.Logger.LogWarning(ex, "Chat bridge Telegram poll failed; retrying in {Backoff}", backoff);
                try { await Task.Delay(backoff, ct); }
                catch (OperationCanceledException) { return; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 60));
            }
        }
    }

    private async Task PublishToNetAsync(
        IPluginContext context, string senderUid, string senderCallsign, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var clock = context.Services.GetRequiredService<FrostTak.Application.Abstractions.ISystemClock>();
        var xml = CotFactory.BuildGeoChat(senderUid, senderCallsign, text.Trim(), clock.UtcNow);
        var ingest = context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
        // All channels + __ANON__ so every net participant hears the bridge.
        var groups = context.Services.GetRequiredService<IAdminStore<Domain.Access.Group>>();
        var channels = (await groups.ListAsync(ct)).Select(g => g.Name).Append("__ANON__").Distinct().ToArray();
        await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, channels), ct);
    }

    private static (string Text, string Room, string? SenderUid, string? SenderCallsign)? ParseChat(string? detailXml)
    {
        if (string.IsNullOrEmpty(detailXml))
        {
            return null;
        }

        try
        {
            var detail = XElement.Parse($"<detail>{detailXml}</detail>");
            var text = detail.Element("remarks")?.Value;
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var chat = detail.Element("__chat");
            return (
                text.Trim(),
                (string?)chat?.Attribute("chatroom") ?? CotFactory.AllChatRooms,
                (string?)detail.Element("link")?.Attribute("uid")
                    ?? (string?)chat?.Element("chatgrp")?.Attribute("uid0"),
                (string?)chat?.Attribute("senderCallsign"));
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }
}
