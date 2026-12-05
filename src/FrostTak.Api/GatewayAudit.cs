using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Domain.Gateways;

namespace FrostTak.Api;

/// <summary>
/// Thin helper over the <see cref="GatewayMessageLog"/> store so the inbound
/// endpoint, the outbound relay service, and the delivery-ack endpoints all
/// write/advance audit rows the same way. Outbound rows deliberately share the
/// id of their <see cref="GatewayChatQueueItem"/>, so a delivery/ack update can
/// find and advance the matching log row without a second lookup key.
/// </summary>
internal static class GatewayAudit
{
    public static GatewayMessageLog Row(
        ISystemClock clock, string id, string gatewayId, string direction, int index, string channel,
        string sender, string text, string? cotUid, bool bridged, string outcome, string? detail,
        string messageType = GatewayMessageType.Chat, string packetId = "", string outChannels = "")
    {
        var now = clock.UtcNow;
        return new GatewayMessageLog
        {
            Id = id,
            GatewayId = gatewayId,
            Direction = direction,
            Index = index,
            Channel = channel,
            Sender = sender,
            Text = text,
            MessageType = string.IsNullOrWhiteSpace(messageType) ? GatewayMessageType.Unknown : messageType,
            PacketId = packetId,
            OutChannels = outChannels,
            CotUid = cotUid,
            Bridged = bridged,
            Outcome = outcome,
            Detail = detail,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>Advance an existing log row's outcome (no-op if it's gone, e.g.
    /// pruned or killed). Only overwrites <c>bridged</c>/<c>detail</c> when given.</summary>
    public static async Task AdvanceAsync(
        IAdminStore<GatewayMessageLog> store, ISystemClock clock, string id,
        string outcome, bool? bridged, string? detail, CancellationToken ct)
    {
        var row = await store.GetAsync(id, ct);
        if (row is null)
        {
            return;
        }

        row.Outcome = outcome;
        if (bridged is { } b)
        {
            row.Bridged = b;
        }

        if (detail is not null)
        {
            row.Detail = detail;
        }

        row.UpdatedAt = clock.UtcNow;
        await store.UpdateAsync(row, ct);
    }
}
