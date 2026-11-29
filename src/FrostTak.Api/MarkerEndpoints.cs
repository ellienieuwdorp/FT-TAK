using FrostTak.Application.Abstractions;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;

namespace FrostTak.Api;

/// <summary>
/// Click-to-place markers from the web map. A placed marker is a normal CoT atom
/// pushed through ingest (persisted + fanned out, so ATAK/iTAK display it);
/// deletion broadcasts the standard <c>t-x-d-d</c> force-delete tasking that TAK
/// clients honour by removing the UID from their maps.
/// </summary>
public static class MarkerEndpoints
{
    // Affiliations the web UI may place; anything else is rejected.
    private static readonly HashSet<string> AllowedTypes =
        ["a-u-G", "a-f-G", "a-n-G", "a-h-G"];

    public static void MapMarkerEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapPost("/markers", async (
            MarkerCreateRequest req, ISystemClock clock,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            if (req.Lat is < -90 or > 90 || req.Lon is < -180 or > 180)
            {
                return Results.BadRequest(new { error = "lat/lon out of range" });
            }

            var type = string.IsNullOrWhiteSpace(req.Type) ? "a-u-G" : req.Type.Trim();
            if (!AllowedTypes.Contains(type))
            {
                return Results.BadRequest(new { error = $"type must be one of: {string.Join(", ", AllowedTypes)}" });
            }

            var uid = $"FT-TAK-MARKER-{Guid.NewGuid():N}";
            var name = string.IsNullOrWhiteSpace(req.Name) ? "Marker" : req.Name.Trim();
            var xml = CotFactory.BuildMarker(uid, type, name, req.Lat, req.Lon, clock.UtcNow);
            var result = await ingest.HandleAsync(new IngestCotCommand(xml, "web:marker"), ct);
            return result.Accepted
                ? Results.Ok(new { uid })
                : Results.BadRequest(new { error = result.Reason });
        });

        // Edit a marker in place: merge the changed fields into a re-issued
        // event with the SAME uid — newest-wins everywhere (web + devices).
        api.MapPut("/markers/{uid}", async (
            string uid, MarkerEditRequest req, ISystemClock clock, Application.Ports.ICotStore store,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            var latest = await store.GetLatestByUidAsync(uid, ct);
            if (latest is null)
            {
                return Results.NotFound(new { error = "no stored event for uid" });
            }

            var type = string.IsNullOrWhiteSpace(req.Type) ? latest.Type : req.Type.Trim();
            if (!AllowedTypes.Contains(type) && type != latest.Type)
            {
                return Results.BadRequest(new { error = $"type must be one of: {string.Join(", ", AllowedTypes)}" });
            }

            var lat = req.Lat ?? latest.Point.Lat;
            var lon = req.Lon ?? latest.Point.Lon;
            if (lat is < -90 or > 90 || lon is < -180 or > 180)
            {
                return Results.BadRequest(new { error = "lat/lon out of range" });
            }

            var name = string.IsNullOrWhiteSpace(req.Name) ? (latest.Callsign ?? "Marker") : req.Name.Trim();
            var xml = CotFactory.BuildMarker(uid, type, name, lat, lon, clock.UtcNow);
            var result = await ingest.HandleAsync(new IngestCotCommand(xml, "web:marker"), ct);
            return result.Accepted
                ? Results.Ok(new { uid })
                : Results.BadRequest(new { error = result.Reason });
        });

        // Draw a shared shape: an ATAK drawing polygon/polyline (u-d-f), circle
        // (u-d-c-c), rectangle (u-d-r, exactly 4 corners) or ellipse (u-d-c-e,
        // majorMeters/minorMeters are SEMI-axes like the circle radius; the CoT
        // carries full axis lengths per ATAK's schema), pushed through ingest
        // like a marker so every TAK client and the web map receive it.
        // Deletion reuses DELETE /markers.
        api.MapPost("/shapes", async (
            ShapeCreateRequest req, ISystemClock clock,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            var kind = (req.Kind ?? "").Trim().ToLowerInvariant();
            var name = string.IsNullOrWhiteSpace(req.Name) ? "Shape" : req.Name.Trim();
            var uid = $"FT-TAK-SHAPE-{Guid.NewGuid():N}";
            var stroke = ParseArgb(req.StrokeColor, 0xFF, unchecked((int)0xFF00928F));
            var fill = ParseArgb(req.FillColor ?? req.StrokeColor, 0x40, unchecked(0x4000928F));

            string xml;
            switch (kind)
            {
                case "circle":
                {
                    if (req.Lat is not { } lat || lat is < -90 or > 90
                        || req.Lon is not { } lon || lon is < -180 or > 180)
                    {
                        return Results.BadRequest(new { error = "a circle needs a centre lat/lon" });
                    }

                    if (req.RadiusMeters is not { } radius || radius is < 1 or > 2_000_000)
                    {
                        return Results.BadRequest(new { error = "radiusMeters must be between 1 and 2000000" });
                    }

                    xml = CotFactory.BuildCircle(uid, name, lat, lon, radius, stroke, fill, clock.UtcNow);
                    break;
                }

                case "polygon" or "line":
                {
                    var points = (req.Points ?? [])
                        .Where(p => p.Lat is >= -90 and <= 90 && p.Lon is >= -180 and <= 180)
                        .Select(p => (p.Lat, p.Lon))
                        .ToList();
                    var minimum = kind == "polygon" ? 3 : 2;
                    if (points.Count < minimum)
                    {
                        return Results.BadRequest(new { error = $"a {kind} needs at least {minimum} points" });
                    }

                    xml = CotFactory.BuildShape(uid, name, points, closed: kind == "polygon", stroke, fill, clock.UtcNow);
                    break;
                }

                case "rectangle":
                {
                    var corners = (req.Points ?? [])
                        .Where(p => p.Lat is >= -90 and <= 90 && p.Lon is >= -180 and <= 180)
                        .Select(p => (p.Lat, p.Lon))
                        .ToList();
                    if (corners.Count != 4)
                    {
                        return Results.BadRequest(new { error = "a rectangle needs exactly 4 corner points" });
                    }

                    xml = CotFactory.BuildRectangle(uid, name, corners, stroke, fill, clock.UtcNow);
                    break;
                }

                case "ellipse":
                {
                    if (req.Lat is not { } lat || lat is < -90 or > 90
                        || req.Lon is not { } lon || lon is < -180 or > 180)
                    {
                        return Results.BadRequest(new { error = "an ellipse needs a centre lat/lon" });
                    }

                    if (req.MajorMeters is not { } major || major is < 1 or > 2_000_000
                        || req.MinorMeters is not { } minor || minor is < 1 or > 2_000_000)
                    {
                        return Results.BadRequest(new { error = "majorMeters/minorMeters (semi-axes) must be between 1 and 2000000" });
                    }

                    // Request semi-axes → CoT full axis lengths (ATAK's u-d-c-e schema).
                    xml = CotFactory.BuildEllipse(
                        uid, name, lat, lon, major * 2, minor * 2, req.AngleDegrees ?? 0, stroke, fill, clock.UtcNow);
                    break;
                }

                default:
                    return Results.BadRequest(new { error = "kind must be polygon, line, circle, rectangle or ellipse" });
            }

            var result = await ingest.HandleAsync(new IngestCotCommand(xml, "web:shape"), ct);
            return result.Accepted
                ? Results.Ok(new { uid })
                : Results.BadRequest(new { error = result.Reason });
        });

        api.MapDelete("/markers/{uid}", async (
            string uid, ISystemClock clock, Application.Ports.ICotStore store,
            ICommandHandler<IngestCotCommand, IngestResult> ingest, CancellationToken ct) =>
        {
            // Resolve callsign/type BEFORE the journal forgets the uid below —
            // the EVENTS feed needs it and can't safely look it up afterward.
            var deleted = await store.GetLatestByUidAsync(uid, ct);
            var xml = CotFactory.BuildDelete(uid, clock.UtcNow, deleted?.Callsign, deleted?.Type);
            var result = await ingest.HandleAsync(new IngestCotCommand(xml, "web:marker"), ct);
            if (!result.Accepted)
            {
                return Results.BadRequest(new { error = result.Reason });
            }

            // The t-x-d-d removes it from devices; the journal must forget it
            // too, or the next poll resurrects the marker on the web map.
            await store.DeleteByUidAsync(uid, ct);
            return Results.Ok(new { deleted = uid });
        });
    }

    /// <summary>
    /// <c>#RRGGBB</c> or <c>#AARRGGBB</c> → Android signed ARGB int (what ATAK
    /// stores in strokeColor/fillColor); 6-digit values get <paramref name="alpha"/>.
    /// </summary>
    private static int ParseArgb(string? hex, byte alpha, int fallback)
    {
        var value = (hex ?? "").TrimStart('#').Trim();
        if (value.Length == 6 && uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
        {
            return unchecked((int)(((uint)alpha << 24) | rgb));
        }

        if (value.Length == 8 && uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out var argb))
        {
            return unchecked((int)argb);
        }

        return fallback;
    }
}

internal sealed record MarkerCreateRequest(double Lat, double Lon, string? Type, string? Name);

internal sealed record MarkerEditRequest(double? Lat, double? Lon, string? Type, string? Name);

internal sealed record ShapePoint(double Lat, double Lon);

internal sealed record ShapeCreateRequest(
    string? Kind, string? Name, List<ShapePoint>? Points,
    double? Lat, double? Lon, double? RadiusMeters,
    string? StrokeColor, string? FillColor,
    double? MajorMeters = null, double? MinorMeters = null, double? AngleDegrees = null);
