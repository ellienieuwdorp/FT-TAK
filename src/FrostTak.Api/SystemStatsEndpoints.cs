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

        api.MapGet("/stats/system", (ISystemClock clock, FtTakOptions options) =>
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
                storage = ReadStorage(options.DataDir),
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

    /// <summary>
    /// Disk usage for the filesystem that actually backs the data directory
    /// (CoT DB, recordings, offline maps, data packages, map/overlay assets —
    /// all live under <c>DataDir</c>). On Linux/Docker the data dir is often a
    /// bind mount (e.g. <c>/data</c>) that shows up as its own mount point, so
    /// we pick the ready drive whose root is the LONGEST path-prefix of the
    /// resolved data dir — matching on segment boundaries so <c>/data</c> never
    /// matches <c>/database</c>. "used" mirrors <c>df</c> (TotalSize −
    /// TotalFreeSpace, i.e. incl. root-reserved blocks); "available" is what the
    /// (non-root) server process can actually write. Returns null on any error
    /// so the dashboard degrades to an em-dash rather than 500-ing the poll.
    /// </summary>
    private static object? ReadStorage(string dataDir)
    {
        try
        {
            var path = string.IsNullOrWhiteSpace(dataDir) ? AppContext.BaseDirectory : dataDir;
            var full = Path.GetFullPath(path);

            DriveInfo? best = null;
            var bestRootLen = -1;
            foreach (var d in DriveInfo.GetDrives())
            {
                string root;
                try
                {
                    if (!d.IsReady)
                    {
                        continue;
                    }

                    root = d.RootDirectory.FullName;
                }
                catch
                {
                    continue; // an unreadable/transient mount — skip it
                }

                if (PathIsUnder(full, root) && root.Length > bestRootLen)
                {
                    best = d;
                    bestRootLen = root.Length;
                }
            }

            if (best is null)
            {
                return null;
            }

            var total = best.TotalSize;
            var available = best.AvailableFreeSpace; // free space usable by this (non-root) process
            var used = total - best.TotalFreeSpace;  // actually consumed (df "Used")
            if (used < 0)
            {
                used = 0;
            }

            return new
            {
                path = full,
                mount = best.RootDirectory.FullName,
                totalBytes = total,
                usedBytes = used,
                availableBytes = available,
                usedPercent = total > 0 ? Math.Round(used / (double)total * 100.0, 1) : 0.0,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// True when <paramref name="full"/> is the mount root itself or sits
    /// beneath it, comparing on path segments (so "/data" is under "/" and
    /// under "/data", but "/database" is NOT under "/data").
    /// </summary>
    private static bool PathIsUnder(string full, string root)
    {
        if (string.IsNullOrEmpty(root))
        {
            return false;
        }

        if (root == "/")
        {
            return full.StartsWith('/');
        }

        var trimmed = root.TrimEnd('/');
        return full == trimmed
            || full.StartsWith(trimmed + "/", StringComparison.Ordinal);
    }
}
