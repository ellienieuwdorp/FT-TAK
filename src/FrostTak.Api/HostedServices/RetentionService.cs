using FrostTak.Application.Options;
using FrostTak.Application.Ports;

namespace FrostTak.Api.HostedServices;

/// <summary>
/// Periodic retention sweep of the CoT journal (the journal is the server's
/// history: positions, tracks, chat and markers all live there, so this is what
/// keeps the database bounded). Window and cadence come from
/// <see cref="FtTakOptions.Retention"/> — editable live from the Settings page,
/// which can also trigger an immediate sweep via <see cref="SweepNowAsync"/>.
/// </summary>
public sealed class RetentionService(
    FtTakOptions options, ICotStore store, ILogger<RetentionService> logger) : BackgroundService
{
    private readonly SemaphoreSlim _sweepGate = new(1, 1);

    public DateTimeOffset? LastSweepAt { get; private set; }

    public int LastSweepDeleted { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let the host finish booting before the first sweep.
        try { await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            if (options.Retention.Enabled)
            {
                try
                {
                    await SweepNowAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Retention sweep failed");
                }
            }

            var sweep = TimeSpan.FromMinutes(Math.Clamp(options.Retention.SweepMinutes, 5, 24 * 60));
            try { await Task.Delay(sweep, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Run one sweep immediately; returns the number of rows deleted.</summary>
    public async Task<int> SweepNowAsync(CancellationToken ct)
    {
        await _sweepGate.WaitAsync(ct);
        try
        {
            var retention = options.Retention;
            var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(Math.Clamp(retention.CotMaxAgeDays, 1, 3650));
            var deleted = await store.DeleteOlderThanAsync(cutoff, retention.KeepLatestPerUid, ct);
            // Per-uid trail cap (0 = off): keep each track to its newest N points.
            if (retention.MaxPointsPerUid > 0)
            {
                deleted += await store.TrimToMaxPerUidAsync(retention.MaxPointsPerUid, ct);
            }

            LastSweepAt = DateTimeOffset.UtcNow;
            LastSweepDeleted = deleted;
            if (deleted > 0)
            {
                logger.LogInformation(
                    "Retention sweep removed {Deleted} CoT journal rows older than {Cutoff:u}", deleted, cutoff);
            }

            return deleted;
        }
        finally
        {
            _sweepGate.Release();
        }
    }
}
