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
            return Results.Ok(events.Reverse().Select(ToChatDto).Where(m => m is not null).Select(m => new
            {
                uid = m!.Uid,
                senderUid = m.SenderUid,
                senderCallsign = m.SenderCallsign,
                room = m.Room,
                text = m.Text,
                sentAt = m.SentAt,
            }));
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
    // Internal (not private): GatewayEndpoints' outbound chat-relay poll reuses
    // this to find GeoChat pending relay onto a gateway's mesh.
    internal static ChatMessageDto? ToChatDto(CotEvent e)
    {
        string? text = null, room = null, senderUid = null, senderCallsign = e.Callsign,
            originGatewayId = null, ftChannel = null;
        var isDirect = false;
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
                // Which ft-cot-gateway relayed this FROM its mesh, if any — lets
                // the outbound relay skip echoing a message back onto the SAME
                // mesh it came from while still forwarding it to every other
                // gateway. See GatewayEndpoints' /gateways/chat.
                originGatewayId = (string?)detail.Element("fttak_gateway")?.Attribute("id");
                // The FrostTak channel the ORIGIN gateway's local index was
                // bound to (config.MeshChannelBinding.Channel) — lets the
                // relay translate index-to-index across gateways by shared
                // channel identity instead of raw index number.
                ftChannel = (string?)detail.Element("fttak_channel")?.Attribute("name");
                // A GeoChat DM carries explicit <marti><dest> addressing. It
                // has no mesh channel binding, so treating it as an unscoped
                // broadcast would leak private chat onto every radio.
                isDirect = detail.Element("marti")?.Elements("dest").Any() == true;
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

        return new ChatMessageDto(
            Uid: e.Uid,
            SenderUid: senderUid ?? e.Uid,
            SenderCallsign: senderCallsign ?? "unknown",
            Room: room ?? CotFactory.AllChatRooms,
            Text: text,
            SentAt: e.Time,
            OriginGatewayId: originGatewayId,
            FtChannel: ftChannel,
            IsDirect: isDirect);
    }
}

internal sealed record ChatSendRequest(string? Text, string? To, string? ToUid);

internal sealed record ChatMessageDto(
    string Uid, string SenderUid, string SenderCallsign, string Room, string Text, DateTimeOffset SentAt,
    string? OriginGatewayId = null, string? FtChannel = null, bool IsDirect = false);
