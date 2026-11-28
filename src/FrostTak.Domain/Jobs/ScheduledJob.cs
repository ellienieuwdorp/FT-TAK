namespace FrostTak.Domain.Jobs;

/// <summary>
/// A planned maintenance job the scheduler runs on an interval — purge old CoT
/// events, expired auth tokens, stale EUDs. The <see cref="Kind"/> binds the
/// row to a code-defined runner; admins control the schedule, the age
/// parameter, and whether it runs at all.
/// </summary>
public sealed class ScheduledJob
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? Description { get; set; }
    public bool Enabled { get; set; }
    public int IntervalMinutes { get; set; } = 1440;

    /// <summary>Age threshold in days — what "old" means for this job's kind.</summary>
    public int? ParamDays { get; set; }

    public DateTimeOffset? LastRunAt { get; set; }
    public string? LastResult { get; set; }
    public long? LastDurationMs { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
