using FrostTak.Api.Hubs;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Options;
using FrostTak.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;

namespace FrostTak.Api.Events;

/// <summary>
/// The COT EVENTS log: a bounded, JSON-file-backed ring of notable server
/// occurrences, pushed live to the operator over SignalR (<c>event</c>) and
/// read back via REST. Shared singleton — the geofence evaluator, the broker
/// projector and mission/delete paths all record through it.
/// </summary>
public sealed class EventLog(FtTakOptions options, ISystemClock clock, IHubContext<CotHub> hub, ILogger<EventLog> logger)
{
    private const int Cap = 500;
    private readonly JsonFileRepository<CotEventRecord> _store =
        new(Path.Combine(options.DataDir, "events", "events.json"));
    private readonly Lock _gate = new();

    public IReadOnlyList<CotEventRecord> Recent(int limit = 200) =>
        _store.List().OrderByDescending(e => e.At).Take(Math.Clamp(limit, 1, Cap)).ToList();

    /// <summary>Age-based cleanup for the scheduled purge job; returns the count removed.</summary>
    public int PurgeOlderThan(DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            var doomed = _store.List().Count(e => e.At < cutoff);
            if (doomed > 0)
            {
                _store.Remove(e => e.At < cutoff);
            }

            return doomed;
        }
    }

    public void Record(string kind, string severity, string title, string? detail = null,
        string? uid = null, double? lat = null, double? lon = null, string? cotType = null)
    {
        var rec = new CotEventRecord(
            Guid.NewGuid().ToString("N"), kind, severity, title, detail, uid, lat, lon, clock.UtcNow, cotType);

        lock (_gate)
        {
            _store.Add(rec);
            Trim();
        }

        // Fire-and-forget push; a slow/absent hub must never block the caller
        // (the geofence evaluator runs on the broker's hot path). Events are an
        // operational feed: any signed-in session, never anonymous map views.
        _ = hub.Clients.Group(Hubs.CotHub.AuthenticatedGroup).SendAsync("event", rec)
            .ContinueWith(t => logger.LogDebug(t.Exception, "event push failed"),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    private void Trim()
    {
        var all = _store.List();
        if (all.Count <= Cap)
        {
            return;
        }

        var cutoff = all.OrderByDescending(e => e.At).Skip(Cap).Select(e => e.At).First();
        _store.Remove(e => e.At <= cutoff);
    }
}

/// <summary>
/// The AUDIT log: administrative/system actions, same storage + live-push shape
/// as <see cref="EventLog"/> but on the <c>audit</c> SignalR channel and a
/// separate file. Recorded at the mutating endpoints.
/// </summary>
public sealed class AuditLog(FtTakOptions options, ISystemClock clock, IHubContext<CotHub> hub, ILogger<AuditLog> logger)
{
    private const int Cap = 1000;
    private readonly JsonFileRepository<AuditRecord> _store =
        new(Path.Combine(options.DataDir, "events", "audit.json"));
    private readonly Lock _gate = new();

    public IReadOnlyList<AuditRecord> Recent(int limit = 200) =>
        _store.List().OrderByDescending(a => a.At).Take(Math.Clamp(limit, 1, Cap)).ToList();

    /// <summary>Age-based cleanup for the scheduled purge job; returns the count removed.</summary>
    public int PurgeOlderThan(DateTimeOffset cutoff)
    {
        lock (_gate)
        {
            var doomed = _store.List().Count(a => a.At < cutoff);
            if (doomed > 0)
            {
                _store.Remove(a => a.At < cutoff);
            }

            return doomed;
        }
    }

    public void Record(string actor, string action, string target, string? detail = null, string? ip = null, string? client = null)
    {
        var rec = new AuditRecord(
            Guid.NewGuid().ToString("N"), string.IsNullOrWhiteSpace(actor) ? "system" : actor,
            action, target, detail, clock.UtcNow, ip, client);

        lock (_gate)
        {
            _store.Add(rec);
            var all = _store.List();
            if (all.Count > Cap)
            {
                var cutoff = all.OrderByDescending(a => a.At).Skip(Cap).Select(a => a.At).First();
                _store.Remove(a => a.At <= cutoff);
            }
        }

        // The audit trail records admin actions — administrators only.
        _ = hub.Clients.Group(Hubs.CotHub.AdminsGroup).SendAsync("audit", rec)
            .ContinueWith(t => logger.LogDebug(t.Exception, "audit push failed"),
                TaskContinuationOptions.OnlyOnFaulted);
    }
}
