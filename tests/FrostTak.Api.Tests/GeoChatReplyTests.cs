using System.Xml.Linq;
using FrostTak.Application.Cot;

namespace FrostTak.Api.Tests;

/// <summary>
/// ATAK interop contract for server-built GeoChat DMs (the Claude assistant's
/// replies). ATAK's ChatMessageParser (CHAT3) derives the SENDER uid from
/// remarks@source by stripping "BAO.F.ATAK." — any unknown prefix is taken
/// VERBATIM as the uid, which matches no contact, so the self-uid → sender
/// conversation remap fails and the DM is never displayed (the live
/// "replies only show on web" defect). These tests pin the exact fields the
/// device parses.
/// </summary>
public class GeoChatReplyTests
{
    private const string ClaudeUid = "FT-TAK-CLAUDE";
    private const string DeviceUid = "ANDROID-a4c92ef54d73d7aa";
    private const string DeviceCallsign = "atak";

    [Fact]
    public void Direct_reply_parses_to_the_senders_uid_on_atak()
    {
        // The reply the plugin builds for an ATAK-origin DM: dest uid = the
        // parsed chatgrp uid0 (the device), room/callsign = the device callsign.
        var xml = CotFactory.BuildGeoChat(
            ClaudeUid, "Claude", "reply text", DateTimeOffset.UtcNow,
            room: DeviceCallsign, destCallsign: DeviceCallsign, destUid: DeviceUid);
        var evt = XElement.Parse(xml);
        var detail = evt.Element("detail")!;
        var chat = detail.Element("__chat")!;
        var grp = chat.Element("chatgrp")!;

        // ATAK getSenderUid (CHAT3): remarks@source with the ATAK prefix
        // stripped must yield the real sender uid.
        var source = (string?)detail.Element("remarks")?.Attribute("source");
        Assert.Equal($"BAO.F.ATAK.{ClaudeUid}", source);
        Assert.Equal(ClaudeUid, source!.Replace("BAO.F.ATAK.", ""));

        // Event uid mirrors a device-origin DM: GeoChat.<sender>.<DEST UID>.<mid>
        // (ATAK's fallback conversation id is uid.split[2] — the peer, never the
        // callsign).
        var parts = ((string)evt.Attribute("uid")!).Split('.');
        Assert.Equal("GeoChat", parts[0]);
        Assert.Equal(ClaudeUid, parts[1]);
        Assert.Equal(DeviceUid, parts[2]);

        // Threading: id / uid1 = recipient uid, uid0 = sender, chatroom = the
        // recipient callsign — exactly what the device's own DMs carry.
        Assert.Equal(DeviceUid, (string?)chat.Attribute("id"));
        Assert.Equal(DeviceUid, (string?)grp.Attribute("uid1"));
        Assert.Equal(ClaudeUid, (string?)grp.Attribute("uid0"));
        Assert.Equal(DeviceCallsign, (string?)chat.Attribute("chatroom"));
        Assert.Equal("Claude", (string?)chat.Attribute("senderCallsign"));

        // Delivery addressing: both callsign and uid dests.
        var dests = detail.Element("marti")!.Elements("dest").ToList();
        Assert.Contains(dests, d => (string?)d.Attribute("callsign") == DeviceCallsign);
        Assert.Contains(dests, d => (string?)d.Attribute("uid") == DeviceUid);
    }

    [Fact]
    public void Broadcast_reply_stays_in_all_chat_rooms()
    {
        var xml = CotFactory.BuildGeoChat(ClaudeUid, "Claude", "hi all", DateTimeOffset.UtcNow);
        var evt = XElement.Parse(xml);
        var chat = evt.Element("detail")!.Element("__chat")!;

        var parts = ((string)evt.Attribute("uid")!).Split('.');
        Assert.Equal("All Chat Rooms", parts[2]);
        Assert.Equal("All Chat Rooms", (string?)chat.Attribute("chatroom"));
        Assert.Null(evt.Element("detail")!.Element("marti")); // broadcast: no dest
        Assert.Equal($"BAO.F.ATAK.{ClaudeUid}",
            (string?)evt.Element("detail")!.Element("remarks")?.Attribute("source"));
    }
}
