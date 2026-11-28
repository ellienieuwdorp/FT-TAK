namespace FrostTak.Plugins.Sdk;

/// <summary>
/// A scheduled-job runner a plugin registers through
/// <see cref="IPluginContext.RegisterScheduledJobAsync"/>. The job row (its
/// schedule, enabled flag, and age parameter) lives on the admin Schedules
/// page like any core maintenance job; the server's scheduler calls back into
/// the plugin when the job is due or an admin hits Run now. Return a one-line
/// human summary — it is stamped on the job row as the last result.
/// </summary>
public interface IPluginJobRunner
{
    Task<string> RunAsync(FrostTak.Domain.Jobs.ScheduledJob job, CancellationToken ct);
}

/// <summary>
/// The job a plugin wants on the Schedules page. <see cref="Id"/> is unique
/// within the plugin; the host derives the job kind as
/// <c>plugin:{pluginId}:{Id}</c> and seeds the row on first registration —
/// after that, the admin's schedule edits win (only name/description resync).
/// </summary>
public sealed record PluginJobSpec(
    string Id,
    string Name,
    string? Description = null,
    bool EnabledByDefault = false,
    int IntervalMinutes = 1440,
    int? ParamDays = null);

/// <summary>
/// A server-wide CoT ingest filter a plugin registers through
/// <see cref="IPluginContext.RegisterCotFilterAsync"/>. Runs for EVERY event
/// before it is persisted or fanned out — TAK clients, HTTP injects, and
/// other plugins' feeds alike. Return false to drop the event. Keep it fast
/// (it runs on the hot ingest path) and never throw — a throwing filter is
/// treated as "keep".
/// </summary>
public interface IPluginCotFilter
{
    bool ShouldIngest(FrostTak.Domain.Cot.CotEvent evt, string sourceId);
}
