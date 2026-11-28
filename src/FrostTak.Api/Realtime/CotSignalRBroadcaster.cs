using Microsoft.AspNetCore.SignalR;
using FrostTak.Api.Hubs;
using FrostTak.Application.Messaging;

namespace FrostTak.Api.Realtime;

/// <summary>
/// Subscribes to the CoT broker and forwards every event to the web map over
/// SignalR as a compact <c>cot</c> frame. One subscription for all hub clients.
/// The focus-area egress gate applies here exactly as it does on the TAK
/// fan-out — the web map must not show what connected clients don't get.
/// </summary>
public sealed class CotSignalRBroadcaster(
    ICotBroker broker,
    IHubContext<CotHub> hub,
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

                await hub.Clients.All.SendAsync("cot", CotFrameDto.From(envelope.Event, envelope.OutChannels), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
    }
}
