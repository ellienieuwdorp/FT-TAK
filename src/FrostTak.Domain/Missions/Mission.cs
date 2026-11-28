namespace FrostTak.Domain.Missions;

/// <summary>
/// A Data Sync mission — a shared, persistent collaboration space (map markers,
/// files, logs) that TAK clients subscribe to. This is the create/list seed of
/// the Missions context; subscriptions, change feeds, content and roles follow.
/// </summary>
public sealed class Mission
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }

    /// <summary>Mission tool: <c>public</c> or <c>vbm</c> (fires/CoP style).</summary>
    public string Tool { get; set; } = "public";

    public string? CreatorUid { get; set; }

    public DateTimeOffset CreateTime { get; set; }
}
