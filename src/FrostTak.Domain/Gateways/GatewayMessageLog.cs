namespace FrostTak.Domain.Gateways;

/// <summary>
/// One line in the universal gateway message audit — EVERY mesh message a
/// gateway sees, in either direction, bridged or not. The whole point is to be
/// able to answer "did this message make it, and if not, why?" without guessing:
/// an inbound mesh message that was dropped because its index has no binding is
/// recorded here with <see cref="Outcome"/> = <c>dropped:no-binding</c>, right
/// next to one that bridged cleanly and the outbound copies that reached (or
/// failed to reach) other gateways' radios.
///
/// Inbound rows (<see cref="GatewayMessageDirection.Inbound"/>) are created by
/// the gateway's inbound report; outbound rows
/// (<see cref="GatewayMessageDirection.Outbound"/>) mirror a
/// <see cref="GatewayChatQueueItem"/> and are updated as its delivery state
/// advances, so this one table is the single feed the audit UI reads.
/// </summary>
public sealed class GatewayMessageLog
{
    public string Id { get; set; } = "";

    public string GatewayId { get; set; } = "";

    /// <summary><see cref="GatewayMessageDirection"/>.</summary>
    public string Direction { get; set; } = "";

    /// <summary>The local mesh channel index this message arrived on / was sent on.</summary>
    public int Index { get; set; }

    /// <summary>The resolved FrostTak channel/group (empty when the index had no
    /// binding, which is itself why an inbound message was dropped).</summary>
    public string Channel { get; set; } = "";

    /// <summary>Mesh node id (e.g. <c>!a4c138b4</c>) for inbound; the FrostTak
    /// sender's callsign for outbound.</summary>
    public string Sender { get; set; } = "";

    public string Text { get; set; } = "";

    /// <summary><see cref="GatewayMessageType"/> — which kind of mesh traffic
    /// this was (chat text, position/PLI, nodeinfo, telemetry, or unknown).
    /// Defaults to <see cref="GatewayMessageType.Chat"/> for backward
    /// compatibility with rows written before this field existed.</summary>
    public string MessageType { get; set; } = GatewayMessageType.Chat;

    /// <summary>The mesh packet id (Meshtastic packet id / request id) for
    /// correlating a message with radio-level ACK/NAK and retransmissions, or
    /// empty when the transport didn't provide one.</summary>
    public string PacketId { get; set; } = "";

    /// <summary>The FrostTak OUT channels the event was published on (for
    /// inbound bridged rows: the resolved bound channel; for outbound mesh
    /// relay rows: the channel that triggered it). Empty = default
    /// <c>__ANON__</c> broadcast.</summary>
    public string OutChannels { get; set; } = "";

    /// <summary>The b-t-f CoT uid this message became (inbound) or came from
    /// (outbound) — correlation handle across the inbound row, the fan-out, and
    /// each outbound copy on other gateways.</summary>
    public string? CotUid { get; set; }

    /// <summary>True when the message actually crossed the bridge (inbound became a
    /// CoT; outbound reached at least the radio). False for a logged drop.</summary>
    public bool Bridged { get; set; }

    /// <summary><see cref="GatewayMessageOutcome"/> — the terminal (or latest)
    /// disposition. Drops carry a <c>dropped:*</c> reason; deliveries advance
    /// through <c>bridged</c>/<c>delivered</c>/<c>acked</c>; failures carry
    /// <c>failed</c>/<c>nak</c>.</summary>
    public string Outcome { get; set; } = "";

    /// <summary>Free-text detail: inbound signal (SNR/RSSI/hops) or a failure
    /// reason — whatever helps an operator understand what happened.</summary>
    public string? Detail { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Which way across the bridge a logged message travelled.</summary>
public static class GatewayMessageDirection
{
    /// <summary>mesh → FrostTak (received on the gateway's radio).</summary>
    public const string Inbound = "inbound";

    /// <summary>FrostTak → mesh (queued to transmit on the gateway's radio).</summary>
    public const string Outbound = "outbound";
}

/// <summary>Terminal/latest disposition of a logged message. Free-form strings
/// (EF-friendly, matches the domain's convention); <c>dropped:*</c> and
/// <c>nak:*</c> carry a sub-reason after the colon.</summary>
public static class GatewayMessageOutcome
{
    /// <summary>Inbound message became a CoT and was fanned out to its channel.</summary>
    public const string Bridged = "bridged";

    /// <summary>Outbound message left the radio (daemon-confirmed).</summary>
    public const string Delivered = "delivered";

    /// <summary>Outbound message confirmed delivered by a mesh ROUTING ACK.</summary>
    public const string Acked = "acked";

    /// <summary>Outbound message is queued, not yet sent.</summary>
    public const string Pending = "pending";

    /// <summary>Inbound packet has been claimed and is being bridged/audited.
    /// A claim older than the server's retry window may be reclaimed after a
    /// crash; normal duplicates return this row without re-bridging.</summary>
    public const string Processing = "processing";

    /// <summary>Inbound chat was a radio echo of a message the server recently
    /// asked another gateway to transmit. Audited, but never re-bridged or
    /// re-queued — that would loop forever between overlapping radios.</summary>
    public const string Echo = "echo";

    /// <summary>Send failed / radio NAK. Detail carries the reason.</summary>
    public const string Failed = "failed";

    /// <summary>A mesh message that is seen and tracked but is NOT bridged
    /// anywhere (e.g. nodeinfo/telemetry, or an unbound/non-relayed index).
    /// Not a drop of a bridged message — it was never going to cross the
    /// bridge; recorded so "every meshtastic message in and out" is visible.</summary>
    public const string NotBridged = "not-bridged";

    // Drop reasons (inbound). Prefix so the UI can group them.
    public const string DroppedNoBinding = "dropped:no-binding";
    public const string DroppedRelayOff = "dropped:relay-off";

    /// <summary>Inbound dropped: the gateway lacks PUBLISH (OUT) access-control
    /// on the bound channel (no grant for <c>gateway:&lt;id&gt;</c>, direct or
    /// via a shared group). Standard channel access control.</summary>
    public const string DroppedNoPublish = "dropped:no-publish";
    public const string DroppedChatDisabled = "dropped:chat-disabled";
}


/// <summary>What kind of mesh traffic a <see cref="GatewayMessageLog"/> row
/// records. A message is "bridged" when it crosses into FT-TAK (and onward)
/// or is queued/sent onto another mesh; everything else is still logged so an
/// operator can see every meshtastic message in and out.</summary>
public static class GatewayMessageType
{
    /// <summary>GeoChat text message (Meshtastic TEXT_MESSAGE_APP).</summary>
    public const string Chat = "chat";

    /// <summary>Position / PLI (Meshtastic POSITION_APP).</summary>
    public const string Position = "position";

    /// <summary>Node info / user announce (Meshtastic NODEINFO_APP).</summary>
    public const string NodeInfo = "nodeinfo";

    /// <summary>Telemetry (Meshtastic TELEMETRY_APP).</summary>
    public const string Telemetry = "telemetry";

    /// <summary>Any other Meshtastic port / unknown.</summary>
    public const string Unknown = "unknown";
}
