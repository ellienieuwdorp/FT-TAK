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
    /// <summary>
    /// The channels <paramref name="username"/> may receive from / publish to —
    /// the GRANTS-ONLY base (no device overlay applied): what admin/effective
    /// views and the web channel catalogue show.
    /// </summary>
    ChannelSet Resolve(string? username);

    /// <summary>
    /// The base set minus the device's own mute overlay. A null/empty
    /// <paramref name="deviceUid"/> rides the "device:default" lane (uid-less
    /// legacy clients and the pre-presence window share it).
    /// </summary>
    ChannelSet Resolve(string? username, string? deviceUid);

    /// <summary>True when a sender's OUT channels reach a receiver's IN channels.</summary>
    bool Reaches(IReadOnlyCollection<string>? sourceOut, string? receiverUsername);

    /// <summary>Per-device variant: the receiver's IN set has its overlay applied.</summary>
    bool Reaches(IReadOnlyCollection<string>? sourceOut, string? receiverUsername, string? receiverDeviceUid);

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
    IAdminStore<GroupChannel> groupChannels,
    IAdminStore<DeviceChannelMute> deviceMutes) : IChannelRouting
{
    public const string Anon = "__ANON__";
    private static readonly ChannelSet AnonSet =
        new(new HashSet<string> { Anon }, new HashSet<string> { Anon });

    // username (lower) -> grants-only base sets. Rebuilt wholesale on refresh.
    private volatile IReadOnlyDictionary<string, ChannelSet> _byUser =
        new Dictionary<string, ChannelSet>();

    // "user\ndevice" (both lower) -> base minus that device's mute overlay.
    // Only (user, device) pairs with at least one overlay row have an entry;
    // every other device resolves straight to the base.
    private volatile IReadOnlyDictionary<string, ChannelSet> _byUserDevice =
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

    public ChannelSet Resolve(string? username, string? deviceUid)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return AnonSet; // QR/anon connections: no overlay, same as today
        }

        var key = DeviceKey(username, deviceUid);
        return _byUserDevice.TryGetValue(key, out var set) ? set : Resolve(username);
    }

    public bool Reaches(IReadOnlyCollection<string>? sourceOut, string? receiverUsername) =>
        Reaches(sourceOut, receiverUsername, null);

    public bool Reaches(IReadOnlyCollection<string>? sourceOut, string? receiverUsername, string? receiverDeviceUid)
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
        var ins = Resolve(receiverUsername, receiverDeviceUid).In;
        foreach (var channel in outs)
        {
            if (ins.Contains(channel))
            {
                return true;
            }
        }

        return false;
    }

    private static string DeviceKey(string username, string? deviceUid) =>
        username.ToLowerInvariant() + "\n" + DeviceChannelMute.Normalize(deviceUid).ToLowerInvariant();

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

        // Direct per-user subscriptions — grants only; device tuning is the
        // overlay pass below. Rows granting neither direction are skipped
        // defensively (the bootstrap sweep deletes legacy mute-mirrors, but a
        // rolled-back peer could still write one).
        foreach (var sub in await subscriptions.ListAsync(ct))
        {
            if (string.IsNullOrWhiteSpace(sub.Username) || string.IsNullOrWhiteSpace(sub.Channel)
                || (!sub.CanIn && !sub.CanOut))
            {
                continue;
            }

            var sets = Sets(sub.Username);
            if (sub.CanIn)
            {
                sets.AssignedIn = true;
                sets.In.Add(sub.Channel);
            }

            if (sub.CanOut)
            {
                sets.AssignedOut = true;
                sets.Out.Add(sub.Channel);
            }
        }

        // Group (team) subscriptions: every member inherits the group's channels.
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
                var sets = Sets(username);
                if (gc.CanIn)
                {
                    sets.AssignedIn = true;
                    sets.In.Add(gc.Channel);
                }

                if (gc.CanOut)
                {
                    sets.AssignedOut = true;
                    sets.Out.Add(gc.Channel);
                }
            }
        }

        // Materialise the grants-only base. A user with no ASSIGNED channel for
        // a direction falls back to __ANON__ there, so a one-directional
        // assignment never fully mutes them.
        var byUser = map.ToDictionary(
            kv => kv.Key,
            kv => new ChannelSet(
                kv.Value.In.Count > 0 || kv.Value.AssignedIn ? kv.Value.In : new HashSet<string> { Anon },
                kv.Value.Out.Count > 0 || kv.Value.AssignedOut ? kv.Value.Out : new HashSet<string> { Anon }));

        // Per-device overlays: effective = (Assigned ? granted : {__ANON__})
        // minus that device's muted set, per direction. A device that muted
        // every assigned channel gets the EMPTY set (silence, not a drop back
        // to broadcast); a grant-less user's overlay applies to the __ANON__
        // fallback itself, so even they can tune one device out of broadcast.
        var byUserDevice = new Dictionary<string, ChannelSet>();
        var overlays = (await deviceMutes.ListAsync(ct))
            .Where(m => !string.IsNullOrWhiteSpace(m.Username) && !string.IsNullOrWhiteSpace(m.Channel)
                        && (m.MutedIn || m.MutedOut))
            .GroupBy(m => DeviceKey(m.Username, m.DeviceUid));
        foreach (var overlay in overlays)
        {
            var userKey = overlay.Key[..overlay.Key.IndexOf('\n')];
            map.TryGetValue(userKey, out var entry);
            var baseIn = entry is { AssignedIn: true } ? entry.In : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Anon };
            var baseOut = entry is { AssignedOut: true } ? entry.Out : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Anon };

            var effIn = new HashSet<string>(baseIn, StringComparer.OrdinalIgnoreCase);
            var effOut = new HashSet<string>(baseOut, StringComparer.OrdinalIgnoreCase);
            foreach (var row in overlay)
            {
                if (row.MutedIn) { effIn.Remove(row.Channel); }
                if (row.MutedOut) { effOut.Remove(row.Channel); }
            }

            byUserDevice[overlay.Key] = new ChannelSet(effIn, effOut);
        }

        _byUser = byUser;
        _byUserDevice = byUserDevice;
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
