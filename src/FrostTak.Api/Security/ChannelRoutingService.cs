using System.Collections.Concurrent;
using FrostTak.Application.Admin;
using FrostTak.Domain.Access;

namespace FrostTak.Api.Security;

/// <summary>A user's resolved channel sets.</summary>
public sealed record ChannelSet(IReadOnlySet<string> In, IReadOnlySet<string> Out);

/// <summary>
/// Resolves the IN/OUT channel sets a connection routes on (the TAK channels
/// model). Membership is keyed by the identity a connection presents — its
/// client-cert CN / login username. A user with no explicit subscriptions
/// defaults to <c>__ANON__</c> both ways, preserving broadcast on an
/// unconfigured server. Cached in memory (primed at startup, refreshed on
/// assignment change) because the check runs per event per connection.
/// </summary>
public interface IChannelRouting
{
    /// <summary>The channels <paramref name="username"/> may receive from / publish to.</summary>
    ChannelSet Resolve(string? username);

    /// <summary>True when a sender's OUT channels reach a receiver's IN channels.</summary>
    bool Reaches(IReadOnlyCollection<string>? sourceOut, string? receiverUsername);

    Task RefreshAsync(CancellationToken ct = default);

    /// <summary>
    /// Raised after every routing-table rebuild (membership edits, device
    /// mutes). Lets per-session caches (the web hub's visible sets) follow
    /// Access Control instantly instead of polling. Handlers must be fast and
    /// non-throwing.
    /// </summary>
    event Action? Changed;
}

public sealed class ChannelRoutingService(
    IAdminStore<UserChannel> subscriptions,
    IAdminStore<GroupMember> groupMembers,
    IAdminStore<GroupChannel> groupChannels) : IChannelRouting
{
    public const string Anon = "__ANON__";
    private static readonly ChannelSet AnonSet =
        new(new HashSet<string> { Anon }, new HashSet<string> { Anon });

    // username (lower) -> resolved sets. Rebuilt wholesale on refresh.
    private volatile IReadOnlyDictionary<string, ChannelSet> _byUser =
        new Dictionary<string, ChannelSet>();

    public event Action? Changed;

    public ChannelSet Resolve(string? username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return AnonSet;
        }

        return _byUser.TryGetValue(username.ToLowerInvariant(), out var set) ? set : AnonSet;
    }

    public bool Reaches(IReadOnlyCollection<string>? sourceOut, string? receiverUsername)
    {
        // null = an untagged source (web/legacy callers): rides the __ANON__
        // lane. EMPTY is different — a sender whose every publish channel is
        // muted (deselected on the device) reaches NOBODY until re-selected;
        // collapsing it to __ANON__ would broadcast exactly what they muted.
        if (sourceOut is { Count: 0 })
        {
            return false;
        }

        var outs = sourceOut ?? [Anon];
        var ins = Resolve(receiverUsername).In;
        foreach (var channel in outs)
        {
            if (ins.Contains(channel))
            {
                return true;
            }
        }

        return false;
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var map = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        Entry Sets(string username)
        {
            var key = username.ToLowerInvariant();
            if (!map.TryGetValue(key, out var sets))
            {
                sets = new Entry();
                map[key] = sets;
            }

            return sets;
        }

        // Direct per-user subscriptions. A membership the device muted (the
        // ATAK channels toggle) stays ASSIGNED but drops out of the effective
        // set, so routing skips it without the grant being lost. Rows with
        // neither CanIn nor CanOut are mute-mirrors for group-inherited grants
        // (ApplyToggleAsync materialises them) — they grant nothing themselves
        // but their mute flags apply to the group union below.
        var mutes = new Dictionary<(string User, string Channel), (bool In, bool Out)>();
        foreach (var sub in await subscriptions.ListAsync(ct))
        {
            if (string.IsNullOrWhiteSpace(sub.Username) || string.IsNullOrWhiteSpace(sub.Channel))
            {
                continue;
            }

            mutes[(sub.Username.ToLowerInvariant(), sub.Channel.ToLowerInvariant())] = (sub.MutedIn, sub.MutedOut);
            var sets = Sets(sub.Username);
            if (sub.CanIn)
            {
                sets.AssignedIn = true;
                if (!sub.MutedIn) { sets.In.Add(sub.Channel); }
            }

            if (sub.CanOut)
            {
                sets.AssignedOut = true;
                if (!sub.MutedOut) { sets.Out.Add(sub.Channel); }
            }
        }

        // Group (team) subscriptions: every member inherits the group's
        // channels — except where that member's own device muted the channel
        // (direct row OR mute-mirror): a device deselect always wins until the
        // device re-selects, matching the TAK channels contract. The channel
        // still counts as ASSIGNED so muting everything means silence.
        var members = (await groupMembers.ListAsync(ct))
            .Where(m => !string.IsNullOrWhiteSpace(m.GroupName) && !string.IsNullOrWhiteSpace(m.Username))
            .ToLookup(m => m.GroupName, m => m.Username, StringComparer.OrdinalIgnoreCase);
        foreach (var gc in await groupChannels.ListAsync(ct))
        {
            if (string.IsNullOrWhiteSpace(gc.GroupName) || string.IsNullOrWhiteSpace(gc.Channel))
            {
                continue;
            }

            foreach (var username in members[gc.GroupName])
            {
                mutes.TryGetValue((username.ToLowerInvariant(), gc.Channel.ToLowerInvariant()), out var muted);
                var sets = Sets(username);
                if (gc.CanIn)
                {
                    sets.AssignedIn = true;
                    if (!muted.In) { sets.In.Add(gc.Channel); }
                }

                if (gc.CanOut)
                {
                    sets.AssignedOut = true;
                    if (!muted.Out) { sets.Out.Add(gc.Channel); }
                }
            }
        }

        // Materialise. A user with no ASSIGNED channel for a direction falls
        // back to __ANON__ there, so a one-directional assignment never fully
        // mutes them. A user who HAS assignments but muted them all gets the
        // empty set instead — deselecting every channel on the device means
        // silence, not a drop back to broadcast.
        _byUser = map.ToDictionary(
            kv => kv.Key,
            kv => new ChannelSet(
                kv.Value.In.Count > 0 || kv.Value.AssignedIn ? kv.Value.In : new HashSet<string> { Anon },
                kv.Value.Out.Count > 0 || kv.Value.AssignedOut ? kv.Value.Out : new HashSet<string> { Anon }));

        Changed?.Invoke();
    }

    private sealed class Entry
    {
        public HashSet<string> In { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Out { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool AssignedIn { get; set; }

        public bool AssignedOut { get; set; }
    }
}
