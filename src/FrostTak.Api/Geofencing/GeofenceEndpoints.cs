using FrostTak.Api.Events;
using FrostTak.Application.Abstractions;
using FrostTak.Domain.Geofencing;

namespace FrostTak.Api.Geofencing;

/// <summary>
/// Geofence CRUD + the COT EVENTS and AUDIT read APIs. Fences are owned by the
/// evaluator (which holds the live in/out state), so CRUD mutates its store
/// directly. Mutations are admin-gated by the bearer middleware (under /api).
/// </summary>
public static class GeofenceEndpoints
{
    public static void MapGeofenceEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/geofences", (GeofenceEvaluatorService svc) =>
            Results.Ok(svc.Store.List().OrderBy(f => f.Name)));

        api.MapPost("/geofences", (GeofenceRequest req, GeofenceEvaluatorService svc, ISystemClock clock,
            AuditLog audit, HttpContext ctx) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "name is required" });
            }

            var shape = (req.Shape ?? "circle").Trim().ToLowerInvariant();
            if (shape is not ("circle" or "polygon"))
            {
                return Results.BadRequest(new { error = "shape must be circle or polygon" });
            }

            if (shape == "circle" && req.RadiusMeters is not > 0)
            {
                return Results.BadRequest(new { error = "a circle needs a positive radiusMeters" });
            }

            if (shape == "polygon" && (req.Vertices is null || req.Vertices.Count < 3))
            {
                return Results.BadRequest(new { error = "a polygon needs at least 3 vertices" });
            }

            var fence = new Geofence
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = req.Name.Trim(),
                Shape = shape,
                CenterLat = req.CenterLat ?? 0,
                CenterLon = req.CenterLon ?? 0,
                RadiusMeters = req.RadiusMeters ?? 0,
                Vertices = req.Vertices ?? [],
                Trigger = (req.Trigger ?? "both").Trim().ToLowerInvariant() is "enter" or "exit" ? req.Trigger!.Trim().ToLowerInvariant() : "both",
                WatchGroups = Clean(req.WatchGroups),
                AlertGroups = Clean(req.AlertGroups),
                Active = req.Active ?? true,
                CreatedBy = Actor(ctx),
                CreatedAt = clock.UtcNow,
            };
            svc.Store.Add(fence);
            audit.Record(Actor(ctx), "geofence.create", fence.Name, $"{fence.Shape}");
            svc.Republish(); // push the new ring to TAK clients now
            return Results.Ok(fence);
        });

        api.MapPut("/geofences/{id}", (string id, GeofenceRequest req, GeofenceEvaluatorService svc,
            AuditLog audit, HttpContext ctx) =>
        {
            var found = svc.Store.Update(f => f.Id == id, f =>
            {
                if (!string.IsNullOrWhiteSpace(req.Name)) { f.Name = req.Name.Trim(); }
                if (req.Active is { } a) { f.Active = a; }
                if (req.Trigger is not null) { f.Trigger = req.Trigger.Trim().ToLowerInvariant() is "enter" or "exit" ? req.Trigger.Trim().ToLowerInvariant() : "both"; }
                if (req.WatchGroups is not null) { f.WatchGroups = Clean(req.WatchGroups); }
                if (req.AlertGroups is not null) { f.AlertGroups = Clean(req.AlertGroups); }
                if (req.RadiusMeters is { } r && f.Shape == "circle") { f.RadiusMeters = r; }
                return f;
            });
            if (found)
            {
                audit.Record(Actor(ctx), "geofence.update", id);
                svc.Republish(); // re-emit (or force-delete if deactivated) on TAK clients
            }

            return found ? Results.Ok() : Results.NotFound();
        });

        api.MapDelete("/geofences/{id}", (string id, GeofenceEvaluatorService svc, AuditLog audit, HttpContext ctx) =>
        {
            var removed = svc.Store.Remove(f => f.Id == id);
            if (removed)
            {
                svc.NotifyStore.Remove(n => n.FenceId == id); // orphaned opt-ins go with the fence
                audit.Record(Actor(ctx), "geofence.delete", id);
                svc.Republish(); // force-delete the ring from TAK clients
            }

            return removed ? Results.Ok(new { deleted = id }) : Results.NotFound();
        });

        // Re-send the fence shapes to every TAK client now — the web UI's
        // explicit "Send to ATAK" action (the periodic loop also re-emits).
        api.MapPost("/geofences/{id}/broadcast", (string id, GeofenceEvaluatorService svc,
            AuditLog audit, HttpContext ctx) =>
        {
            if (svc.Store.List().All(f => f.Id != id))
            {
                return Results.NotFound();
            }

            svc.Republish();
            audit.Record(Actor(ctx), "geofence.broadcast", id);
            return Results.Ok(new { broadcast = id });
        });

        // --- per-user web zone alerts (opt-in, default off) ---
        api.MapGet("/geofences/notify", (GeofenceEvaluatorService svc, HttpContext ctx) =>
        {
            var user = Actor(ctx);
            return Results.Ok(svc.NotifyStore.List()
                .Where(n => string.Equals(n.Username, user, StringComparison.OrdinalIgnoreCase))
                .Select(n => n.FenceId));
        });

        api.MapPut("/geofences/{id}/notify", (string id, GeofenceEvaluatorService svc, HttpContext ctx) =>
        {
            if (svc.Store.List().All(f => f.Id != id))
            {
                return Results.NotFound();
            }

            var user = Actor(ctx);
            if (!svc.NotifyStore.List().Any(n => n.FenceId == id &&
                    string.Equals(n.Username, user, StringComparison.OrdinalIgnoreCase)))
            {
                svc.NotifyStore.Add(new ZoneNotify { Username = user, FenceId = id });
            }

            return Results.Ok();
        });

        api.MapDelete("/geofences/{id}/notify", (string id, GeofenceEvaluatorService svc, HttpContext ctx) =>
        {
            var user = Actor(ctx);
            svc.NotifyStore.Remove(n => n.FenceId == id &&
                string.Equals(n.Username, user, StringComparison.OrdinalIgnoreCase));
            return Results.Ok();
        });

        // --- event + audit read APIs ---
        // ?q= searches the WHOLE retained ring (newest-first), not just the
        // requested page — the feeds cap at 1000 records, so this is cheap.
        api.MapGet("/events", (int? limit, string? q, EventLog log) =>
            string.IsNullOrWhiteSpace(q)
                ? Results.Ok(log.Recent(limit ?? 200))
                : Results.Ok(log.Recent(int.MaxValue)
                    .Where(e => Matches(q, e.Kind, e.Severity, e.Title, e.Detail, e.Uid))
                    .Take(limit ?? 200).ToList()));
        api.MapGet("/audit", (int? limit, string? q, AuditLog log) =>
            string.IsNullOrWhiteSpace(q)
                ? Results.Ok(log.Recent(limit ?? 200))
                : Results.Ok(log.Recent(int.MaxValue)
                    .Where(a => Matches(q, a.Actor, a.Action, a.Target, a.Detail, a.Ip, a.Client))
                    .Take(limit ?? 200).ToList()));
    }

    private static bool Matches(string needle, params string?[] hay)
    {
        var n = needle.Trim();
        return hay.Any(h => h?.Contains(n, StringComparison.OrdinalIgnoreCase) == true);
    }

    private static List<string> Clean(List<string>? v) =>
        v?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct().ToList() ?? [];

    private static string Actor(HttpContext ctx) =>
        ctx.Items.TryGetValue("username", out var u) && u is string s && !string.IsNullOrWhiteSpace(s) ? s : "admin";
}

internal sealed record GeofenceRequest(
    string? Name, string? Shape,
    double? CenterLat, double? CenterLon, double? RadiusMeters,
    List<double[]>? Vertices,
    string? Trigger, List<string>? WatchGroups, List<string>? AlertGroups, bool? Active);
