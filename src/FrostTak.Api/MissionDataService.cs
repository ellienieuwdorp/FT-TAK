using FrostTak.Application.Options;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>One entry in a mission's change feed (OTS <c>mission_changes</c>).</summary>
public sealed record MissionChangeEntry(
    string Type,            // CREATE_MISSION | ADD_CONTENT | REMOVE_CONTENT
    string MissionName,
    string MissionGuid,
    DateTimeOffset Timestamp,
    string? CreatorUid,
    string? ContentUid,     // map-item uid for uid-based content
    string? ContentHash);   // blob hash for file content

/// <summary>A map item (CoT uid) associated with a mission.</summary>
public sealed record MissionUidEntry(
    string MissionName,
    string Uid,
    DateTimeOffset AddedAt,
    string? CreatorUid);

/// <summary>
/// Disk-backed Data Sync state: the per-mission change journal and the set of
/// associated map-item uids. JSON files under <c>{DataDir}/missions</c> — same
/// zero-migration pattern as device profiles / update server.
/// </summary>
public sealed class MissionDataService(FtTakOptions options)
{
    private readonly JsonFileRepository<MissionChangeEntry> _changes =
        new(Path.Combine(options.DataDir, "missions", "changes.json"));

    private readonly JsonFileRepository<MissionUidEntry> _uids =
        new(Path.Combine(options.DataDir, "missions", "uids.json"));

    public void RecordChange(MissionChangeEntry entry) => _changes.Add(entry);

    public IReadOnlyList<MissionChangeEntry> ChangesFor(string missionName) =>
        _changes.List()
            .Where(c => string.Equals(c.MissionName, missionName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(c => c.Timestamp)
            .ToList();

    /// <summary>Associate a uid; returns false when it was already present.</summary>
    public bool AddUid(string missionName, string uid, DateTimeOffset now, string? creatorUid)
    {
        if (UidsFor(missionName).Any(u => u.Uid == uid))
        {
            return false;
        }

        _uids.Add(new MissionUidEntry(missionName, uid, now, creatorUid));
        return true;
    }

    public bool RemoveUid(string missionName, string uid) =>
        _uids.Remove(u =>
            string.Equals(u.MissionName, missionName, StringComparison.OrdinalIgnoreCase) && u.Uid == uid);

    /// <summary>Every mission↔uid association (for the live-tracking index).</summary>
    public IReadOnlyList<MissionUidEntry> AllUids() => _uids.List();

    public IReadOnlyList<MissionUidEntry> UidsFor(string missionName) =>
        _uids.List()
            .Where(u => string.Equals(u.MissionName, missionName, StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <summary>
    /// File content hashes currently attached to the mission, derived from the
    /// change journal (every ADD_CONTENT with a hash, minus later REMOVE_CONTENT).
    /// Files are journal-only (unlike map items, which also live in the uid set).
    /// </summary>
    public IReadOnlyList<string> FileHashesFor(string missionName)
    {
        var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _changes.List()
                     .Where(c => string.Equals(c.MissionName, missionName, StringComparison.OrdinalIgnoreCase)
                                 && c.ContentHash is not null)
                     .OrderBy(c => c.Timestamp))
        {
            if (c.Type == "REMOVE_CONTENT")
            {
                present.Remove(c.ContentHash!);
            }
            else
            {
                present.Add(c.ContentHash!);
            }
        }

        return present.ToList();
    }

    public void PurgeMission(string missionName)
    {
        _uids.Remove(u => string.Equals(u.MissionName, missionName, StringComparison.OrdinalIgnoreCase));
        _changes.Remove(c => string.Equals(c.MissionName, missionName, StringComparison.OrdinalIgnoreCase));
    }
}
