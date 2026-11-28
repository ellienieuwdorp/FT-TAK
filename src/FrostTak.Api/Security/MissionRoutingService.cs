using System.Collections.Concurrent;
using FrostTak.Application.Admin;
using FrostTak.Domain.Cot;

namespace FrostTak.Api.Security;

/// <summary>
/// Mission-scoped stream routing: who subscribes to which mission (so the
/// fan-out can honour Marti <c>&lt;dest mission="…"/&gt;</c> addressing), and
/// the hook that records mission-addressed CoT into the mission's content +
/// change journal. The membership set is cached in memory — primed at startup,
/// updated by the subscription endpoints — because the check runs per event per
/// connection.
/// </summary>
public interface IMissionRouting
{
    bool IsMember(string missionName, string? clientUid);

    /// <summary>Record a mission-addressed CoT event as mission content (idempotent per uid).</summary>
    Task RecordMissionEventAsync(string missionName, CotEvent evt, string? senderUid, CancellationToken ct);

    void AddMember(string missionName, string clientUid);

    void RemoveMember(string missionName, string? clientUid);

    Task RefreshAsync(CancellationToken ct = default);
}

public sealed class MissionRoutingService(
    IAdminStore<Domain.Missions.MissionSubscription> subscriptions,
    IAdminStore<Domain.Missions.Mission> missions,
    MissionDataService missionData,
    FrostTak.Application.Abstractions.ISystemClock clock) : IMissionRouting
{
    private readonly ConcurrentDictionary<string, HashSet<string>> _members = new(StringComparer.OrdinalIgnoreCase);

    public bool IsMember(string missionName, string? clientUid)
    {
        if (clientUid is null || !_members.TryGetValue(missionName, out var set))
        {
            return false;
        }

        lock (set)
        {
            return set.Contains(clientUid);
        }
    }

    public void AddMember(string missionName, string clientUid) =>
        _members.AddOrUpdate(
            missionName,
            _ => [clientUid],
            (_, set) => { lock (set) { set.Add(clientUid); } return set; });

    public void RemoveMember(string missionName, string? clientUid)
    {
        if (!_members.TryGetValue(missionName, out var set))
        {
            return;
        }

        lock (set)
        {
            if (clientUid is null)
            {
                set.Clear();
            }
            else
            {
                set.Remove(clientUid);
            }
        }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        foreach (var sub in await subscriptions.ListAsync(ct))
        {
            AddMember(sub.MissionName, sub.ClientUid);
        }
    }

    public async Task RecordMissionEventAsync(string missionName, CotEvent evt, string? senderUid, CancellationToken ct)
    {
        if (!missionData.AddUid(missionName, evt.Uid, clock.UtcNow, senderUid))
        {
            return; // already associated — a position refresh, not a new item
        }

        var guid = (await missions.ListAsync(ct))
            .FirstOrDefault(m => string.Equals(m.Name, missionName, StringComparison.OrdinalIgnoreCase))?.Id ?? "";
        missionData.RecordChange(new MissionChangeEntry(
            "ADD_CONTENT", missionName, guid, clock.UtcNow, senderUid, evt.Uid, null));
    }
}
