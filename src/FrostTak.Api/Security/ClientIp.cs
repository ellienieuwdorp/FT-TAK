using System.Net;
using System.Net.Sockets;

namespace FrostTak.Api.Security;

/// <summary>
/// Resolve the real client address behind the nginx chain. Kestrel only sees
/// the proxy socket (tak.home double-proxies: host nginx → web nginx → api),
/// and X-Forwarded-For is client-forgeable, so neither raw value is safe alone.
/// Walk XFF right-to-left skipping only trusted (private/loopback) hops — the
/// first untrusted address is the client; a forged left-side entry is never
/// reached because the walk stops at the first public hop.
/// </summary>
public static class ClientIp
{
    public static string From(HttpContext ctx)
    {
        var socket = Normalize(ctx.Connection.RemoteIpAddress);

        var fwd = ctx.Request.Headers["X-Forwarded-For"].ToString();
        if (string.IsNullOrWhiteSpace(fwd))
        {
            return socket?.ToString() ?? "unknown";
        }

        // Only honour XFF when the socket peer is itself a trusted proxy —
        // a direct (public) connection presenting XFF is spoofing it.
        if (socket is null || !IsTrustedHop(socket))
        {
            return socket?.ToString() ?? "unknown";
        }

        var hops = fwd.Split(',');
        for (var i = hops.Length - 1; i >= 0; i--)
        {
            if (!IPAddress.TryParse(hops[i].Trim(), out var hop))
            {
                break; // garbage in the chain — stop trusting it
            }

            var ip = Normalize(hop)!;
            if (!IsTrustedHop(ip))
            {
                return ip.ToString();
            }

            if (i == 0)
            {
                // Every hop is a private address (pure LAN deployment) — the
                // leftmost is the closest thing to a client address we have.
                return ip.ToString();
            }
        }

        return socket.ToString();
    }

    /// <summary>Socket address as a display string (IPv4-mapped IPv6 unwrapped).</summary>
    public static string? FromAddress(IPAddress? ip) => Normalize(ip)?.ToString();

    /// <summary>The resolved client address as an IPAddress (null if unresolvable) —
    /// for the web-console IP firewall, which matches on the forwarded client, not
    /// the proxy socket.</summary>
    public static IPAddress? ToAddress(HttpContext ctx) =>
        IPAddress.TryParse(From(ctx), out var ip) ? Normalize(ip) : null;

    private static IPAddress? Normalize(IPAddress? ip) =>
        ip is null ? null : ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    // Trusted = our proxy tier ONLY: loopback and the docker bridge ranges
    // (172.16/12, fc00::/7 for docker's IPv6 ULA). Deliberately NOT all of
    // RFC1918: on a LAN deployment the CLIENT is 192.168.x/10.x — trusting
    // those would skip the real client and let a forged XFF entry win.
    private static bool IsTrustedHop(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC; // fc00::/7 unique-local (docker ipv6)
        }

        var o = ip.GetAddressBytes();
        return o[0] == 172 && o[1] >= 16 && o[1] <= 31;
    }
}
