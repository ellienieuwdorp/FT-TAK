using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Options;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// Server performance + fleet composition for the dashboard: process/runtime
/// metrics (CPU, memory, GC, threads), server uptime, and a breakdown of the
/// connected devices by platform (ATAK/iTAK/WinTAK…) and app version — derived
/// from the <c>takv</c> detail each client reports in its self-position CoT.
/// </summary>
public static class SystemStatsEndpoints
{
    // Captured at module load — close enough to process start for an uptime read.
    private static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
    private static TimeSpan _lastCpu = Process.GetCurrentProcess().TotalProcessorTime;
    private static DateTimeOffset _lastSample = DateTimeOffset.UtcNow;
    private static readonly Lock CpuGate = new();

    public static void MapSystemStatsEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/stats/system", (ISystemClock clock) =>
        {
            var proc = Process.GetCurrentProcess();
            var now = clock.UtcNow;

            // CPU% since the previous poll (process time delta / wall-clock delta
            // / core count) — an instantaneous rate, not a lifetime average.
            double cpuPercent;
            lock (CpuGate)
            {
                var cpuNow = proc.TotalProcessorTime;
                var wall = (now - _lastSample).TotalMilliseconds;
                var busy = (cpuNow - _lastCpu).TotalMilliseconds;
                cpuPercent = wall > 0
                    ? Math.Clamp(busy / (wall * Environment.ProcessorCount) * 100.0, 0, 100)
                    : 0;
                _lastCpu = cpuNow;
                _lastSample = now;
            }

            var uptime = now - StartedAt;
            return Results.Ok(new
            {
                uptimeSeconds = (long)uptime.TotalSeconds,
                startedAt = StartedAt,
                cpuPercent = Math.Round(cpuPercent, 1),
                processorCount = Environment.ProcessorCount,
                memory = new
                {
                    workingSetBytes = proc.WorkingSet64,
                    managedBytes = GC.GetTotalMemory(false),
                    gcHeapBytes = GC.GetGCMemoryInfo().HeapSizeBytes,
                },
                threads = proc.Threads.Count,
                gc = new { gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2) },
                runtime = Environment.Version.ToString(),
                os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            });
        });

        // Fleet composition: counts of devices (online in the presence window)
        // grouped by platform and by app version.
        api.MapGet("/stats/devices", async (
            IDbContextFactory<TakDbContext> factory, FtTakOptions options, ISystemClock clock, CancellationToken ct) =>
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var since = clock.UtcNow.AddSeconds(-options.PresenceWindowSeconds);
            var euds = await db.Euds.AsNoTracking().Where(e => e.LastSeen >= since).ToListAsync(ct);

            var byPlatform = euds
                .GroupBy(e => string.IsNullOrWhiteSpace(e.Platform) ? "Unknown" : e.Platform!)
                .Select(g => new { platform = g.Key, count = g.Count() })
                .OrderByDescending(x => x.count)
                .ToList();

            var byVersion = euds
                .GroupBy(e => new
                {
                    Platform = string.IsNullOrWhiteSpace(e.Platform) ? "Unknown" : e.Platform!,
                    Version = string.IsNullOrWhiteSpace(e.TakVersion) ? "?" : e.TakVersion!,
                })
                .Select(g => new { platform = g.Key.Platform, version = g.Key.Version, count = g.Count() })
                .OrderByDescending(x => x.count)
                .ToList();

            var devices = euds
                .OrderByDescending(e => e.LastSeen)
                .Select(e => new
                {
                    uid = e.Uid,
                    callsign = e.Callsign,
                    platform = e.Platform,
                    device = e.Device,
                    os = e.Os,
                    version = e.TakVersion,
                    team = e.TeamName,
                    lastSeen = e.LastSeen,
                })
                .ToList();

            return Results.Ok(new { byPlatform, byVersion, devices });
        });
    }
}
