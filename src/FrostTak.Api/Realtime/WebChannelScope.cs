using System.Collections.Concurrent;
using FrostTak.Api.Security;

namespace FrostTak.Api.Realtime;

/// <summary>
/// Channel scoping for the WEB surface (the SignalR live feed and the REST
/// backfill), mirroring the TAK-stream rule: a signed-in user receives only the
/// channels they are members of — the effective IN set for the "web"
/// pseudo-device (grants minus the user's web tuner mutes, one overlay shared
/// by all of the user's browser sessions; device overlays never bleed in) —
/// and the administrator role grants NO extra visibility; admins manage
/// membership in Access Control but their own session sees only their
/// subscriptions.
///
/// One deliberate web-specific addition: the <c>__ANON__</c> lane is always
/// visible to every session, signed-in or not. It is the default/unscoped lane
/// where web markers, device presence and other untagged traffic publish, so an
/// operator's own markers and the team roster never vanish when they gain
/// channel memberships. Presence is NOT specially exempted — like the TAK
/// stream, presence stays visible because its publishers emit it on __ANON__
/// (devices) or on every channel (plugins), not because of its CoT type.
/// </summary>
public static class WebChannelScope
{
    /// <summary>The channels <paramref name="username"/>'s web session may see.</summary>
    public static HashSet<string> VisibleChannels(IChannelRouting routing, string? username)
    {
        var set = new HashSet<string>(
            routing.Resolve(username, Domain.Access.DeviceChannelMute.WebDevice).In,
            StringComparer.OrdinalIgnoreCase)
        {
            ChannelRoutingService.Anon,
        };
        return set;
    }

    /// <summary>
    /// True when a frame is visible to a session: untagged (null) frames ride
    /// the __ANON__ lane (visible to all); tagged frames need a shared channel.
    /// An EMPTY tag set is a sender who muted every publish channel on their
    /// device — visible to nobody, not a fall-through to the __ANON__ lane.
    /// </summary>
    public static bool CanSee(IReadOnlyCollection<string>? frameChannels, IReadOnlySet<string> visible) =>
        frameChannels is null || frameChannels.Any(visible.Contains);
}

/// <summary>One live web hub connection and what it may see.</summary>
public sealed record WebCotSubscriber(string? Username, bool IsAdmin, IReadOnlySet<string> Visible);

/// <summary>
/// Registry of live web hub connections (connection id → identity + visible
/// channel set). The broadcaster consults it per frame to target exactly the
/// sessions allowed to see it (no SignalR per-channel groups: a frame published
/// into several channels would reach a multi-member connection once per group).
/// Visible sets are recomputed the moment the routing table is rebuilt — every
/// membership edit and device mute calls <see cref="IChannelRouting.RefreshAsync"/>,
/// which raises <see cref="IChannelRouting.Changed"/> — so web scoping follows
/// Access Control with no polling window. (The authenticated/admins SignalR
/// groups used by the event/audit feeds are connect-time: a ROLE change applies
/// on the session's next connect.)
/// </summary>
public sealed class WebCotSubscribers
{
    private readonly IChannelRouting _routing;
    private readonly ConcurrentDictionary<string, WebCotSubscriber> _byConnection = new();

    public WebCotSubscribers(IChannelRouting routing)
    {
        _routing = routing;
        routing.Changed += Refresh;
    }

    public void Set(string connectionId, WebCotSubscriber subscriber) =>
        _byConnection[connectionId] = subscriber;

    public void Remove(string connectionId) =>
        _byConnection.TryRemove(connectionId, out _);

    /// <summary>Connection ids allowed to see a frame published into <paramref name="channels"/>.</summary>
    public IReadOnlyList<string> ConnectionsFor(IReadOnlyCollection<string>? channels)
    {
        var ids = new List<string>();
        foreach (var (id, sub) in _byConnection)
        {
            if (WebChannelScope.CanSee(channels, sub.Visible))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>Re-resolve every connection's visible set against current routing.</summary>
    public void Refresh()
    {
        foreach (var (id, sub) in _byConnection)
        {
            _byConnection.TryUpdate(
                id, sub with { Visible = WebChannelScope.VisibleChannels(_routing, sub.Username) }, sub);
        }
    }
}
