namespace FrostTak.Domain.DataPackages;

/// <summary>
/// A data package — a hash-addressed bundle (map layers, certs, configs) TAK
/// clients download. <see cref="Groups"/> scopes visibility for RBAC data
/// packages (members of ANY assigned group/channel may list/download it; empty
/// = visible to all). Blob upload + the Marti sync API attach to this record.
/// </summary>
public sealed class DataPackage
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Hash { get; set; }
    public long SizeBytes { get; set; }
    public string? MimeType { get; set; }

    /// <summary>
    /// Legacy single-group scope. Kept so pre-existing rows keep working; new
    /// assignments use <see cref="Groups"/>. <see cref="AssignedGroups"/> reads
    /// both.
    /// </summary>
    public string? Group { get; set; }

    /// <summary>
    /// RBAC scope: the groups/channels this package is visible to. Empty = all.
    /// Stored as a comma-joined column (see TakDbContext).
    /// </summary>
    public List<string> Groups { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The effective group set — <see cref="Groups"/>, or the legacy single <see cref="Group"/>.</summary>
    public IReadOnlyList<string> AssignedGroups =>
        Groups is { Count: > 0 } ? Groups
        : string.IsNullOrWhiteSpace(Group) ? [] : [Group];
}
