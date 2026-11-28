using Microsoft.AspNetCore.SignalR;
using FrostTak.Api.Hubs;
using FrostTak.Application.Messaging;

namespace FrostTak.Api.Realtime;

/// <summary>
/// Subscribes to the CoT broker and forwards every event to the web map over
/// SignalR as a compact <c>cot</c> frame. One subscription for all hub clients.
/// </summary>
public sealed class CotSignalRBroadcaster(ICotBroker broker, IHubContext<CotHub> hub, ILogger<CotSignalRBroadcaster> logger)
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
                await hub.Clients.All.SendAsync("cot", CotFrameDto.From(envelope.Event, envelope.OutChannels), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
    }
}
