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

    /// <summary>
    /// Auto-install this package into the device profile ATAK fetches right after
    /// certificate enrollment (<c>/Marti/api/tls/profile/enrollment</c>). Mirrors
    /// the APK <see cref="FrostTak.Domain.Packages.ProductPackage.InstallOnEnrollment"/>.
    /// </summary>
    public bool InstallOnEnrollment { get; set; }

    /// <summary>
    /// Auto-install this package into the connection profile ATAK fetches on
    /// connect (<c>/Marti/api/device/profile/connection</c>). Honours ATAK's
    /// <c>syncSecago</c> window (via <see cref="PublishTime"/>) so a large map
    /// bundle installs once, not on every reconnect.
    /// </summary>
    public bool InstallOnConnection { get; set; }

    /// <summary>
    /// When the install flags were last (re)published. Bumped when an admin
    /// toggles an install flag so the package re-enters ATAK's <c>syncSecago</c>
    /// delta window and is re-pushed once. Defaults to <see cref="CreatedAt"/>.
    /// </summary>
    public DateTimeOffset PublishTime { get; set; }

    /// <summary>The effective group set — <see cref="Groups"/>, or the legacy single <see cref="Group"/>.</summary>
    public IReadOnlyList<string> AssignedGroups =>
        Groups is { Count: > 0 } ? Groups
        : string.IsNullOrWhiteSpace(Group) ? [] : [Group];
}
