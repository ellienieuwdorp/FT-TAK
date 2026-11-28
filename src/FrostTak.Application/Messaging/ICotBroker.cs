using FrostTak.Domain.Cot;

namespace FrostTak.Application.Messaging;

/// <summary>
/// A CoT event in flight on the bus, tagged with the id of the connection that
/// produced it (so subscribers never echo an event back to its sender) and the
/// OUT channels the sender published into (so the fan-out can honour the TAK
/// channels model — delivering only to receivers whose IN channels intersect).
/// Null/empty channels mean the default <c>__ANON__</c> broadcast.
/// </summary>
public sealed record CotEnvelope(CotEvent Event, string SourceId, IReadOnlyCollection<string>? OutChannels = null);

/// <summary>A live feed of the broker; dispose to unsubscribe.</summary>
public interface ICotSubscription : IAsyncDisposable
{
    IAsyncEnumerable<CotEnvelope> ReadAllAsync(CancellationToken ct);
}

/// <summary>
/// The real-time fan-out bus. The ingestion path publishes; connected TCP
/// clients and the SignalR broadcaster subscribe. An in-process implementation
/// backs the single-node case; a RabbitMQ adapter will back the clustered one
/// behind this same port.
/// </summary>
public interface ICotBroker
{
    ValueTask PublishAsync(CotEnvelope envelope, CancellationToken ct);

    ICotSubscription Subscribe();
}
