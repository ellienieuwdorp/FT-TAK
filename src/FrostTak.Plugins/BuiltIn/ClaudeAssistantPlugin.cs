using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Anthropic;
using Anthropic.Core;
using Anthropic.Models.Messages;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Messaging;
using FrostTak.Application.Ports;
using FrostTak.Application.Presence;
using FrostTak.Plugins.Sdk;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FrostTak.Plugins.BuiltIn;

/// <summary>
/// Built-in server-side digital assistant: a synthetic "Claude" EUD that
/// announces itself on the network (so it appears in the contacts roster of
/// ATAK/iTAK and the web client) and answers GeoChat — direct messages to its
/// callsign, and "@claude …" mentions in All Chat Rooms — through the Anthropic
/// API. It can act, not just chat: web search/fetch run server-side at
/// Anthropic, lookups (devices, channels, geocoding) are open to everyone, and
/// change tools (place/remove markers, create channels) are executed only when
/// the correspondent resolves to an <c>administrator</c> account.
/// </summary>
public sealed class ClaudeAssistantPlugin : IFtPlugin
{
    private const string SourceId = "plugin:claude";
    private const string Uid = "FT-TAK-CLAUDE";
    private const string WebUidPrefix = "FT-TAK-WEB-";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestHeaders = { { "User-Agent", "FT-TAK-ClaudeAssistant/1.0" } },
    };

    private IPluginContext? _context;
    private CancellationTokenSource? _cts;
    private Task? _chatTask;
    private Task? _presenceTask;

    // Immutable (key, client) pair behind one volatile reference, so a reader
    // can never observe a client built from a different key than it compares.
    private sealed record CachedClient(string Key, AnthropicClient Client);
    private volatile CachedClient? _cached;

    // All channel names (+ __ANON__), cached briefly: outbound CoT is published
    // into every channel so channel-scoped TAK clients receive the assistant.
    private sealed record ChannelSnapshot(string[] Channels, DateTimeOffset At);
    private volatile ChannelSnapshot? _channelCache;

    // conversation key (sender uid or "all-chat") -> history + lock
    private readonly ConcurrentDictionary<string, Conversation> _conversations = new();

    // sender uid -> (admin?, resolved-at) — keeps role checks off the hot path
    private readonly ConcurrentDictionary<string, (bool IsAdmin, string? Username, DateTimeOffset At)> _adminCache = new();

    // status
    private long _messagesAnswered;
    private long _toolCalls;
    private DateTimeOffset? _lastMessageAt;
    private volatile string? _lastError;

    public PluginManifest Manifest { get; } = new()
    {
        Id = "claude-assistant",
        Name = "Claude Assistant",
        Version = "1.1.0",
        Author = "Frost Technologies",
        Description = "A messageable Claude EUD: answers DMs and @claude mentions, searches the web, and (for administrators) places markers and makes server changes.",
        Settings =
        [
            new PluginSettingField("apiKey", "Anthropic API key", "password",
                Help: "From console.anthropic.com. Claude appears as a contact regardless, but answers only once a key is set."),
            new PluginSettingField("model", "Model", "text", Default: "claude-opus-4-8"),
            new PluginSettingField("callsign", "Callsign", "text", Default: "Claude",
                Help: "The contact name shown in TAK clients."),
            new PluginSettingField("triggerWord", "All-chat trigger", "text", Default: "@claude",
                Help: "Messages in All Chat Rooms containing this word are answered. Direct messages always are."),
            new PluginSettingField("systemPrompt", "System prompt", "textarea", Default: DefaultSystemPrompt),
            new PluginSettingField("enableWebSearch", "Web search & fetch (runs at Anthropic)", "boolean", Default: "true"),
            new PluginSettingField("allowAdminActions", "Allow administrators to make changes via chat", "boolean", Default: "true",
                Help: "Markers and channels. Change tools only run when the sender is bound to an administrator account."),
            new PluginSettingField("team", "Team colour", "text", Default: "Cyan"),
            new PluginSettingField("latitude", "Marker latitude", "number", Default: "0",
                Help: "Where the assistant's marker sits on the map (e.g. your HQ)."),
            new PluginSettingField("longitude", "Marker longitude", "number", Default: "0"),
            new PluginSettingField("maxTokens", "Max reply tokens", "number", Default: "2048"),
            new PluginSettingField("historyTurns", "Remembered turns per conversation", "number", Default: "12"),
            new PluginSettingField("maxResults", "Max results per search tool", "number", Default: "100",
                Help: "Ceiling for find_on_map / find_places (and other list tools). Raise for busy maps; 1-500."),
            new PluginSettingField("replyInAllChat", "Answer mentions in All Chat Rooms", "boolean", Default: "true"),
        ],
    };

    private const string DefaultSystemPrompt =
        "You are Claude, a digital assistant embedded in the FT-TAK tactical server. " +
        "You answer field operators over GeoChat on TAK devices with small screens. " +
        "Be direct and useful. Keep answers short — a few sentences unless the user asks for detail. " +
        "Plain text only: no markdown, no headers, no code fences.";

    public sealed class ClaudeSettings
    {
        public string ApiKey { get; set; } = "";
        public string Model { get; set; } = "claude-opus-4-8";
        public string Callsign { get; set; } = "Claude";
        public string TriggerWord { get; set; } = "@claude";
        public string SystemPrompt { get; set; } = DefaultSystemPrompt;
        public bool EnableWebSearch { get; set; } = true;
        public bool AllowAdminActions { get; set; } = true;
        public string Team { get; set; } = "Cyan";
        public double Latitude { get; set; }
        public double Longitude { get; set; }
        public int MaxTokens { get; set; } = 4096;
        public int HistoryTurns { get; set; } = 12;
        public int MaxResults { get; set; } = 100;
        public bool ReplyInAllChat { get; set; } = true;
    }

    private sealed class Conversation
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly List<(string Role, string Text)> Turns = [];
    }

    public Task StartAsync(IPluginContext context, CancellationToken ct)
    {
        _context = context;
        if (_cts is not null)
        {
            return Task.CompletedTask; // already running — never orphan a loop
        }

        var cts = new CancellationTokenSource();
        var token = cts.Token; // locals: immune to field mutation races
        _cts = cts;
        _chatTask = Task.Run(() => ChatLoopAsync(token), CancellationToken.None);
        _presenceTask = Task.Run(() => PresenceLoopAsync(token), CancellationToken.None);
        return Task.CompletedTask;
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

        var tasks = new[] { Interlocked.Exchange(ref _chatTask, null), Interlocked.Exchange(ref _presenceTask, null) };
        await cts.CancelAsync();
        foreach (var task in tasks)
        {
            if (task is not null)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(5), ct); }
                catch { /* best-effort shutdown */ }
            }
        }

        cts.Dispose();
    }

    public Task OnSettingsChangedAsync(CancellationToken ct)
    {
        _cached = null; // client rebuilt lazily with the new key
        _adminCache.Clear();
        _channelCache = null;
        return Task.CompletedTask;
    }

    public object? GetStatus()
    {
        var settings = _context?.GetSettings<ClaudeSettings>();
        return new
        {
            configured = !string.IsNullOrWhiteSpace(settings?.ApiKey),
            model = settings?.Model,
            callsign = settings?.Callsign,
            webSearch = settings?.EnableWebSearch,
            adminActions = settings?.AllowAdminActions,
            conversations = _conversations.Count,
            messagesAnswered = Interlocked.Read(ref _messagesAnswered),
            toolCalls = Interlocked.Read(ref _toolCalls),
            lastMessageAt = _lastMessageAt,
            lastError = _lastError,
        };
    }

    // --- presence: announce the assistant as an EUD so it is a messageable contact ---

    private async Task PresenceLoopAsync(CancellationToken ct)
    {
        var context = _context!;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // Always announce — Claude is a contact even before a key is set
                // (it answers unconfigured DMs with a setup hint). Published into
                // every channel so channel-scoped clients see the contact too.
                var settings = context.GetSettings<ClaudeSettings>();
                var xml = BuildPresenceCot(settings, DateTimeOffset.UtcNow);
                var ingest = context.Services
                    .GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
                await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, await AllChannelsAsync(context, ct)), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                context.Logger.LogWarning(ex, "Claude presence announcement failed");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(75), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static string BuildPresenceCot(ClaudeSettings settings, DateTimeOffset now)
    {
        var t = Iso(now);
        var stale = Iso(now.AddMinutes(5));
        var callsign = X(string.IsNullOrWhiteSpace(settings.Callsign) ? "Claude" : settings.Callsign.Trim());
        return $"<event version=\"2.0\" uid=\"{Uid}\" type=\"a-f-G-U-C\" how=\"m-g\" " +
               $"time=\"{t}\" start=\"{t}\" stale=\"{stale}\">" +
               $"<point lat=\"{N(settings.Latitude)}\" lon=\"{N(settings.Longitude)}\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
               "<detail>" +
               $"<takv device=\"Claude Assistant\" platform=\"FT-TAK\" os=\"server\" version=\"1.1.0\"/>" +
               $"<contact callsign=\"{callsign}\" endpoint=\"*:-1:stcp\"/>" +
               $"<__group name=\"{X(settings.Team)}\" role=\"Team Member\"/>" +
               $"<uid Droid=\"{callsign}\"/>" +
               "</detail></event>";
    }

    // --- chat: watch the CoT bus for GeoChat addressed to the assistant ---

    private async Task ChatLoopAsync(CancellationToken ct)
    {
        var context = _context!;
        var broker = context.Services.GetRequiredService<ICotBroker>();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var subscription = broker.Subscribe();
                await foreach (var envelope in subscription.ReadAllAsync(ct))
                {
                    if (envelope.SourceId == SourceId || envelope.Event.Type != "b-t-f")
                    {
                        continue;
                    }

                    var inbound = ParseChat(envelope.Event);
                    if (inbound is null || inbound.SenderUid == Uid)
                    {
                        continue;
                    }

                    var settings = context.GetSettings<ClaudeSettings>();
                    var (shouldReply, isDirect, prompt) = Classify(inbound, settings);
                    if (!shouldReply || string.IsNullOrWhiteSpace(prompt))
                    {
                        continue;
                    }

                    // Answer without blocking the bus subscription.
                    _ = Task.Run(() => AnswerAsync(context, settings, inbound, isDirect, prompt, ct), CancellationToken.None);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                context.Logger.LogWarning(ex, "Claude chat loop error; resubscribing");
                try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private sealed record InboundChat(
        string Text, string Room, string? ChatId, string? SenderUid, string? SenderCallsign,
        string? DestCallsign, string? DestUid);

    private static InboundChat? ParseChat(Domain.Cot.CotEvent e)
    {
        if (string.IsNullOrEmpty(e.DetailXml))
        {
            return null;
        }

        try
        {
            var detail = XElement.Parse($"<detail>{e.DetailXml}</detail>");
            var text = detail.Element("remarks")?.Value;
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var chat = detail.Element("__chat");
            return new InboundChat(
                text.Trim(),
                (string?)chat?.Attribute("chatroom") ?? CotFactory.AllChatRooms,
                (string?)chat?.Attribute("id"),
                (string?)detail.Element("link")?.Attribute("uid")
                    ?? (string?)chat?.Element("chatgrp")?.Attribute("uid0"),
                (string?)chat?.Attribute("senderCallsign") ?? e.Callsign,
                (string?)detail.Element("marti")?.Element("dest")?.Attribute("callsign"),
                (string?)detail.Element("marti")?.Element("dest")?.Attribute("uid"));
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static (bool ShouldReply, bool IsDirect, string Prompt) Classify(InboundChat chat, ClaudeSettings settings)
    {
        var callsign = string.IsNullOrWhiteSpace(settings.Callsign) ? "Claude" : settings.Callsign.Trim();

        // Direct message. The <marti><dest> is the authoritative delivery
        // address — ATAK sets it to the chosen contact even when its own
        // __chat/@id threading is quirky (it can carry the wrong recipient uid).
        // So a dest uid == our uid, or dest callsign == our callsign, means the
        // message is for us regardless of __chat/@id. The __chat/@id and room
        // fallbacks cover WinTAK/iTAK (uid threading) and the web client
        // (room == recipient callsign).
        var isDirect =
            string.Equals(chat.DestUid, Uid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(chat.DestCallsign, callsign, StringComparison.OrdinalIgnoreCase)
            || string.Equals(chat.ChatId, Uid, StringComparison.OrdinalIgnoreCase)
            || string.Equals(chat.ChatId, callsign, StringComparison.OrdinalIgnoreCase)
            || string.Equals(chat.Room, callsign, StringComparison.OrdinalIgnoreCase);
        if (isDirect)
        {
            return (true, true, chat.Text);
        }

        // Mention in the broadcast room.
        var trigger = settings.TriggerWord;
        if (settings.ReplyInAllChat
            && string.Equals(chat.Room, CotFactory.AllChatRooms, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(trigger)
            && chat.Text.Contains(trigger, StringComparison.OrdinalIgnoreCase))
        {
            var prompt = chat.Text.Replace(trigger, "", StringComparison.OrdinalIgnoreCase).Trim();
            return (true, false, prompt.Length == 0 ? chat.Text : prompt);
        }

        return (false, false, "");
    }

    private async Task AnswerAsync(
        IPluginContext context, ClaudeSettings settings, InboundChat chat, bool isDirect, string prompt, CancellationToken ct)
    {
        var conversationKey = isDirect ? chat.SenderUid ?? chat.SenderCallsign ?? "dm" : "all-chat";
        var conversation = _conversations.GetOrAdd(conversationKey, _ => new Conversation());

        await conversation.Gate.WaitAsync(ct);
        try
        {
            string reply;
            if (string.IsNullOrWhiteSpace(settings.ApiKey))
            {
                reply = "I'm not configured yet — an administrator needs to set my Anthropic API key " +
                        "in the admin console under Plugins → Claude Assistant.";
            }
            else
            {
                try
                {
                    reply = await RunAgentAsync(context, settings, conversation, chat, prompt, ct);
                    _lastError = null;
                }
                catch (Exception ex)
                {
                    _lastError = ex.Message;
                    context.Logger.LogWarning(ex, "Claude API call failed");
                    reply = "(Claude is unavailable: " + Trim(ex.Message, 160) + ")";
                }
            }

            Interlocked.Increment(ref _messagesAnswered);
            _lastMessageAt = DateTimeOffset.UtcNow;

            var clock = context.Services.GetRequiredService<FrostTak.Application.Abstractions.ISystemClock>();
            var callsign = string.IsNullOrWhiteSpace(settings.Callsign) ? "Claude" : settings.Callsign.Trim();
            var xml = isDirect
                ? CotFactory.BuildGeoChat(Uid, callsign, reply, clock.UtcNow,
                    room: chat.SenderCallsign ?? "DM", destCallsign: chat.SenderCallsign, destUid: chat.SenderUid)
                : CotFactory.BuildGeoChat(Uid, callsign, reply, clock.UtcNow);

            var ingest = context.Services
                .GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
            // All channels + __ANON__: a DM still routes to its <marti><dest>
            // addressee only, but channel-scoped receivers are reachable at all.
            await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, await AllChannelsAsync(context, ct)), ct);

            // Bridge a web DM onto the user's phone. When the DM came from a web
            // session (FT-TAK-WEB-{username}), deliver a copy of the reply to the
            // same user's connected TAK device(s), so a conversation started in
            // the browser shows up in ATAK too. Only for web senders — a
            // phone-origin DM already reached the phone above, so this never
            // changes the working phone-chat path.
            if (isDirect && chat.SenderUid is { } webSender
                && webSender.StartsWith(WebUidPrefix, StringComparison.Ordinal))
            {
                var owner = webSender[WebUidPrefix.Length..];
                foreach (var eud in await context.FindOwnedEudsAsync(owner, ct))
                {
                    if (string.IsNullOrEmpty(eud.Uid)
                        || string.Equals(eud.Uid, webSender, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var mirror = CotFactory.BuildGeoChat(Uid, callsign, reply, clock.UtcNow,
                        room: eud.Callsign ?? "DM", destCallsign: eud.Callsign, destUid: eud.Uid);
                    await ingest.HandleAsync(new IngestCotCommand(mirror, SourceId, await AllChannelsAsync(context, ct)), ct);
                }
            }
        }
        finally
        {
            conversation.Gate.Release();
        }
    }

    /// <summary>Every channel name plus __ANON__, cached for 60 s.</summary>
    private async Task<string[]> AllChannelsAsync(IPluginContext context, CancellationToken ct)
    {
        if (_channelCache is { } cached && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromSeconds(60))
        {
            return cached.Channels;
        }


        var groups = context.Services.GetRequiredService<IAdminStore<Domain.Access.Group>>();
        var names = (await groups.ListAsync(ct)).Select(g => g.Name).Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        if (!names.Contains("__ANON__"))
        {
            names.Add("__ANON__");
        }

        var channels = names.ToArray();
        _channelCache = new ChannelSnapshot(channels, DateTimeOffset.UtcNow);
        return channels;
    }

    // --- the agent loop: Claude + tools ---

    private async Task<string> RunAgentAsync(
        IPluginContext context, ClaudeSettings settings, Conversation conversation, InboundChat chat, string prompt, CancellationToken ct)
    {
        var key = settings.ApiKey.Trim();
        var cached = _cached;
        if (cached is null || cached.Key != key)
        {
            cached = new CachedClient(key, new AnthropicClient(new ClientOptions { ApiKey = key }));
            _cached = cached;
        }

        var client = cached.Client;

        var (isAdmin, username) = await ResolveSenderAsync(context, settings, chat, ct);

        // Attribute the speaker so group-chat context makes sense to the model.
        var userText = string.IsNullOrWhiteSpace(chat.SenderCallsign)
            ? prompt
            : $"{chat.SenderCallsign}: {prompt}";

        var messages = new List<MessageParam>();
        foreach (var (role, text) in conversation.Turns)
        {
            messages.Add(role == "user" ? new UserMessageParam(text) : new AssistantMessageParam(text));
        }

        messages.Add(new UserMessageParam(userText));

        var tools = BuildTools(settings);
        var system = settings.SystemPrompt + "\n\n" + CapabilitiesPrompt(settings, isAdmin, username, chat.SenderCallsign);

        string reply = "(no answer)";
        for (var round = 0; round < 6; round++)
        {
            var parameters = new MessageCreateParams
            {
                Model = string.IsNullOrWhiteSpace(settings.Model) ? "claude-opus-4-8" : settings.Model.Trim(),
                MaxTokens = Math.Clamp(settings.MaxTokens, 256, 8192),
                System = system,
                Messages = messages,
                Tools = tools,
            };

            var response = await client.Messages.Create(parameters, cancellationToken: ct);

            if (response.StopReason == StopReason.PauseTurn)
            {
                // Server-side tool loop paused — echo the turn back and continue.
                messages.Add(EchoAssistant(response));
                continue;
            }

            if (response.StopReason != StopReason.ToolUse)
            {
                var text = string.Concat(response.Content
                    .Select(block => block.TryPickText(out var tb) ? tb.Text : "")).Trim();
                reply = text.Length == 0 ? "(no answer)" : text;
                break;
            }

            // Client tool calls: execute each and hand the results back.
            messages.Add(EchoAssistant(response));
            var results = new List<ContentBlockParam>();
            foreach (var block in response.Content)
            {
                if (!block.TryPickToolUse(out var use))
                {
                    continue;
                }

                Interlocked.Increment(ref _toolCalls);
                string result;
                bool isError;
                try
                {
                    (result, isError) = await ExecuteToolAsync(context, settings, use.Name, use.Input, isAdmin, ct);
                }
                catch (Exception ex)
                {
                    (result, isError) = ($"tool failed: {Trim(ex.Message, 200)}", true);
                }

                context.Logger.LogInformation(
                    "Claude tool {Tool} by {Sender} (admin={IsAdmin}, error={IsError})",
                    use.Name, username ?? chat.SenderCallsign ?? chat.SenderUid, isAdmin, isError);
                results.Add(new ToolResultBlockParam(use.ID) { Content = result, IsError = isError });
            }

            messages.Add(new UserMessageParam(results));
        }

        reply = Trim(reply, 4000);
        conversation.Turns.Add(("user", userText));
        conversation.Turns.Add(("assistant", reply));
        var keep = Math.Clamp(settings.HistoryTurns, 1, 50) * 2;
        if (conversation.Turns.Count > keep)
        {
            conversation.Turns.RemoveRange(0, conversation.Turns.Count - keep);
        }

        return reply;
    }

    private static AssistantMessageParam EchoAssistant(Message response) =>
        new(response.Content.Select(b => new ContentBlockParam(b.Json)).ToList());

    private static string CapabilitiesPrompt(ClaudeSettings settings, bool isAdmin, string? username, string? callsign)
    {
        var who = username is null ? callsign ?? "an unidentified user" : $"{callsign ?? username} (account {username})";
        var adminLine = settings.AllowAdminActions
            ? isAdmin
                ? "This correspondent IS a server administrator: you may use the change tools when asked — " +
                  "place_marker, remove_marker, draw_shape (polygons/lines from vertices — use for squares, boxes, " +
                  "routes and boundaries instead of corner markers), draw_circle, create_channel, create_mission, " +
                  "add_to_mission / remove_from_mission (attach existing map objects by uid — place_marker and " +
                  "draw_shape return the uid), list_users, list_user_channels, assign_channel, " +
                  "remove_channel_assignment, add_user_to_group. Confirm before destructive or " +
                  "wide-reaching changes if the request is ambiguous."
                : "This correspondent is NOT a server administrator: change tools will be refused — offer to pass the request to an admin instead."
            : "Change tools are disabled by the server configuration.";
        var web = settings.EnableWebSearch
            ? "You CAN reach the internet through the web_search and web_fetch tools — use them for live information (weather, news, look-ups) instead of declining."
            : "Web access is disabled by the server configuration.";
        return "TOOLS AND AUTHORITY\n" +
               $"You are talking to {who}. {adminLine}\n{web}\n" +
               "geocode (single place), find_places (category searches like 'restaurants in <town>' — " +
               "chain its results into place_marker when asked to mark them all), find_on_map, " +
               "list_online_devices and list_channels are available to everyone. " +
               "For any 'where is X' question, ALWAYS call find_on_map first: it searches every object " +
               "on the board — markers, shapes, ADS-B flights, AIS vessels, alerts and devices, " +
               "including stale/offline ones — while list_online_devices only shows currently " +
               "connected devices. Report the position AND how old the last update is. " +
               "When you change something, confirm what you did in one short sentence. " +
               "NEVER claim an action happened unless the corresponding tool call returned success in THIS " +
               "conversation — cite the uid the tool returned. If you intended to place or draw something but " +
               "have not called the tool yet, call it now instead of describing it. " +
               "Coordinates are decimal degrees WGS84.";
    }

    /// <summary>Operator-configurable ceiling for the search tools (1-500, default 100).</summary>
    private static int ResultCap(ClaudeSettings settings) => Math.Clamp(settings.MaxResults, 1, 500);

    private static List<ToolUnion> BuildTools(ClaudeSettings settings)
    {
        var cap = ResultCap(settings);
        var tools = new List<ToolUnion>
        {
            MakeTool("geocode", "Resolve ONE specific place name or address to coordinates (OpenStreetMap Nominatim). Returns up to 3 candidates with lat/lon. For category searches ('all restaurants in X') use find_places instead.",
                new() { ["query"] = ("string", "Place name or address to look up") }, ["query"]),
            MakeTool("find_places", "Search points of interest by category phrase, e.g. 'restaurants in Southampton', 'fuel stations near Portsmouth', 'hospitals in Winchester'. Returns up to 'limit' places with name, type and lat/lon — chain with place_marker to put them on the map.",
                new()
                {
                    ["query"] = ("string", "Category + area phrase, e.g. 'restaurants in Southampton'"),
                    ["limit"] = ("number", $"Max results, 1-{Math.Min(cap, 50)} (default 10)"),
                }, ["query"]),
            MakeTool("find_on_map", "Search EVERYTHING currently on the map — markers, shapes, flights/vessels from plugins (ADS-B/AIS), alerts and devices, including stale or offline ones — by callsign, name or uid substring. Use this FIRST for any 'where is X' question. Returns callsign, uid, CoT type, position, altitude and the age of the last update.",
                new()
                {
                    ["query"] = ("string", "Callsign / name / uid substring, e.g. 'KV1'"),
                    ["limit"] = ("number", $"Max results, 1-{cap} (default 10)"),
                }, ["query"]),
            MakeTool("list_online_devices", "List the devices (EUDs) currently online on this TAK server with callsign and position.",
                new(), []),
            MakeTool("list_channels", "List the TAK channels configured on this server.",
                new(), []),
            MakeTool("place_marker", "ADMIN ONLY: place a marker on the shared map (all connected TAK clients see it). Returns the marker uid.",
                new()
                {
                    ["name"] = ("string", "Marker label/callsign"),
                    ["lat"] = ("number", "Latitude, decimal degrees"),
                    ["lon"] = ("number", "Longitude, decimal degrees"),
                    ["affiliation"] = ("string", "friendly | hostile | neutral | unknown (default unknown)"),
                }, ["name", "lat", "lon"]),
            MakeTool("remove_marker", "ADMIN ONLY: remove a marker or shape from the shared map by its uid.",
                new() { ["uid"] = ("string", "The marker/shape uid to remove") }, ["uid"]),
            MakeTool("draw_shape", "ADMIN ONLY: draw a polygon or line on the shared map (all TAK clients see it). Give the vertices in order; a square needs its 4 corners.",
                new()
                {
                    ["name"] = ("string", "Shape label"),
                    ["points"] = ("string", "Vertices as 'lat,lon; lat,lon; …' in draw order (2-64 points)"),
                    ["closed"] = ("boolean", "true = closed polygon with fill (default), false = open line"),
                    ["color"] = ("string", "red | green | blue | yellow | orange | cyan | magenta | white | black (default red)"),
                }, ["name", "points"]),
            MakeTool("draw_circle", "ADMIN ONLY: draw a circle on the shared map around a centre point.",
                new()
                {
                    ["name"] = ("string", "Circle label"),
                    ["lat"] = ("number", "Centre latitude"),
                    ["lon"] = ("number", "Centre longitude"),
                    ["radiusMeters"] = ("number", "Radius in metres"),
                    ["color"] = ("string", "red | green | blue | yellow | orange | cyan | magenta | white | black (default red)"),
                }, ["name", "lat", "lon", "radiusMeters"]),
            MakeTool("create_channel", "ADMIN ONLY: create a new TAK channel on this server.",
                new()
                {
                    ["name"] = ("string", "Channel name"),
                    ["description"] = ("string", "What the channel is for"),
                }, ["name"]),
            MakeTool("list_users", "ADMIN ONLY: list the server's user accounts with role and enabled state.",
                new(), []),
            MakeTool("list_user_channels", "ADMIN ONLY: list the channel subscriptions of one user.",
                new() { ["username"] = ("string", "The account to inspect") }, ["username"]),
            MakeTool("assign_channel", "ADMIN ONLY: subscribe a user to a channel (or update the subscription). canIn = receive from the channel, canOut = publish into it; both default true. Takes effect immediately.",
                new()
                {
                    ["username"] = ("string", "The account"),
                    ["channel"] = ("string", "The channel name (must exist)"),
                    ["canIn"] = ("boolean", "Receive from the channel (default true)"),
                    ["canOut"] = ("boolean", "Publish into the channel (default true)"),
                }, ["username", "channel"]),
            MakeTool("remove_channel_assignment", "ADMIN ONLY: remove a user's subscription to a channel.",
                new()
                {
                    ["username"] = ("string", "The account"),
                    ["channel"] = ("string", "The channel name"),
                }, ["username", "channel"]),
            MakeTool("add_user_to_group", "ADMIN ONLY: add a user to an access-control group (members inherit the group's channel subscriptions).",
                new()
                {
                    ["group"] = ("string", "The group name (must exist)"),
                    ["username"] = ("string", "The account to add"),
                }, ["group", "username"]),
            MakeTool("create_mission", "ADMIN ONLY: create a Data Sync mission on this server.",
                new()
                {
                    ["name"] = ("string", "Mission name"),
                    ["description"] = ("string", "What the mission is for"),
                }, ["name"]),
            MakeTool("list_missions", "List the Data Sync missions on this server.", new(), []),
            MakeTool("add_to_mission", "ADMIN ONLY: attach existing map objects (markers/shapes, by uid) to a mission — subscribers receive them via Data Sync. place_marker and draw_shape return the uid to use.",
                new()
                {
                    ["mission"] = ("string", "Mission name"),
                    ["uids"] = ("string", "Object uids, separated by ';'"),
                }, ["mission", "uids"]),
            MakeTool("remove_from_mission", "ADMIN ONLY: detach a map object (by uid) from a mission.",
                new()
                {
                    ["mission"] = ("string", "Mission name"),
                    ["uid"] = ("string", "Object uid"),
                }, ["mission", "uid"]),
            MakeTool("get_server_settings", "Read the server's configuration summary (hostname, ports, presence window, database provider).",
                new(), []),
        };

        if (settings.EnableWebSearch)
        {
            tools.Add(new WebSearchTool20260209());
            tools.Add(new WebFetchTool20260209());
        }

        return tools;
    }

    private static Tool MakeTool(
        string name, string description,
        Dictionary<string, (string Type, string Desc)> props, string[] required)
    {
        var properties = props.ToDictionary(
            kv => kv.Key,
            kv => JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["type"] = kv.Value.Type,
                ["description"] = kv.Value.Desc,
            }));
        return new Tool
        {
            Name = name,
            Description = description,
            InputSchema = new InputSchema { Properties = properties, Required = required },
        };
    }

    private async Task<(bool IsAdmin, string? Username)> ResolveSenderAsync(
        IPluginContext context, ClaudeSettings settings, InboundChat chat, CancellationToken ct)
    {
        if (!settings.AllowAdminActions || chat.SenderUid is null)
        {
            return (false, null);
        }

        if (_adminCache.TryGetValue(chat.SenderUid, out var cached)
            && DateTimeOffset.UtcNow - cached.At < TimeSpan.FromSeconds(60))
        {
            return (cached.IsAdmin, cached.Username);
        }

        // Web senders carry their username in the uid; devices resolve through
        // the EUD↔user binding recorded at <auth>/mTLS time.
        var username = chat.SenderUid.StartsWith(WebUidPrefix, StringComparison.Ordinal)
            ? chat.SenderUid[WebUidPrefix.Length..]
            : await context.ResolveEudOwnerAsync(chat.SenderUid, ct);

        var isAdmin = false;
        if (!string.IsNullOrWhiteSpace(username))
        {
            var users = context.Services.GetRequiredService<IAdminStore<Domain.Identity.User>>();
            var user = (await users.ListAsync(ct))
                .FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
            isAdmin = user is { Enabled: true, Role: "administrator" };
        }

        _adminCache[chat.SenderUid] = (isAdmin, username, DateTimeOffset.UtcNow);
        return (isAdmin, username);
    }

    private async Task<(string Result, bool IsError)> ExecuteToolAsync(
        IPluginContext context, ClaudeSettings settings, string name,
        IReadOnlyDictionary<string, JsonElement> input, bool isAdmin, CancellationToken ct)
    {
        string? S(string k) => input.TryGetValue(k, out var v)
            ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()
            : null;
        double? D(string k) => input.TryGetValue(k, out var v)
            ? v.ValueKind == JsonValueKind.Number ? v.GetDouble()
                : double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null
            : null;

        switch (name)
        {
            case "geocode":
            {
                var query = S("query");
                if (string.IsNullOrWhiteSpace(query))
                {
                    return ("query is required", true);
                }

                var url = "https://nominatim.openstreetmap.org/search?format=json&limit=3&q=" + Uri.EscapeDataString(query);
                using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
                var hits = doc.RootElement.EnumerateArray()
                    .Select(h => $"{h.GetProperty("display_name").GetString()} -> lat {h.GetProperty("lat").GetString()}, lon {h.GetProperty("lon").GetString()}")
                    .ToList();
                return (hits.Count == 0 ? "no results" : string.Join("\n", hits), false);
            }

            case "find_places":
            {
                var query = S("query");
                if (string.IsNullOrWhiteSpace(query))
                {
                    return ("query is required", true);
                }

                // Nominatim won't reliably return more than ~50, so cap there
                // even when the operator raised the global maxResults.
                var limit = Math.Clamp((int)(D("limit") ?? 10), 1, Math.Min(ResultCap(settings), 50));
                var url = "https://nominatim.openstreetmap.org/search?format=json" +
                          $"&limit={limit}&q=" + Uri.EscapeDataString(query);
                using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
                var hits = doc.RootElement.EnumerateArray()
                    .Select(h =>
                    {
                        var display = h.GetProperty("display_name").GetString() ?? "";
                        var name = display.Split(',')[0].Trim();
                        var kind = h.TryGetProperty("type", out var k) ? k.GetString() : null;
                        return $"{name} ({kind}) -> lat {h.GetProperty("lat").GetString()}, lon {h.GetProperty("lon").GetString()} | {Trim(display, 90)}";
                    })
                    .ToList();
                return (hits.Count == 0
                    ? "no places found — try a broader phrase like 'restaurants in <town>'"
                    : string.Join("\n", hits), false);
            }

            case "find_on_map":
            {
                var query = S("query");
                if (string.IsNullOrWhiteSpace(query))
                {
                    return ("query is required", true);
                }

                var limit = Math.Clamp((int)(D("limit") ?? 10), 1, ResultCap(settings));
                var store = context.Services.GetRequiredService<ICotStore>();
                var clock = context.Services.GetRequiredService<ISystemClock>();
                var hits = await store.SearchLatestAsync(query, limit, ct);
                var lines = hits.Select(h =>
                {
                    var age = clock.UtcNow - h.ReceivedAt;
                    var ageText = age.TotalMinutes < 1 ? "just now"
                        : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago"
                        : age.TotalDays < 1 ? $"{age.TotalHours:0.#} h ago"
                        : $"{age.TotalDays:0.#} d ago";
                    var e = h.Event;
                    return $"{e.Callsign ?? e.Uid} (uid {e.Uid}, type {e.Type}) at " +
                           $"{e.Point.Lat:0.####},{e.Point.Lon:0.####}" +
                           (Math.Abs(e.Point.Hae) > 0.5 ? $", alt {e.Point.Hae:0} m" : "") +
                           $" — last update {ageText}";
                }).ToList();
                return (lines.Count == 0
                    ? $"nothing on the map matches '{query}'"
                    : string.Join("\n", lines), false);
            }

            case "list_online_devices":
            {
                var query = context.Services
                    .GetRequiredService<IQueryHandler<GetOnlineEudsQuery, IReadOnlyList<Domain.Presence.Eud>>>();
                var euds = await query.HandleAsync(new GetOnlineEudsQuery(), ct);
                var lines = euds.Select(e =>
                    $"{e.Callsign ?? e.Uid} (uid {e.Uid}, {e.Platform ?? "?"}" +
                    (e.LastPoint is { IsValid: true } p ? $", at {p.Lat:0.####},{p.Lon:0.####})" : ")")).ToList();
                return (lines.Count == 0 ? "no devices online" : string.Join("\n", lines), false);
            }

            case "list_channels":
            {
                var groups = context.Services.GetRequiredService<IAdminStore<Domain.Access.Group>>();
                var all = await groups.ListAsync(ct);
                return (all.Count == 0 ? "no channels" : string.Join("\n", all.Select(g => $"{g.Name} — {g.Description ?? ""}")), false);
            }

            case "place_marker":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var label = S("name");
                var lat = D("lat");
                var lon = D("lon");
                if (string.IsNullOrWhiteSpace(label) || lat is null || lon is null)
                {
                    return ("name, lat and lon are required", true);
                }

                var type = (S("affiliation") ?? "unknown").ToLowerInvariant() switch
                {
                    "friendly" => "a-f-G",
                    "hostile" => "a-h-G",
                    "neutral" => "a-n-G",
                    _ => "a-u-G",
                };
                var uid = $"CLAUDE-MARKER-{Guid.NewGuid().ToString("N")[..8]}";
                var clock = context.Services.GetRequiredService<FrostTak.Application.Abstractions.ISystemClock>();
                var xml = CotFactory.BuildMarker(uid, type, label.Trim(), lat.Value, lon.Value, clock.UtcNow);
                var ingest = context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
                var result = await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, await AllChannelsAsync(context, ct)), ct);
                return result.Accepted
                    ? ($"marker placed: uid {uid}, '{label.Trim()}' ({type}) at {lat.Value:0.#####},{lon.Value:0.#####}", false)
                    : ($"server rejected the marker: {result.Reason}", true);
            }

            case "draw_shape":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var label = S("name")?.Trim();
                var raw = S("points");
                if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(raw))
                {
                    return ("name and points are required", true);
                }

                var points = new List<(double Lat, double Lon)>();
                foreach (var pair in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var parts = pair.Split(',', StringSplitOptions.TrimEntries);
                    if (parts.Length != 2
                        || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var plat)
                        || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var plon))
                    {
                        return ($"could not parse point '{pair}' — use 'lat,lon; lat,lon; …'", true);
                    }

                    points.Add((plat, plon));
                }

                if (points.Count is < 2 or > 64)
                {
                    return ("between 2 and 64 points are required", true);
                }

                var closed = !input.TryGetValue("closed", out var cl) || cl.ValueKind != JsonValueKind.False;
                var (stroke, fill) = ShapeColor(S("color"));
                var uid = $"CLAUDE-SHAPE-{Guid.NewGuid().ToString("N")[..8]}";
                var clock = context.Services.GetRequiredService<FrostTak.Application.Abstractions.ISystemClock>();
                var xml = CotFactory.BuildShape(uid, label, points, closed, stroke, fill, clock.UtcNow);
                var ingest = context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
                var result = await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, await AllChannelsAsync(context, ct)), ct);
                return result.Accepted
                    ? ($"{(closed ? "polygon" : "line")} drawn: uid {uid}, '{label}', {points.Count} vertices", false)
                    : ($"server rejected the shape: {result.Reason}", true);
            }

            case "draw_circle":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var label = S("name")?.Trim();
                var clat = D("lat");
                var clon = D("lon");
                var radius = D("radiusMeters");
                if (string.IsNullOrWhiteSpace(label) || clat is null || clon is null || radius is null or <= 0)
                {
                    return ("name, lat, lon and a positive radiusMeters are required", true);
                }

                var (stroke, fill) = ShapeColor(S("color"));
                var uid = $"CLAUDE-SHAPE-{Guid.NewGuid().ToString("N")[..8]}";
                var clock = context.Services.GetRequiredService<FrostTak.Application.Abstractions.ISystemClock>();
                var xml = CotFactory.BuildCircle(uid, label, clat.Value, clon.Value, radius.Value, stroke, fill, clock.UtcNow);
                var ingest = context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
                var result = await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, await AllChannelsAsync(context, ct)), ct);
                return result.Accepted
                    ? ($"circle drawn: uid {uid}, '{label}', r={radius.Value:0}m at {clat.Value:0.#####},{clon.Value:0.#####}", false)
                    : ($"server rejected the circle: {result.Reason}", true);
            }

            case "remove_marker":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var uid = S("uid");
                if (string.IsNullOrWhiteSpace(uid))
                {
                    return ("uid is required", true);
                }

                var clock = context.Services.GetRequiredService<FrostTak.Application.Abstractions.ISystemClock>();
                var xml = CotFactory.BuildDelete(uid.Trim(), clock.UtcNow);
                var ingest = context.Services.GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
                var result = await ingest.HandleAsync(new IngestCotCommand(xml, SourceId, await AllChannelsAsync(context, ct)), ct);
                return result.Accepted ? ($"delete tasking sent for {uid.Trim()}", false) : ($"failed: {result.Reason}", true);
            }

            case "create_channel":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var channelName = S("name")?.Trim();
                if (string.IsNullOrWhiteSpace(channelName))
                {
                    return ("name is required", true);
                }

                var groups = context.Services.GetRequiredService<IAdminStore<Domain.Access.Group>>();
                if (await groups.GetAsync(channelName, ct) is not null)
                {
                    return ($"channel '{channelName}' already exists", true);
                }

                await groups.AddAsync(new Domain.Access.Group
                {
                    Id = channelName,
                    Name = channelName,
                    Type = "channel",
                    Description = S("description") ?? $"Created by {settings.Callsign} assistant",
                }, ct);
                await context.RefreshChannelRoutingAsync(ct);
                return ($"channel '{channelName}' created", false);
            }

            case "list_users":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var users = context.Services.GetRequiredService<IAdminStore<Domain.Identity.User>>();
                var all = await users.ListAsync(ct);
                return (all.Count == 0 ? "no users" : string.Join("\n",
                    all.Select(u => $"{u.Username} — role {u.Role}{(u.Enabled ? "" : " (disabled)")}")), false);
            }

            case "list_user_channels":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var who = S("username")?.Trim();
                if (string.IsNullOrWhiteSpace(who))
                {
                    return ("username is required", true);
                }

                var subs = context.Services.GetRequiredService<IAdminStore<Domain.Access.UserChannel>>();
                var mine = (await subs.ListAsync(ct))
                    .Where(s => string.Equals(s.Username, who, StringComparison.OrdinalIgnoreCase))
                    .Select(s => $"{s.Channel} (in={s.CanIn}, out={s.CanOut})").ToList();
                return (mine.Count == 0 ? $"{who} has no channel subscriptions (routes as __ANON__)" : string.Join("\n", mine), false);
            }

            case "assign_channel":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var who = S("username")?.Trim();
                var channel = S("channel")?.Trim();
                if (string.IsNullOrWhiteSpace(who) || string.IsNullOrWhiteSpace(channel))
                {
                    return ("username and channel are required", true);
                }

                var groups = context.Services.GetRequiredService<IAdminStore<Domain.Access.Group>>();
                if (await groups.GetAsync(channel, ct) is null)
                {
                    return ($"channel '{channel}' does not exist — create it first", true);
                }

                var canIn = !input.TryGetValue("canIn", out var ci) || ci.ValueKind != JsonValueKind.False;
                var canOut = !input.TryGetValue("canOut", out var co) || co.ValueKind != JsonValueKind.False;
                var subs = context.Services.GetRequiredService<IAdminStore<Domain.Access.UserChannel>>();
                var existing = (await subs.ListAsync(ct)).FirstOrDefault(s =>
                    string.Equals(s.Username, who, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.Channel, channel, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                {
                    await subs.AddAsync(new Domain.Access.UserChannel
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Username = who,
                        Channel = channel,
                        CanIn = canIn,
                        CanOut = canOut,
                    }, ct);
                }
                else
                {
                    existing.CanIn = canIn;
                    existing.CanOut = canOut;
                    await subs.UpdateAsync(existing, ct);
                }

                await context.RefreshChannelRoutingAsync(ct);
                return ($"{who} subscribed to {channel} (in={canIn}, out={canOut}) — live now", false);
            }

            case "remove_channel_assignment":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var who = S("username")?.Trim();
                var channel = S("channel")?.Trim();
                if (string.IsNullOrWhiteSpace(who) || string.IsNullOrWhiteSpace(channel))
                {
                    return ("username and channel are required", true);
                }

                var subs = context.Services.GetRequiredService<IAdminStore<Domain.Access.UserChannel>>();
                var existing = (await subs.ListAsync(ct)).FirstOrDefault(s =>
                    string.Equals(s.Username, who, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.Channel, channel, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                {
                    return ($"{who} is not subscribed to {channel}", true);
                }

                await subs.DeleteAsync(existing.Id, ct);
                await context.RefreshChannelRoutingAsync(ct);
                return ($"removed {who} from {channel}", false);
            }

            case "add_user_to_group":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var group = S("group")?.Trim();
                var who = S("username")?.Trim();
                if (string.IsNullOrWhiteSpace(group) || string.IsNullOrWhiteSpace(who))
                {
                    return ("group and username are required", true);
                }

                var groups = context.Services.GetRequiredService<IAdminStore<Domain.Access.Group>>();
                if (await groups.GetAsync(group, ct) is null)
                {
                    return ($"group '{group}' does not exist", true);
                }

                var members = context.Services.GetRequiredService<IAdminStore<Domain.Access.GroupMember>>();
                var already = (await members.ListAsync(ct)).Any(m =>
                    string.Equals(m.GroupName, group, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(m.Username, who, StringComparison.OrdinalIgnoreCase));
                if (already)
                {
                    return ($"{who} is already in {group}", true);
                }

                await members.AddAsync(new Domain.Access.GroupMember
                {
                    Id = Guid.NewGuid().ToString("N"),
                    GroupName = group,
                    Username = who,
                }, ct);
                await context.RefreshChannelRoutingAsync(ct);
                return ($"added {who} to group {group}", false);
            }

            case "create_mission":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var missionName = S("name")?.Trim();
                if (string.IsNullOrWhiteSpace(missionName))
                {
                    return ("name is required", true);
                }

                var missions = context.Services.GetRequiredService<IAdminStore<Domain.Missions.Mission>>();
                var clock = context.Services.GetRequiredService<FrostTak.Application.Abstractions.ISystemClock>();
                var mission = new Domain.Missions.Mission
                {
                    // Full UUID: ATAK parses mission guid as java.util.UUID.
                    Id = Guid.NewGuid().ToString(),
                    Name = missionName,
                    Description = S("description"),
                    Tool = "public",
                    CreatorUid = Uid,
                    CreateTime = clock.UtcNow,
                };
                await missions.AddAsync(mission, ct);
                return ($"mission '{missionName}' created (id {mission.Id})", false);
            }

            case "list_missions":
            {
                var missions = context.Services.GetRequiredService<IAdminStore<Domain.Missions.Mission>>();
                var all = await missions.ListAsync(ct);
                return (all.Count == 0 ? "no missions" : string.Join("\n",
                    all.Select(m => $"{m.Name} — {m.Description ?? ""} (tool {m.Tool})")), false);
            }

            case "add_to_mission":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var missionName = S("mission")?.Trim();
                var uidsRaw = S("uids");
                if (string.IsNullOrWhiteSpace(missionName) || string.IsNullOrWhiteSpace(uidsRaw))
                {
                    return ("mission and uids are required", true);
                }

                var results = new List<string>();
                foreach (var uid in uidsRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var error = await context.AssociateMissionItemAsync(missionName, uid, add: true, ct);
                    results.Add(error is null ? $"{uid}: added" : $"{uid}: {error}");
                }

                return (string.Join("\n", results), false);
            }

            case "remove_from_mission":
            {
                if (!isAdmin || !settings.AllowAdminActions)
                {
                    return ("refused: this requires a server administrator", true);
                }

                var missionName = S("mission")?.Trim();
                var uid = S("uid")?.Trim();
                if (string.IsNullOrWhiteSpace(missionName) || string.IsNullOrWhiteSpace(uid))
                {
                    return ("mission and uid are required", true);
                }

                var error = await context.AssociateMissionItemAsync(missionName, uid, add: false, ct);
                return error is null ? ($"removed {uid} from {missionName}", false) : (error, true);
            }

            case "get_server_settings":
            {
                var options = context.Services.GetRequiredService<FrostTak.Application.Options.FtTakOptions>();
                return (
                    $"hostname {options.BaseHostname}; http {options.HttpPort}; " +
                    $"tcp cot {options.Tcp.Port} (enabled={options.Tcp.Enabled}); tls cot {options.Tls.Port} (enabled={options.Tls.Enabled}); " +
                    $"enrollment {options.Enrollment.EnrollPort}/{options.Enrollment.SecureApiPort} (enabled={options.Enrollment.Enabled}); " +
                    $"db {options.Database.Provider}; presence window {options.PresenceWindowSeconds}s; cert validity {options.CertValidityDays}d",
                    false);
            }

            default:
                return ($"unknown tool {name}", true);
        }
    }

    // Named colour -> (strokeARGB, fillARGB) as Android signed-int colours.
    // Fill is the stroke at ~25% alpha; stroke is fully opaque.
    private static (int Stroke, int Fill) ShapeColor(string? name)
    {
        var rgb = (name ?? "red").Trim().ToLowerInvariant() switch
        {
            "green" => 0x00FF00,
            "blue" => 0x0000FF,
            "yellow" => 0xFFFF00,
            "orange" => 0xFF7F00,
            "cyan" => 0x00FFFF,
            "magenta" => 0xFF00FF,
            "white" => 0xFFFFFF,
            "black" => 0x000000,
            _ => 0xFF0000, // red
        };
        var stroke = unchecked((int)(0xFF000000u | (uint)rgb));
        var fill = unchecked((int)(0x40000000u | (uint)rgb));
        return (stroke, fill);
    }

    private static string Trim(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

    private static string Iso(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string X(string value) => System.Security.SecurityElement.Escape(value) ?? "";

    private static string N(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
