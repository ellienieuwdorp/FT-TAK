using FrostTak.Application.Abstractions;

namespace FrostTak.Api;

/// <summary>
/// Remembers messages the server recently asked a gateway to transmit onto its
/// mesh. The daemon sends relayed chat as <c>"&lt;callsign&gt;: &lt;text&gt;"</c>
/// (see ft-cot-gateway's chatPollLoop), so when ANOTHER gateway's radio hears
/// that transmission and reports it back as fresh inbound chat, its text ends
/// with a remembered message. Without this guard two gateways with overlapping
/// RF coverage would re-bridge each other's relays forever, each hop adding
/// another callsign prefix. An echo is audited but never ingested or re-queued.
/// </summary>
public sealed class GatewayRelayEchoCache(ISystemClock clock)
{
    // Queue-time entries cover the common send-then-hear ordering. A daemon
    // that was offline can transmit much later, so /chat/ack refreshes the
    // entry at the moment the bytes actually left the radio.
    private static readonly TimeSpan QueuedTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SentTtl = TimeSpan.FromMinutes(5);

    private readonly Dictionary<(string Channel, string Text), DateTimeOffset> _expires = new();
    private readonly Lock _gate = new();
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

    /// <summary>Remember a message queued for transmission on <paramref name="channel"/>.</summary>
    public void RememberQueued(string channel, string text) => Remember(channel, text, QueuedTtl);

    /// <summary>Refresh a message's window when the daemon confirms it left the radio.</summary>
    public void RememberSent(string channel, string text) => Remember(channel, text, SentTtl);

    /// <summary>
    /// True when <paramref name="text"/> looks like a radio echo of a recently
    /// relayed message on the same channel: relayed text is prefixed with the
    /// sender callsign, so an echo always ENDS WITH <c>": " + rememberedText</c>.
    /// Legitimate mesh messages are unprefixed and never match; only a user who
    /// literally types "callsign: &lt;recently relayed text&gt;" can collide.
    /// </summary>
    public bool IsEcho(string channel, string text)
    {
        var now = clock.UtcNow;
        var ch = channel.Trim();
        lock (_gate)
        {
            Sweep(now);
            foreach (var ((keyedChannel, relayed), expires) in _expires)
            {
                if (expires <= now || !string.Equals(keyedChannel, ch, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (text.EndsWith(": " + relayed, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void Remember(string channel, string text, TimeSpan ttl)
    {
        if (string.IsNullOrWhiteSpace(channel) || string.IsNullOrEmpty(text))
        {
            return;
        }

        var now = clock.UtcNow;
        var key = (channel.Trim(), text);
        lock (_gate)
        {
            var expires = now + ttl;
            if (!_expires.TryGetValue(key, out var existing) || existing < expires)
            {
                _expires[key] = expires;
            }

            Sweep(now);
        }
    }

    private void Sweep(DateTimeOffset now)
    {
        if (now - _lastSweep < TimeSpan.FromMinutes(1))
        {
            return;
        }

        _lastSweep = now;
        foreach (var (key, expires) in _expires)
        {
            if (expires <= now)
            {
                _expires.Remove(key);
            }
        }
    }
}
