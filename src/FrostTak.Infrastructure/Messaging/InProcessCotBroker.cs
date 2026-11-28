using System.Collections.Concurrent;
using System.Threading.Channels;
using FrostTak.Application.Messaging;

namespace FrostTak.Infrastructure.Messaging;

/// <summary>
/// Single-node fan-out bus backed by bounded channels. Each subscriber gets its
/// own channel; a slow consumer drops its oldest frames (DropOldest) rather than
/// stalling publishers or the whole mesh. The RabbitMQ-backed broker for
/// multi-node deployments will implement <see cref="ICotBroker"/> identically.
/// </summary>
public sealed class InProcessCotBroker : ICotBroker
{
    private readonly ConcurrentDictionary<long, Channel<CotEnvelope>> _subscribers = new();
    private long _nextId;

    public ValueTask PublishAsync(CotEnvelope envelope, CancellationToken ct)
    {
        foreach (var channel in _subscribers.Values)
        {
            channel.Writer.TryWrite(envelope);
        }

        return ValueTask.CompletedTask;
    }

    public ICotSubscription Subscribe()
    {
        var id = Interlocked.Increment(ref _nextId);
        var channel = Channel.CreateBounded<CotEnvelope>(new BoundedChannelOptions(1024)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        _subscribers[id] = channel;
        return new Subscription(this, id, channel);
    }

    private void Unsubscribe(long id)
    {
        if (_subscribers.TryRemove(id, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    private sealed class Subscription(InProcessCotBroker broker, long id, Channel<CotEnvelope> channel)
        : ICotSubscription
    {
        public IAsyncEnumerable<CotEnvelope> ReadAllAsync(CancellationToken ct) =>
            channel.Reader.ReadAllAsync(ct);

        public ValueTask DisposeAsync()
        {
            broker.Unsubscribe(id);
            return ValueTask.CompletedTask;
        }
    }
}
