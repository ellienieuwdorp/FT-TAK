using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Domain.Meshtastic;
using Microsoft.EntityFrameworkCore;

namespace FrostTak.Api.Security;

/// <summary>
/// Central Meshtastic node database. Learns nodes from any gateway's mesh
/// traffic (NODEINFO / POSITION / TELEMETRY) into a single fleet-wide
/// <see cref="MeshtasticNode"/> store, keyed by canonical node id, and serves
/// the full list back for redistribution to every gateway (so a node heard by
/// one gateway is known to — and can be re-announced onto — all meshes).
/// </summary>
public sealed class MeshtasticNodeLearner(IAdminStore<MeshtasticNode> store, ISystemClock clock)
{
    /// <summary>
    /// Upsert what a report tells us about a node. Any field present is merged;
    /// nothing is blanked by a report that omits it. <paramref name="gatewayId"/>
    /// records provenance. Node id is canonicalized to <c>!xxxxxxxx</c>.
    ///
    /// Concurrent reports about the same brand-new node are normal (two gateways
    /// with overlapping coverage, or chat + position arriving together), so the
    /// first insert is an atomic <see cref="IAdminStore{T}.TryAddAsync"/> claim:
    /// the loser re-reads and merges into the winner instead of throwing a
    /// duplicate-key error that would fail the whole inbound report.
    /// </summary>
    public async Task LearnAsync(
        string gatewayId, string? nodeId, string? nodeNum,
        string? longName = null, string? shortName = null,
        string? hwModel = null, string? role = null, string? publicKey = null,
        double? lat = null, double? lon = null, double? alt = null, int? battery = null,
        float? snr = null, int? rssi = null, CancellationToken ct = default)
    {
        var canonical = Canonicalize(nodeId, nodeNum);
        if (canonical is null)
        {
            return;
        }

        var now = clock.UtcNow;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var node = await store.GetAsync(canonical, ct);
            if (node is null)
            {
                node = new MeshtasticNode { Id = canonical, FirstSeen = now };
                Merge(node, gatewayId, nodeNum, longName, shortName, hwModel, role, publicKey,
                    lat, lon, alt, battery, snr, rssi, now);
                if (await store.TryAddAsync(node, ct))
                {
                    return;
                }

                // Another report inserted this node between our read and claim.
                // Loop: re-read the winner and merge our fields into it.
                continue;
            }

            Merge(node, gatewayId, nodeNum, longName, shortName, hwModel, role, publicKey,
                lat, lon, alt, battery, snr, rssi, now);
            try
            {
                await store.UpdateAsync(node, ct);
                return;
            }
            catch (DbUpdateConcurrencyException)
            {
                // Deleted between read and write; retry so this report re-adds it.
            }
        }
    }

    /// <summary>All learned nodes, newest-heard first (for redistribution).</summary>
    public async Task<List<MeshtasticNode>> ListAsync(CancellationToken ct = default) =>
        (await store.ListAsync(ct)).OrderByDescending(n => n.LastSeen).ToList();

    private static void Merge(
        MeshtasticNode node, string gatewayId, string? nodeNum, string? longName, string? shortName,
        string? hwModel, string? role, string? publicKey, double? lat, double? lon, double? alt,
        int? battery, float? snr, int? rssi, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(nodeNum)) { node.NodeNum = nodeNum.Trim(); }
        if (!string.IsNullOrWhiteSpace(longName)) { node.LongName = longName.Trim(); }
        if (!string.IsNullOrWhiteSpace(shortName)) { node.ShortName = shortName.Trim(); }
        if (!string.IsNullOrWhiteSpace(hwModel)) { node.HwModel = hwModel.Trim(); }
        if (!string.IsNullOrWhiteSpace(role)) { node.Role = role.Trim(); }
        if (!string.IsNullOrWhiteSpace(publicKey)) { node.PublicKey = publicKey.Trim(); }
        if (lat is { } la) { node.Lat = la; }
        if (lon is { } lo) { node.Lon = lo; }
        if (alt is { } al) { node.Alt = al; }
        if (battery is { } b) { node.Battery = b; }
        if (snr is { } s) { node.Snr = s; }
        if (rssi is { } r) { node.Rssi = r; }
        if (node.FirstSeen == default) { node.FirstSeen = now; }
        node.LastSeen = now;
        if (!string.IsNullOrWhiteSpace(gatewayId)) { node.SourceGatewayId = gatewayId; }
    }

    /// <summary>Canonical <c>!xxxxxxxx</c> id from an explicit id or node number.</summary>
    public static string? Canonicalize(string? nodeId, string? nodeNum)
    {
        if (!string.IsNullOrWhiteSpace(nodeId))
        {
            var id = nodeId.Trim();
            if (id.StartsWith('!'))
            {
                return id.ToLowerInvariant();
            }

            // bare hex or numeric id
            if (uint.TryParse(id, System.Globalization.NumberStyles.HexNumber, null, out var hex))
            {
                return "!" + hex.ToString("x8");
            }

            if (uint.TryParse(id, out var num))
            {
                return "!" + num.ToString("x8");
            }

            return id; // unknown shape; keep verbatim
        }

        if (!string.IsNullOrWhiteSpace(nodeNum) && uint.TryParse(nodeNum.Trim(), out var n))
        {
            return "!" + n.ToString("x8");
        }

        return null;
    }
}
