using Microsoft.AspNetCore.SignalR;
using FrostTak.Api.Hubs;
using FrostTak.Application.Messaging;

namespace FrostTak.Api.Realtime;

/// <summary>
/// Subscribes to the CoT broker and forwards each event to the web map over
/// SignalR as a compact <c>cot</c> frame — targeted at exactly the hub
/// connections whose RBAC channel visibility covers the frame's publish
/// channels (<see cref="WebCotSubscribers"/>), the web mirror of the TAK
/// stream's channel gate. Untagged frames ride the __ANON__ lane every session
/// sees. The focus-area egress gate applies here exactly as it does on the TAK
/// fan-out — the web map must not show what connected clients don't get.
/// </summary>
public sealed class CotSignalRBroadcaster(
    ICotBroker broker,
    IHubContext<CotHub> hub,
    WebCotSubscribers subscribers,
    FrostTak.Application.Cot.FocusAreaState focusArea,
    ILogger<CotSignalRBroadcaster> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var subscription = broker.Subscribe();
        logger.LogInformation("CoT → SignalR broadcaster started");

        try
        {
            await foreach (var envelope in subscription.ReadAllAsync(stoppingToken))
            {
                if (!focusArea.ShouldDeliver(envelope.Event))
                {
                    continue;
                }

                var targets = subscribers.ConnectionsFor(envelope.OutChannels);
                if (targets.Count > 0)
                {
                    await hub.Clients.Clients(targets)
                        .SendAsync("cot", CotFrameDto.From(envelope.Event, envelope.OutChannels), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
    }
}
