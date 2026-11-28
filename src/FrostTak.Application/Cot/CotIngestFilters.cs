using System.Collections.Concurrent;
using FrostTak.Domain.Cot;

namespace FrostTak.Application.Cot;

/// <summary>
/// Runtime-registered ingest filters, consulted by the ingest handler before an
/// event is persisted or fanned out. This is the server-wide choke point — a
/// rejecting filter stops the event no matter where it came from: a TAK client,
/// the HTTP inject endpoint, or a plugin feed (AIS, ADS-B, …). Filters are
/// keyed so a plugin's filter disappears when the plugin stops. A filter that
/// throws is treated as "keep" — a broken filter must never black-hole the net.
/// </summary>
public sealed class CotIngestFilters
{
    private readonly ConcurrentDictionary<string, Func<CotEvent, string, bool>> _filters =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Registers (or replaces) a filter. The func returns true to KEEP the event.</summary>
    public void Register(string key, Func<CotEvent, string, bool> shouldIngest) =>
        _filters[key] = shouldIngest;

    public void Unregister(string key) => _filters.TryRemove(key, out _);

    /// <summary>The key of the first filter rejecting the event, or null when every filter keeps it.</summary>
    public string? FirstRejecting(CotEvent evt, string sourceId)
    {
        foreach (var (key, filter) in _filters)
        {
            try
            {
                if (!filter(evt, sourceId))
                {
                    return key;
                }
            }
            catch
            {
                // broken filter — fail open
            }
        }

        return null;
    }
}
