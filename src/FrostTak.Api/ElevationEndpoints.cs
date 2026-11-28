using FrostTak.Api.Events;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Domain.DataPackages;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Admin REST for elevation data packages (Admin → Elevation): queue a bbox +
/// DTED level, track the download/convert/package job, cancel or remove it.
/// The result is a normal RBAC-scoped data package (see Data Packages).
/// </summary>
public static class ElevationEndpoints
{
    public static void MapElevationEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/elevation");

        api.MapGet("/jobs", (HttpContext ctx, ElevationService elevation) =>
            !IsAdmin(ctx)
                ? Forbidden()
                : Results.Ok(new
                {
                    maxTiles = ElevationService.MaxTilesPerJob,
                    cacheBytes = elevation.CacheBytes(),
                    jobs = elevation.List(),
                }));

        api.MapPost("/package", (CreateElevationPackageRequest req, HttpContext ctx,
            ElevationService elevation, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "name is required" });
            }

            if (req.Level is < 0 or > 2)
            {
                return Results.BadRequest(new { error = "level must be 0, 1 or 2" });
            }

            if (req.South is < -90 or > 90 || req.North is < -90 or > 90
                || req.West is < -180 or > 180 || req.East is < -180 or > 180
                || req.South >= req.North || req.West >= req.East)
            {
                return Results.BadRequest(new
                {
                    error = "bounding box must have south < north and west < east within WGS84",
                });
            }

            var tiles = ElevationService.Cells(req.South, req.West, req.North, req.East).Count;
            if (tiles > ElevationService.MaxTilesPerJob)
            {
                return Results.BadRequest(new
                {
                    error = $"{tiles} 1° tiles exceeds the {ElevationService.MaxTilesPerJob}-tile cap — " +
                            "shrink the area or split it into several packages",
                });
            }

            var groups = (req.Groups ?? [])
                .Where(g => !string.IsNullOrWhiteSpace(g))
                .Select(g => g.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var job = elevation.Enqueue(req.Name.Trim(), req.Level,
                req.South, req.West, req.North, req.East, groups);
            audit.Record(Actor(ctx), "elevation.create", job.Name,
                $"DTED{job.Level}, {tiles} tile(s), groups: {(groups.Count == 0 ? "public" : string.Join(", ", groups))}");
            return Results.Created($"/api/elevation/jobs/{job.Id}", job);
        });

        api.MapPost("/jobs/{id}/cancel", (string id, HttpContext ctx, ElevationService elevation, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            if (!elevation.Cancel(id))
            {
                return Results.NotFound();
            }

            audit.Record(Actor(ctx), "elevation.cancel", id, null);
            return Results.Ok(elevation.Get(id));
        });

        api.MapDelete("/jobs/{id}", (string id, HttpContext ctx, ElevationService elevation, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var job = elevation.Get(id);
            if (job is null || !elevation.Delete(id))
            {
                return Results.NotFound();
            }

            audit.Record(Actor(ctx), "elevation.delete", job.Name, null);
            return Results.NoContent();
        });

        // Delete the data package a finished job produced (record + blob when
        // unshared, same safety as the admin datapackages delete) and clear
        // the job's package reference so the UI stops offering it.
        api.MapDelete("/jobs/{id}/package", async (string id, HttpContext ctx, ElevationService elevation,
            IAdminStore<DataPackage> packages, FtTakOptions options, AuditLog audit, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var job = elevation.Get(id);
            if (job?.PackageId is not { Length: > 0 } packageId)
            {
                return Results.NotFound(new { error = "this job has no package (deleted already?)" });
            }

            var pkg = await packages.GetAsync(packageId, ct);
            if (pkg is not null)
            {
                await packages.DeleteAsync(pkg.Id, ct);

                // Blob is content-addressed and may be shared; hex check keeps a
                // stored hash from ever acting as a path.
                if (pkg.Hash is { Length: 64 } hash && hash.All(Uri.IsHexDigit)
                    && !(await packages.ListAsync(ct)).Any(p => p.Hash == hash))
                {
                    var blob = Path.Combine(options.DataDir, "datapackages", hash.ToLowerInvariant());
                    if (File.Exists(blob))
                    {
                        File.Delete(blob);
                    }
                }
            }

            elevation.ClearPackageRef(id);
            audit.Record(Actor(ctx), "elevation.package.delete", job.Name, pkg?.Name);
            return Results.Ok(elevation.Get(id));
        });

        // Wipe cached GeoTIFF/DTED tiles — refused mid-job (the worker is
        // reading/writing them). Size comes back on GET /jobs as cacheBytes.
        api.MapDelete("/cache", (HttpContext ctx, ElevationService elevation, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            if (elevation.IsBusy())
            {
                return Results.Json(
                    new { error = "a job is queued or running — wait for it before clearing the cache" },
                    statusCode: 409);
            }

            var freed = elevation.ClearCache();
            audit.Record(Actor(ctx), "elevation.cache.clear", $"{freed / 1024 / 1024} MB", null);
            return Results.Ok(new { freedBytes = freed });
        });
    }

    private static bool IsAdmin(HttpContext ctx) =>
        ctx.Items["AuthToken"] is AuthToken token && token.Role == "administrator";

    private static string Actor(HttpContext ctx) => ctx.Items["username"] as string ?? "system";

    private static IResult Forbidden() =>
        Results.Json(new { error = "administrator required" }, statusCode: 403);
}

public sealed record CreateElevationPackageRequest(
    string Name, int Level, double South, double West, double North, double East, List<string>? Groups);
