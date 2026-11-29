using System.Collections.Concurrent;

namespace FrostTak.Api.Transports;

/// <summary>Live-connection metadata used to target a device for disconnect.</summary>
public sealed record LiveConnection(string Id, string? CertSerial, string? CommonName, DateTimeOffset ConnectedAt, string? RemoteIp = null);

/// <summary>
/// Registry of currently-open TAK streaming connections. Each listener registers
/// a connection (with the client-cert serial/CN, when mTLS) and a cancellation
/// source that force-closes it. Revoking a certificate or deleting an EUD uses
/// this to drop the live session immediately rather than waiting for the next
/// handshake.
/// </summary>
public interface IConnectionRegistry
{
    IDisposable Register(string id, string? certSerial, string? commonName, CancellationTokenSource cts, string? remoteIp = null);

    /// <summary>Force-close every live connection presenting the given cert serial. Returns the count.</summary>
    int DisconnectBySerial(string serial);

    /// <summary>Force-close every live connection whose client-cert CN matches. Returns the count.</summary>
    int DisconnectByCommonName(string commonName);

    IReadOnlyList<LiveConnection> List();
}

public sealed class ConnectionRegistry : IConnectionRegistry
{
    private sealed record Entry(LiveConnection Info, CancellationTokenSource Cts);

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    public IDisposable Register(string id, string? certSerial, string? commonName, CancellationTokenSource cts, string? remoteIp = null)
    {
        var entry = new Entry(new LiveConnection(id, Normalize(certSerial), commonName, DateTimeOffset.UtcNow, remoteIp), cts);
        _entries[id] = entry;
        return new Handle(this, id);
    }

    public int DisconnectBySerial(string serial)
    {
        var target = Normalize(serial);
        return CancelWhere(e => e.Info.CertSerial is not null && e.Info.CertSerial == target);
    }

    public int DisconnectByCommonName(string commonName) =>
        CancelWhere(e => string.Equals(e.Info.CommonName, commonName, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<LiveConnection> List() => _entries.Values.Select(e => e.Info).ToList();

    private int CancelWhere(Func<Entry, bool> predicate)
    {
        var count = 0;
        foreach (var entry in _entries.Values.Where(predicate))
        {
            try
            {
                entry.Cts.Cancel();
                count++;
            }
            catch (ObjectDisposedException)
            {
                // connection already torn down
            }
        }

        return count;
    }

    // Normalize an X.509 serial to uppercase hex with no separators/leading zeros
    // so a stored serial and a handshake serial compare equal.
    internal static string? Normalize(string? serial) =>
        string.IsNullOrEmpty(serial)
            ? null
            : serial.Replace(":", "").Replace(" ", "").TrimStart('0').ToUpperInvariant() is { Length: > 0 } s ? s : "0";

    private void Remove(string id) => _entries.TryRemove(id, out _);

    private sealed class Handle(ConnectionRegistry registry, string id) : IDisposable
    {
        public void Dispose() => registry.Remove(id);
    }
}
