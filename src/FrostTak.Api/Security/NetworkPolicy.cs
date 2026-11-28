using System.Net;
using FrostTak.Application.Options;

namespace FrostTak.Api.Security;

/// <summary>
/// Live, compiled form of <see cref="NetworkOptions"/>: the TCP/TLS accept
/// loops and the Kestrel port gate consult it on every new connection, and the
/// admin Network page swaps it atomically — toggles and allowlist edits apply
/// without a restart (to NEW connections; established streams are not cut).
/// A connection passes when its port is enabled AND its source matches the
/// global allowlist AND the per-port allowlist (an empty list matches all).
/// </summary>
public sealed class NetworkPolicy
{
    public const string CotTcp = "cotTcp";
    public const string CotTls = "cotTls";
    public const string Marti = "marti";
    public const string Enrollment = "enrollment";

    private sealed record CompiledList(IReadOnlyList<IPAddress> Addresses, IReadOnlyList<IPNetwork> Networks)
    {
        public bool IsEmpty => Addresses.Count == 0 && Networks.Count == 0;
    }

    private sealed record CompiledPort(bool Enabled, CompiledList Allow);

    private sealed record State(CompiledList Global, IReadOnlyDictionary<string, CompiledPort> Ports);

    private volatile State _state;

    public NetworkPolicy(FtTakOptions options)
    {
        _state = Compile(options.Network);
    }

    /// <summary>Re-compile after an admin edit; applies to the next connection.</summary>
    public void Update(NetworkOptions network) => _state = Compile(network);

    public bool Allows(string portKey, IPAddress? remote)
    {
        var state = _state;
        if (!state.Ports.TryGetValue(portKey, out var port) || !port.Enabled)
        {
            return false;
        }

        if (remote is null)
        {
            // No source address (e.g. unix socket) — only list-free ports pass.
            return state.Global.IsEmpty && port.Allow.IsEmpty;
        }

        var ip = remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
        return Matches(state.Global, ip) && Matches(port.Allow, ip);
    }

    /// <summary>Validates one allowlist entry; returns null when it parses.</summary>
    public static string? ValidateEntry(string entry)
    {
        var value = entry.Trim();
        if (value.Length == 0)
        {
            return "empty entry";
        }

        if (value.Contains('/'))
        {
            return IPNetwork.TryParse(value, out _) ? null : $"'{value}' is not a valid CIDR block";
        }

        return IPAddress.TryParse(value, out _) ? null : $"'{value}' is not a valid IP address";
    }

    private static bool Matches(CompiledList list, IPAddress ip)
    {
        if (list.IsEmpty)
        {
            return true;
        }

        foreach (var address in list.Addresses)
        {
            if (address.Equals(ip))
            {
                return true;
            }
        }

        foreach (var network in list.Networks)
        {
            // IPNetwork.Contains is family-strict; skip mismatched families.
            if (network.BaseAddress.AddressFamily == ip.AddressFamily && network.Contains(ip))
            {
                return true;
            }
        }

        return false;
    }

    private static CompiledList CompileList(IEnumerable<string> entries)
    {
        var addresses = new List<IPAddress>();
        var networks = new List<IPNetwork>();
        foreach (var entry in entries)
        {
            var value = entry.Trim();
            if (value.Length == 0)
            {
                continue;
            }

            if (value.Contains('/') && IPNetwork.TryParse(value, out var network))
            {
                networks.Add(network);
            }
            else if (IPAddress.TryParse(value, out var address))
            {
                addresses.Add(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
            }
            // Unparseable entries are rejected at the API; anything that still
            // slips through is ignored rather than silently matching all.
        }

        return new CompiledList(addresses, networks);
    }

    private static State Compile(NetworkOptions network) => new(
        CompileList(network.GlobalAllowList),
        new Dictionary<string, CompiledPort>
        {
            [CotTcp] = new(network.CotTcp.Enabled, CompileList(network.CotTcp.AllowList)),
            [CotTls] = new(network.CotTls.Enabled, CompileList(network.CotTls.AllowList)),
            [Marti] = new(network.Marti.Enabled, CompileList(network.Marti.AllowList)),
            [Enrollment] = new(network.Enrollment.Enabled, CompileList(network.Enrollment.AllowList)),
        });
}
