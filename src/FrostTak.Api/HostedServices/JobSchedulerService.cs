using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Application.Ports;
using FrostTak.Domain.Jobs;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api.HostedServices;

/// <summary>
/// A maintenance-job runner keyed by <see cref="ScheduledJob.Kind"/>. Runners
/// return a one-line human summary that is stored on the job row as LastResult.
/// </summary>
public interface IScheduledJobRunner
{
    string Kind { get; }

    Task<string> RunAsync(ScheduledJob job, CancellationToken ct);
}

/// <summary>Deletes CoT events older than ParamDays, keeping the latest event per uid.</summary>
public sealed class PurgeCotJobRunner(ICotStore store, ISystemClock clock) : IScheduledJobRunner
{
    public string Kind => "purge_cot";

    public async Task<string> RunAsync(ScheduledJob job, CancellationToken ct)
    {
        var days = Math.Max(1, job.ParamDays ?? 30);
        var deleted = await store.DeleteOlderThanAsync(clock.UtcNow.AddDays(-days), keepLatestPerUid: true, ct);
        return $"deleted {deleted} CoT event(s) older than {days}d (latest per uid kept)";
    }
}

/// <summary>Deletes auth tokens that expired more than ParamDays ago.</summary>
public sealed class PurgeExpiredTokensJobRunner(
    IDbContextFactory<TakDbContext> factory, ISystemClock clock) : IScheduledJobRunner
{
    public string Kind => "purge_expired_tokens";

    public async Task<string> RunAsync(ScheduledJob job, CancellationToken ct)
    {
        var days = Math.Max(0, job.ParamDays ?? 1);
        var cutoff = clock.UtcNow.AddDays(-days);
        await using var db = await factory.CreateDbContextAsync(ct);
        var deleted = await db.AuthTokens.Where(t => t.ExpiresAt < cutoff).ExecuteDeleteAsync(ct);
        return $"deleted {deleted} expired auth token(s)";
    }
}

/// <summary>Deletes EUD roster rows not seen for ParamDays. They re-appear on reconnect.</summary>
public sealed class PurgeStaleEudsJobRunner(
    IDbContextFactory<TakDbContext> factory, ISystemClock clock) : IScheduledJobRunner
{
    public string Kind => "purge_stale_euds";

    public async Task<string> RunAsync(ScheduledJob job, CancellationToken ct)
    {
        var days = Math.Max(1, job.ParamDays ?? 30);
        var cutoff = clock.UtcNow.AddDays(-days);
        await using var db = await factory.CreateDbContextAsync(ct);
        var deleted = await db.Euds.Where(e => e.LastSeen < cutoff).ExecuteDeleteAsync(ct);
        return $"deleted {deleted} EUD(s) unseen for {days}d";
    }
}

/// <summary>Trims audit + server-event log records older than ParamDays (file-backed rings).</summary>
public sealed class PurgeAuditLogJobRunner(
    FrostTak.Api.Events.AuditLog audit, FrostTak.Api.Events.EventLog events, ISystemClock clock) : IScheduledJobRunner
{
    public string Kind => "purge_audit_log";

    public Task<string> RunAsync(ScheduledJob job, CancellationToken ct)
    {
        var days = Math.Max(1, job.ParamDays ?? 30);
        var cutoff = clock.UtcNow.AddDays(-days);
        var audits = audit.PurgeOlderThan(cutoff);
        var evts = events.PurgeOlderThan(cutoff);
        return Task.FromResult($"deleted {audits} audit + {evts} event record(s) older than {days}d");
    }
}

/// <summary>Drops admin-Logs ring-buffer lines older than ParamDays (the ring also self-caps by count).</summary>
public sealed class PurgeServerLogsJobRunner(InMemoryLogSink sink, ISystemClock clock) : IScheduledJobRunner
{
    public string Kind => "purge_server_logs";

    public Task<string> RunAsync(ScheduledJob job, CancellationToken ct)
    {
        var days = Math.Max(1, job.ParamDays ?? 7);
        var dropped = sink.PurgeOlderThan(clock.UtcNow.AddDays(-days));
        return Task.FromResult($"dropped {dropped} buffered log line(s) older than {days}d");
    }
}

/// <summary>
/// Sweeps orphaned staging files left behind when a write died mid-flight — the
/// write-then-rename temp files under datapackages / tiles / elevation
/// (<c>.tmp-*</c> package zips, <c>*.tmp*</c> cache tiles, <c>.warp-*</c> GDAL
/// scratch). These are normally moved or deleted in-process; a crash orphans
/// them. Only files older than a conservative age are removed (packages/tiles
/// are written in seconds, the longest op is a minutes-long GDAL warp), so an
/// in-flight build is never touched. The Map Studio sidecar cleans its own
/// <c>work/</c> dirs, so those are left to it.
/// </summary>
public sealed class PurgeTempFilesJobRunner(
    FtTakOptions options, ISystemClock clock, ILogger<PurgeTempFilesJobRunner> logger) : IScheduledJobRunner
{
    public string Kind => "purge_temp_files";

    public Task<string> RunAsync(ScheduledJob job, CancellationToken ct)
    {
        // Floor the threshold at 2h regardless of ParamDays so we never race a
        // build; an admin can raise ParamDays for an even more cautious sweep.
        var maxAge = TimeSpan.FromHours(Math.Max(2.0, (job.ParamDays ?? 0) * 24.0));
        var cutoff = clock.UtcNow.UtcDateTime - maxAge;

        var targets = new (string Dir, string[] Globs)[]
        {
            (Path.Combine(options.DataDir, "datapackages"), [".tmp-*"]),
            (Path.Combine(options.DataDir, "tiles"), ["*.tmp*"]),
            (Path.Combine(options.DataDir, "elevation"), [".warp-*", "*.tmp*"]),
        };

        long removed = 0, bytes = 0;
        foreach (var (dir, globs) in targets)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var glob in globs)
            {
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(dir, glob, SearchOption.AllDirectories);
                }
                catch (IOException)
                {
                    continue;
                }

                foreach (var file in files)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        var info = new FileInfo(file);
                        if (info.LastWriteTimeUtc >= cutoff)
                        {
                            continue;
                        }

                        var len = info.Length;
                        File.Delete(file);
                        removed++;
                        bytes += len;
                    }
                    catch (IOException)
                    {
                        // in use or vanished — skip
                    }
                }
            }
        }

        if (removed > 0)
        {
            logger.LogInformation(
                "Temp-file sweep removed {Count} orphaned staging file(s), {Mb} MB", removed, bytes / 1024 / 1024);
        }

        return Task.FromResult($"removed {removed} orphaned temp file(s), {bytes / 1024 / 1024} MB");
    }
}

/// <summary>
/// Bridges a plugin's job runner into the scheduler under its host-derived
/// kind (<c>plugin:{pluginId}:{jobId}</c>).
/// </summary>
public sealed class PluginJobRunnerAdapter(string kind, FrostTak.Plugins.Sdk.IPluginJobRunner inner) : IScheduledJobRunner
{
    public string Kind => kind;

    public Task<string> RunAsync(ScheduledJob job, CancellationToken ct) => inner.RunAsync(job, ct);
}

/// <summary>
/// Resolves and executes job runners, and stamps the run outcome onto the job
/// row. Shared by the background scheduler and the Run-now endpoint. Core
/// runners are DI-registered; plugins register and unregister theirs at
/// runtime through the plugin host.
/// </summary>
public sealed class JobRegistry(IEnumerable<IScheduledJobRunner> runners, ISystemClock clock)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IScheduledJobRunner> _byKind =
        new(runners.ToDictionary(r => r.Kind, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

    public bool Knows(string kind) => _byKind.ContainsKey(kind);

    public void Register(IScheduledJobRunner runner) => _byKind[runner.Kind] = runner;

    public void Unregister(string kind) => _byKind.TryRemove(kind, out _);

    public async Task<string> RunAndRecordAsync(ScheduledJob job, IAdminStore<ScheduledJob> store, CancellationToken ct)
    {
        if (!_byKind.TryGetValue(job.Kind, out var runner))
        {
            return $"no runner for kind '{job.Kind}'";
        }

        var watch = Stopwatch.StartNew();
        string result;
        try
        {
            result = await runner.RunAsync(job, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            result = $"failed: {e.Message}";
        }

        watch.Stop();
        job.LastRunAt = clock.UtcNow;
        job.LastResult = result;
        job.LastDurationMs = watch.ElapsedMilliseconds;
        await store.UpdateAsync(job, ct);
        return result;
    }
}

/// <summary>
/// The scheduler loop: once a minute, runs every enabled job whose interval has
/// elapsed since its last run. Jobs run sequentially — these are maintenance
/// sweeps, not latency-sensitive work.
/// </summary>
public sealed class JobSchedulerService(
    JobRegistry registry,
    IAdminStore<ScheduledJob> store,
    ISystemClock clock,
    ILogger<JobSchedulerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish booting before the first pass.
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var job in await store.ListAsync(stoppingToken))
                {
                    if (!job.Enabled || !registry.Knows(job.Kind))
                    {
                        continue;
                    }

                    var due = job.LastRunAt is null
                        || job.LastRunAt.Value.AddMinutes(Math.Max(1, job.IntervalMinutes)) <= clock.UtcNow;
                    if (!due)
                    {
                        continue;
                    }

                    var result = await registry.RunAndRecordAsync(job, store, stoppingToken);
                    logger.LogInformation("Scheduled job {Job}: {Result}", job.Name, result);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Job scheduler pass failed");
            }

            try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
