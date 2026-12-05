using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Messaging;
using FrostTak.Api.Security;
using FrostTak.Domain.Gateways;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api.HostedServices;

/// <summary>
/// Fans every GeoChat CoT event out to a durable per-gateway-per-channel-index
/// outbound queue (<see cref="GatewayChatQueueItem"/>). Each gateway's own
/// <c>/gateways/chat</c> poll only ever reads ITS rows and the daemon acks
/// them once actually sent onto the radio (see GatewayEndpoints), so delivery
/// survives a daemon restart instead of relying on the daemon's own volatile
/// "since" cursor.
///
/// Routing is by shared FrostTak CHANNEL identity, not raw mesh index number:
/// a mesh-originated message carries the <c>fttak_channel</c> name ft-cot-
/// gateway stamped on it (resolved from ITS local channel binding — see
/// ChatEndpoints.ToChatDto) and is queued only for other gateways' bindings
/// with that SAME channel name and RelayOut set — so chat on gateway A's
/// index 0 (bound to "Cyan") reaches gateway B's index 2 if THAT'S what B
/// bound to "Cyan", even though the raw index numbers differ. A message with
/// no channel tag (plain web/ATAK chat) isn't scoped to one mesh channel, so
/// it broadcasts to every RelayOut-enabled binding on every eligible gateway.
/// Eligibility per gateway: enabled, type meshtastic, effective chatEnabled
/// true, and — critically — the message did NOT originate from that SAME
/// gateway's own mesh (checked via the <c>fttak_gateway</c> marker); a message
/// from gateway A's mesh still queues for gateway B, C, … — only A is skipped.
/// </summary>
public sealed class GatewayChatRelayService(
    ICotBroker broker,
    IAdminStore<Gateway> gateways,
    IAdminStore<GatewayChatQueueItem> queue,
    IAdminStore<GatewayMessageLog> messageLog,
    JsonFileRepository<GatewaySettings> settings,
    ISystemClock clock,
    GatewayAccess access,
    GatewayRelayEchoCache echoes,
    ILogger<GatewayChatRelayService> logger)
    : BackgroundService
{
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan DeliveredRetention = TimeSpan.FromDays(7);

    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var sub = broker.Subscribe();
        try
        {
            await foreach (var env in sub.ReadAllAsync(stoppingToken))
            {
                if (!env.Event.Type.StartsWith("b-t-f", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    await RelayAsync(env, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Gateway chat relay failed for {Uid}", env.Event.Uid);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }

    private async Task RelayAsync(CotEnvelope env, CancellationToken ct)
    {
        var evt = env.Event;
        if (ChatEndpoints.ToChatDto(evt) is not { } message)
        {
            return;
        }

        // Direct messages are explicitly addressed to one TAK client. They
        // have no mesh channel binding, so they must never be treated as an
        // unscoped broadcast and leaked onto every gateway's radio.
        if (message.IsDirect)
        {
            return;
        }

        var gs = settings.List().FirstOrDefault() ?? new GatewaySettings();
        var all = await gateways.ListAsync(ct);
        var now = clock.UtcNow;
        var queued = 0;

        // The source gateway (when the message originated on a mesh) must be
        // allowed to PUBLISH on the message's channel; web/ATAK-originated
        // chat has no source gateway and rides its own routing. Per the
        // standard access-control model this is the source's OUT side.
        var origin = string.IsNullOrEmpty(message.OriginGatewayId)
            ? null
            : all.FirstOrDefault(g => string.Equals(g.Id, message.OriginGatewayId, StringComparison.Ordinal));

        foreach (var gateway in all)
        {
            if (!gateway.Enabled
                || !string.Equals(gateway.Type, "meshtastic", StringComparison.OrdinalIgnoreCase)
                || string.Equals(gateway.Id, message.OriginGatewayId, StringComparison.Ordinal))
            {
                continue;
            }

            var config = GatewayEndpoints.ResolveMeshConfig(gateway, gs);
            var chatEnabled = config["chatEnabled"]?.GetValue<bool>() ?? true;
            if (!chatEnabled)
            {
                continue;
            }

            var targetBindings = GatewayEndpoints.ResolveMeshChannels(gateway, gs);

            // Standard access control: a sender's OUT channel must reach this
            // gateway's IN. Mesh-originated chat is scoped to its bound
            // channel (empty FtChannel = unscoped, reaches everyone); a target
            // only relays a scoped message on a binding for that same channel.
            if (!string.IsNullOrEmpty(message.FtChannel))
            {
                // fttak_channel is server-stamped routing metadata, not
                // something a raw CoT producer gets to assert. Only the
                // server's own gateway inbound path (SourceId gateway:<id>)
                // may create channel-scoped mesh relay; otherwise any client
                // of the public /api/cot injector could forge a channel tag and
                // push chat onto a radio it cannot publish to.
                if (origin is null
                    || !string.Equals(env.SourceId, $"gateway:{origin.Id}", StringComparison.Ordinal))
                {
                    continue;
                }

                if (env.OutChannels is { Count: > 0 } outChannels
                    && !outChannels.Contains(message.FtChannel, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                // source OUT check
                var sourceBindings = GatewayEndpoints.ResolveMeshChannels(origin, gs);
                if (!access.CanPublish(origin, sourceBindings, message.FtChannel))
                {
                    continue;
                }

                // target IN check (gateway must be allowed to receive it)
                if (!access.CanReceive(gateway, targetBindings, message.FtChannel))
                {
                    continue;
                }
            }

            var bindings = targetBindings
                .Where(b => b.RelayOut
                    && (string.IsNullOrEmpty(message.FtChannel)
                        || string.Equals(b.Channel, message.FtChannel, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            foreach (var binding in bindings)
            {
                var id = $"{message.Uid}:{gateway.Id}:{binding.Index}";
                // Deterministic id = idempotency key. Claim atomically so a
                // broker redelivery (or two relay passes racing) can't throw a
                // duplicate-key error and abort the remaining gateways.
                if (!await queue.TryAddAsync(new GatewayChatQueueItem
                {
                    Id = id,
                    GatewayId = gateway.Id,
                    Index = binding.Index,
                    Channel = binding.Channel,
                    CotUid = message.Uid,
                    SenderCallsign = message.SenderCallsign,
                    Text = message.Text,
                    Room = message.Room,
                    SentAt = message.SentAt,
                    EnqueuedAt = now,
                    Status = GatewayChatQueueStatus.Pending,
                }, ct))
                {
                    continue; // already queued
                }

                // Remember the text so an overlapping radio's report of this
                // transmission is recognized as an echo, not fresh chat.
                echoes.RememberQueued(binding.Channel, message.Text);

                // Mirror the queue row into the audit log (same id), so the
                // "every message in and out" view shows this outbound copy from
                // the moment it's queued and advances as it's delivered/acked.
                await messageLog.TryAddAsync(GatewayAudit.Row(clock, id, gateway.Id,
                    GatewayMessageDirection.Outbound, binding.Index, binding.Channel,
                    message.SenderCallsign, message.Text, message.Uid,
                    bridged: false, outcome: GatewayMessageOutcome.Pending, detail: null,
                    messageType: GatewayMessageType.Chat,
                    outChannels: message.FtChannel ?? binding.Channel), ct);
                queued++;
            }
        }

        if (queued > 0)
        {
            logger.LogDebug("Queued chat {Uid} for {Count} gateway channel(s)", evt.Uid, queued);
        }

        if (now - _lastPrune > PruneInterval)
        {
            _lastPrune = now;
            await PruneDeliveredAsync(now, ct);
        }
    }

    private async Task PruneDeliveredAsync(DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - DeliveredRetention;

        // Terminal outbound queue rows (delivered/acked/failed) age out; pending
        // ones never do — they must survive until they actually get out.
        var terminal = new[]
        {
            GatewayChatQueueStatus.Delivered, GatewayChatQueueStatus.Acked, GatewayChatQueueStatus.Failed,
        };
        var staleQueue = (await queue.ListAsync(ct))
            .Where(i => terminal.Contains(i.Status) && i.EnqueuedAt < cutoff)
            .ToList();
        foreach (var item in staleQueue)
        {
            await queue.DeleteAsync(item.Id, ct);
        }

        // The audit log keeps everything until the same retention cutoff.
        var staleLog = (await messageLog.ListAsync(ct))
            .Where(m => m.CreatedAt < cutoff)
            .ToList();
        foreach (var row in staleLog)
        {
            await messageLog.DeleteAsync(row.Id, ct);
        }

        if (staleQueue.Count + staleLog.Count > 0)
        {
            logger.LogDebug("Pruned {Queue} queue + {Log} message-log row(s) older than {Retention}",
                staleQueue.Count, staleLog.Count, DeliveredRetention);
        }
    }
}
