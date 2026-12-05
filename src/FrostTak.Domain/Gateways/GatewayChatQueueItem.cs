namespace FrostTak.Domain.Gateways;

/// <summary>
/// One FrostTak GeoChat message queued for relay onto a specific gateway's
/// mesh. Durable (EF-backed), unlike the old design where each ft-cot-gateway
/// daemon tracked its own in-memory "since" cursor — a daemon restart reset
/// that cursor to "now" and silently skipped anything posted during the gap.
/// A queue row instead stays <see cref="GatewayChatQueueStatus.Pending"/>
/// until the daemon explicitly acks it (<c>POST /gateways/chat/ack</c>),
/// so a message survives daemon restarts/outages and is redelivered on the
/// next poll — at-least-once, not best-effort.
/// </summary>
public sealed class GatewayChatQueueItem
{
    public string Id { get; set; } = "";

    /// <summary>The target gateway this message is queued to relay onto.</summary>
    public string GatewayId { get; set; } = "";

    /// <summary>
    /// The target gateway's local mesh channel INDEX to send this on — already
    /// resolved server-side (which of the gateway's MeshChannelBinding rows
    /// matches this message's channel) so the daemon needs no routing logic
    /// of its own, just "send on this index".
    /// </summary>
    public int Index { get; set; }

    /// <summary>The originating b-t-f CoT event's uid — debug correlation only.</summary>
    public string CotUid { get; set; } = "";

    public string SenderCallsign { get; set; } = "";

    public string Text { get; set; } = "";

    public string Room { get; set; } = "";

    /// <summary>The FrostTak channel/group this message belongs to (the binding's
    /// target) — carried so the audit/debug views can show it without re-deriving.</summary>
    public string Channel { get; set; } = "";

    /// <summary>The chat message's own timestamp (not when it was queued).</summary>
    public DateTimeOffset SentAt { get; set; }

    public DateTimeOffset EnqueuedAt { get; set; }

    public string Status { get; set; } = GatewayChatQueueStatus.Pending;

    /// <summary>When the daemon reported it left the radio (first-level proof).</summary>
    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>
    /// When the mesh radio confirmed delivery via a ROUTING-app ACK (second-level,
    /// end-to-end proof). Null while pending/sent; set on <see
    /// cref="GatewayChatQueueStatus.Acked"/>.
    /// </summary>
    public DateTimeOffset? AckedAt { get; set; }

    /// <summary>Why the send failed, when <see cref="Status"/> is
    /// <see cref="GatewayChatQueueStatus.Failed"/> (radio NAK reason, e.g.
    /// "no route", or a daemon-side send error).</summary>
    public string? FailureReason { get; set; }

    /// <summary>How many times this item has been served to the gateway's poll.</summary>
    public int Attempts { get; set; }
}

/// <summary>
/// Outbound (FrostTak → mesh) delivery lifecycle. String constants (not an
/// enum) to match the rest of the domain's free-form status fields and keep the
/// EF column a plain string. Progression:
/// <c>pending</c> → <c>delivered</c> (daemon put it on the radio) →
/// <c>acked</c> (mesh ROUTING ACK confirmed it) OR <c>failed</c> (radio NAK /
/// send error). A message is never silently lost: it stays <c>pending</c> and is
/// redelivered until it reaches at least <c>delivered</c>.
/// </summary>
public static class GatewayChatQueueStatus
{
    public const string Pending = "pending";
    public const string Delivered = "delivered";
    public const string Acked = "acked";
    public const string Failed = "failed";
}
