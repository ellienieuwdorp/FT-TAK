using FrostTak.Domain.Gateways;

namespace FrostTak.Api.Security;

/// <summary>
/// Access control for CoT gateways, built on the SAME standard channel/group
/// routing every other principal uses (<see cref="IChannelRouting"/>:
/// <c>UserChannel</c> in/out grants + shared-group <c>GroupChannel</c>
/// inheritance, <c>__ANON__</c> default-all). A gateway is a first-class
/// principal identified as <c>gateway:&lt;id&gt;</c>; an admin grants it in/out
/// channels, or adds it to groups (<c>GroupMember.Username = "gateway:&lt;id&gt;"</c>)
/// that hold channel grants, exactly like a user.
///
/// On top of explicit access-control grants, a gateway's per-index Meshtastic
/// <see cref="MeshChannelBinding"/>s imply sharing on the bound channel: a
/// relay-in binding grants PUBLISH on that channel, a relay-out binding grants
/// RECEIVE. Combined with the relay name-match this makes the requirement
/// "gateways that share an in and/or out channel relay to each other; a shared
/// group relays; default __ANON__ relays" hold without forcing an admin to
/// duplicate the grant — while explicit grants can add more, and the standard
/// routing removes __ANON__ fallback for a principal that has been explicitly
/// assigned (a restriction stays a restriction).
/// </summary>
public sealed class GatewayAccess(IChannelRouting routing)
{
    /// <summary>Default-all channel used when a principal has no explicit assignment.</summary>
    public const string Anon = ChannelRoutingService.Anon;

    /// <summary>Gateway principal prefix in the channel/group routing tables.</summary>
    public const string PrincipalPrefix = "gateway:";

    /// <summary>The access-control principal name for a gateway.</summary>
    public static string Principal(string gatewayId) => PrincipalPrefix + gatewayId;

    /// <summary>A gateway's effective in/out channel sets (grants + mesh bindings + default-all).</summary>
    public sealed record Effective(IReadOnlySet<string> In, IReadOnlySet<string> Out);

    /// <summary>
    /// Resolve a gateway's effective channels. Explicit grants for
    /// <c>gateway:&lt;id&gt;</c> (direct or via shared groups) are unioned with
    /// the channels its mesh bindings reference; a principal with no explicit
    /// assignment for a direction keeps <c>__ANON__</c> (default all).
    /// </summary>
    public Effective Resolve(Gateway gateway, IReadOnlyList<MeshChannelBinding> bindings)
    {
        var grants = routing.Resolve(Principal(gateway.Id));

        var @in = new HashSet<string>(grants.In, StringComparer.OrdinalIgnoreCase);
        var @out = new HashSet<string>(grants.Out, StringComparer.OrdinalIgnoreCase);

        // A direction that has ONLY the __ANON__ fallback (nothing explicitly
        // assigned) stays open: __ANON__ plus anything bindings contribute.
        // (An explicitly assigned direction already dropped __ANON__ inside
        // ChannelRoutingService; we don't re-add it.)
        foreach (var b in bindings)
        {
            var ch = (b.Channel ?? "").Trim();
            if (ch.Length == 0)
            {
                continue;
            }

            if (b.RelayOut)
            {
                @in.Add(ch);
            }

            if (b.RelayIn)
            {
                @out.Add(ch);
            }
        }

        return new Effective(@in, @out);
    }

    /// <summary>True when <paramref name="gateway"/> may PUBLISH on <paramref name="channel"/>.</summary>
    public bool CanPublish(Gateway gateway, IReadOnlyList<MeshChannelBinding> bindings, string channel) =>
        Contains(Resolve(gateway, bindings).Out, channel);

    /// <summary>True when <paramref name="gateway"/> may RECEIVE on <paramref name="channel"/>.</summary>
    public bool CanReceive(Gateway gateway, IReadOnlyList<MeshChannelBinding> bindings, string channel) =>
        Contains(Resolve(gateway, bindings).In, channel);

    /// <summary>
    /// The standard routing check: a sender's OUT intersects a receiver's IN.
    /// sourceOut already includes the source's own publish; target IN the
    /// target's receive set. <c>__ANON__</c> in either set means default-all.
    /// </summary>
    public bool Reaches(IReadOnlyCollection<string> sourceOut, Gateway target, IReadOnlyList<MeshChannelBinding> targetBindings)
    {
        var ins = Resolve(target, targetBindings).In;
        if (sourceOut.Count == 0)
        {
            return false;
        }

        // Matches ChannelRoutingService.Reaches: a sender's OUT channel must
        // intersect the receiver's IN; __ANON__ on either side is default-all
        // for __ANON__-scoped traffic, not a wildcard for named channels.
        foreach (var ch in sourceOut)
        {
            if (ins.Contains(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Contains(IReadOnlySet<string> set, string channel) =>
        set.Contains(channel) || set.Contains(Anon);
}
