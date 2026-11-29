using FrostTak.Application.Abstractions;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;

namespace FrostTak.Api.TypedCot;

/// <summary>
/// Operator-facing CasEvac + Alerts API. Reads come from the projection stores
/// (populated by <see cref="TypedCotProjectionService"/>); a web-raised CasEvac
/// is emitted as a real <c>b-r-f-h-c</c> CoT through the normal ingest path, so
/// it fans out to ATAK (opening the native 9-line) and projects back into the
/// store on the round trip.
/// </summary>
public static class TypedCotEndpoints
{
    public static void MapTypedCotEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/casevac", (TypedCotProjectionService projection) =>
            Results.Ok(projection.CasEvac.List().OrderByDescending(c => c.ReceivedAt)));

        api.MapGet("/casevac/{uid}", (string uid, TypedCotProjectionService projection) =>
        {
            var c = projection.CasEvac.List().FirstOrDefault(c => c.Uid == uid);
            return c is null ? Results.NotFound() : Results.Ok(c);
        });

        // Raise a CasEvac from the web: fields is the 9-line attribute map.
        api.MapPost("/casevac", async (
            CasEvacRequest req, ISystemClock clock,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Title))
            {
                return Results.BadRequest(new { error = "title is required" });
            }

            if (req.Lat is < -90 or > 90 || req.Lon is < -180 or > 180)
            {
                return Results.BadRequest(new { error = "lat/lon out of range" });
            }

            var uid = $"FT-TAK-CASEVAC-{Guid.NewGuid():N}";
            var xml = CotFactory.BuildCasEvac(
                uid, req.Title.Trim(), req.Lat, req.Lon,
                req.Fields ?? new Dictionary<string, string>(), req.SenderUid, clock.UtcNow);
            var result = await ingest.HandleAsync(new IngestCotCommand(xml, "web:casevac"), ct);
            return result.Accepted
                ? Results.Ok(new { uid })
                : Results.BadRequest(new { error = result.Reason });
        });

        api.MapDelete("/casevac/{uid}", async (
            string uid, ISystemClock clock, Application.Ports.ICotStore store,
            ICommandHandler<IngestCotCommand, IngestResult> ingest,
            TypedCotProjectionService projection, CancellationToken ct) =>
        {
            // Resolve callsign/type BEFORE the journal forgets the uid below —
            // the EVENTS feed needs it and can't safely look it up afterward.
            var deleted = await store.GetLatestByUidAsync(uid, ct);
            await ingest.HandleAsync(
                new IngestCotCommand(CotFactory.BuildDelete(uid, clock.UtcNow, deleted?.Callsign, deleted?.Type), "web:casevac"), ct);
            await store.DeleteByUidAsync(uid, ct);
            projection.CasEvac.Remove(c => c.Uid == uid);
            return Results.Ok(new { deleted = uid });
        });

        // Alerts: active first, then recently-cleared.
        api.MapGet("/alerts", (bool? activeOnly, TypedCotProjectionService projection) =>
        {
            var all = projection.Alerts.List();
            var data = (activeOnly == true ? all.Where(a => a.Active) : all)
                .OrderByDescending(a => a.Active)
                .ThenByDescending(a => a.Time);
            return Results.Ok(data);
        });

        // Cancel an alert from the web (emits b-a-o-can referencing the uid).
        api.MapPost("/alerts/{uid}/cancel", async (
            string uid, ISystemClock clock,
            ICommandHandler<IngestCotCommand, IngestResult> ingest,
            TypedCotProjectionService projection, CancellationToken ct) =>
        {
            var existing = projection.Alerts.List().FirstOrDefault(a => a.Uid == uid);
            var now = clock.UtcNow;
            var t = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
            var s = now.AddMinutes(10).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
            var lat = existing?.Lat ?? 0;
            var lon = existing?.Lon ?? 0;
            var xml = $"<event version=\"2.0\" uid=\"{System.Security.SecurityElement.Escape(uid)}\" type=\"b-a-o-can\" " +
                      $"how=\"h-g-i-g-o\" time=\"{t}\" start=\"{t}\" stale=\"{s}\">" +
                      $"<point lat=\"{lat}\" lon=\"{lon}\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/><detail/></event>";
            var result = await ingest.HandleAsync(new IngestCotCommand(xml, "web:alert"), ct);
            return result.Accepted ? Results.Ok(new { cancelled = uid }) : Results.BadRequest(new { error = result.Reason });
        });
    }
}

internal sealed record CasEvacRequest(string? Title, double Lat, double Lon, string? SenderUid, Dictionary<string, string>? Fields);
