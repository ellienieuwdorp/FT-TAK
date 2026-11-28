using System.Xml.Linq;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Ports;
using FrostTak.Domain.Cot;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// GeoChat for the web client. Messages are ordinary <c>b-t-f</c> CoT events:
/// history is a typed query over the CoT journal (no separate chat table), and a
/// web-sent message goes through the normal ingest path so it is persisted and
/// fanned out to every connected ATAK/iTAK client like device-originated chat.
/// </summary>
public static class ChatEndpoints
{
    public static void MapChatEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/chat", async (int? limit, ICotStore store, CancellationToken ct) =>
        {
            var events = await store.GetRecentByTypePrefixAsync("b-t-f", Math.Clamp(limit ?? 200, 1, 1000), ct);
            // Journal returns newest-first; the chat panel wants newest last.
            return Results.Ok(events.Reverse().Select(ToDto).Where(m => m is not null));
        });

        api.MapPost("/chat", async (
            ChatSendRequest req, HttpContext ctx, ISystemClock clock,
            IAdminStore<AuthToken> tokens,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Text))
            {
                return Results.BadRequest(new { error = "text is required" });
            }

            // Sender identity = the logged-in web user (bearer already validated
            // by the auth middleware).
            var bearer = AuthMiddleware.ExtractBearer(ctx);
            var token = bearer is null ? null : await tokens.GetAsync(bearer, ct);
            var username = token?.Username ?? "operator";
            var senderUid = $"FT-TAK-WEB-{username}";

            // Optional direct message: `to` is the recipient's callsign (and
            // `toUid` its EUD uid for correct ATAK threading) — the GeoChat gets
            // a <marti><dest/> so only that client receives it.
            var to = string.IsNullOrWhiteSpace(req.To) ? null : req.To.Trim();
            var toUid = string.IsNullOrWhiteSpace(req.ToUid) ? null : req.ToUid.Trim();

            var xml = CotFactory.BuildGeoChat(
                senderUid, username, req.Text.Trim(), clock.UtcNow,
                room: to ?? CotFactory.AllChatRooms, destCallsign: to, destUid: toUid);
            var result = await ingest.HandleAsync(new IngestCotCommand(xml, $"web:{username}"), ct);
            return result.Accepted
                ? Results.Ok(new { uid = result.Event!.Uid })
                : Results.BadRequest(new { error = result.Reason });
        });
    }

    // Project a stored b-t-f event into the chat DTO; detail shapes vary between
    // ATAK versions, so parse defensively and fall back to event-level fields.
    private static object? ToDto(CotEvent e)
    {
        string? text = null, room = null, senderUid = null, senderCallsign = e.Callsign;
        try
        {
            if (!string.IsNullOrEmpty(e.DetailXml))
            {
                var detail = XElement.Parse($"<detail>{e.DetailXml}</detail>");
                text = detail.Element("remarks")?.Value;
                var chat = detail.Element("__chat");
                room = (string?)chat?.Attribute("chatroom") ?? (string?)detail.Element("remarks")?.Attribute("to");
                senderCallsign = (string?)chat?.Attribute("senderCallsign") ?? senderCallsign;
                senderUid = (string?)detail.Element("link")?.Attribute("uid")
                            ?? (string?)chat?.Element("chatgrp")?.Attribute("uid0");
            }
        }
        catch (System.Xml.XmlException)
        {
            // malformed detail — fall through to event-level fallbacks
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return null; // not renderable as chat (e.g. file-transfer b-t-f variants)
        }

        return new
        {
            uid = e.Uid,
            senderUid = senderUid ?? e.Uid,
            senderCallsign = senderCallsign ?? "unknown",
            room = room ?? CotFactory.AllChatRooms,
            text,
            sentAt = e.Time,
        };
    }
}

internal sealed record ChatSendRequest(string? Text, string? To, string? ToUid);
