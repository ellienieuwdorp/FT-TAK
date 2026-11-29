using System.Net;
using FrostTak.Api.Security;
using Microsoft.AspNetCore.Http;

namespace FrostTak.Api.Tests;

/// <summary>
/// The audit trail records ClientIp's output, so its anti-spoofing contract is
/// load-bearing: X-Forwarded-For is only honoured when the socket peer is a
/// trusted (private/loopback) proxy, and the walk stops at the first public
/// hop from the right — a client-forged left-side entry must never win.
/// </summary>
public class ClientIpTests
{
    private static HttpContext Ctx(string socket, string? xff = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(socket);
        if (xff is not null)
        {
            ctx.Request.Headers["X-Forwarded-For"] = xff;
        }

        return ctx;
    }

    [Fact]
    public void Direct_connection_uses_socket_address() =>
        Assert.Equal("203.0.113.9", ClientIp.From(Ctx("203.0.113.9")));

    [Fact]
    public void Xff_from_public_peer_is_spoofing_and_ignored() =>
        Assert.Equal("203.0.113.9", ClientIp.From(Ctx("203.0.113.9", "1.2.3.4")));

    [Fact]
    public void Single_proxy_resolves_the_forwarded_client() =>
        Assert.Equal("198.51.100.7", ClientIp.From(Ctx("172.18.0.5", "198.51.100.7")));

    [Fact]
    public void Double_proxy_chain_skips_private_hops() =>
        Assert.Equal("198.51.100.7", ClientIp.From(Ctx("127.0.0.1", "198.51.100.7, 172.18.0.5")));

    [Fact]
    public void Forged_left_entry_never_wins_over_rightmost_public_hop() =>
        Assert.Equal("203.0.113.5", ClientIp.From(Ctx("172.18.0.2", "6.6.6.6, 203.0.113.5")));

    [Fact]
    public void Lan_client_address_is_the_endpoint_not_a_trusted_hop() =>
        Assert.Equal("192.168.60.1", ClientIp.From(Ctx("172.18.0.5", "192.168.60.1")));

    [Fact]
    public void Lan_client_forging_xff_cannot_override_its_own_address() =>
        Assert.Equal("192.168.60.1", ClientIp.From(Ctx("172.18.0.5", "8.8.8.8, 192.168.60.1")));

    [Fact]
    public void Ipv4_mapped_ipv6_socket_is_unwrapped() =>
        Assert.Equal("203.0.113.9", ClientIp.From(Ctx("::ffff:203.0.113.9")));

    [Fact]
    public void Garbage_in_the_chain_falls_back_to_socket() =>
        Assert.Equal("172.18.0.5", ClientIp.From(Ctx("172.18.0.5", "not-an-ip, also-bad")));
}
