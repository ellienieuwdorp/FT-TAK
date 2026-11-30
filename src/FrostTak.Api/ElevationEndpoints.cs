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

        api.MapGet("/jobs", async (HttpContext ctx, ElevationService elevation,
            IAdminStore<DataPackage> packages, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            // Lazily reconcile stale package refs: a package deleted through
            // the generic datapackages route leaves jobs pointing at nothing —
            // clear those so the UI (view/delete-package actions) stays
            // truthful without a client-side join.
            var jobs = elevation.List();
            if (jobs.Any(j => j.PackageId is { Length: > 0 }))
            {
                var existing = (await packages.ListAsync(ct)).Select(p => p.Id).ToHashSet();
                var stale = jobs.Where(j => j.PackageId is { Length: > 0 } && !existing.Contains(j.PackageId)).ToList();
                if (stale.Count > 0)
                {
                    foreach (var j in stale)
                    {
                        elevation.ClearPackageRef(j.Id);
                    }

                    jobs = elevation.List();
                }
            }

            return Results.Ok(new
            {
                maxTiles = ElevationService.MaxTilesPerJob,
                cacheBytes = elevation.CacheBytes(),
                jobs,
            });
        });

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

        // Publish a finished job's cached DTED data as a data package — the build
        // no longer auto-publishes; "Add to data package" does it on demand (the
        // same build-then-publish pattern as Map Studio / offline-map packages).
        api.MapPost("/jobs/{id}/package", async (string id, HttpContext ctx, ElevationService elevation,
            AuditLog audit, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var pkg = await elevation.PublishAsync(id, ct);
            if (pkg is null)
            {
                return Results.BadRequest(new { error = "job not found, not finished, or has no DTED data to package" });
            }

            audit.Record(Actor(ctx), "elevation.package", elevation.Get(id)?.Name ?? id, pkg.Name);
            return Results.Ok(new { package = pkg, job = elevation.Get(id) });
        });

        // Fold a finished job's DTED into an EXISTING data package (picked in the
        // UI) instead of minting a new one — re-hashes the target and repoints it.
        api.MapPost("/jobs/{id}/package/into", async (string id, MergeElevationRequest req, HttpContext ctx,
            ElevationService elevation, AuditLog audit, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            if (string.IsNullOrWhiteSpace(req.PackageId))
            {
                return Results.BadRequest(new { error = "packageId is required" });
            }

            var pkg = await elevation.AddToPackageAsync(id, req.PackageId.Trim(), ct);
            if (pkg is null)
            {
                return Results.BadRequest(new
                {
                    error = "job not found/finished, target package missing, or no DTED data to add",
                });
            }

            audit.Record(Actor(ctx), "elevation.package.merge", elevation.Get(id)?.Name ?? id, pkg.Name);
            return Results.Ok(new { package = pkg, job = elevation.Get(id) });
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

        // Attach a finished job's package to an EXISTING mission as content.
        // No blob copy: mission sync (/Marti/sync/content) already resolves
        // data-package hashes, so recording the ADD_CONTENT change + pushing
        // the mission-change CoT is all subscribed devices need to pull it.
        api.MapPost("/jobs/{id}/mission", async (string id, AttachElevationToMissionRequest req,
            HttpContext ctx, ElevationService elevation, IAdminStore<DataPackage> packages,
            IAdminStore<Domain.Missions.Mission> missions, MissionDataService missionData,
            Application.Abstractions.ISystemClock clock, Application.Messaging.ICotBroker broker,
            Application.Ports.ICotStore cotStore, AuditLog audit, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var job = elevation.Get(id);
            if (job is null || job.Status != "done" || job.PackageId is not { Length: > 0 } packageId)
            {
                return Results.NotFound(new { error = "no finished package for this job" });
            }

            var pkg = await packages.GetAsync(packageId, ct);
            if (pkg?.Hash is not { Length: > 0 } hash)
            {
                elevation.ClearPackageRef(id); // stale ref — heal and report
                return Results.NotFound(new { error = "the package no longer exists" });
            }

            var wanted = (req.Mission ?? "").Trim();
            if (wanted.Length == 0)
            {
                return Results.BadRequest(new { error = "mission is required" });
            }

            var mission = (await missions.ListAsync(ct)).FirstOrDefault(m =>
                string.Equals(m.Name, wanted, StringComparison.OrdinalIgnoreCase) || m.Id == wanted);
            if (mission is null)
            {
                return Results.NotFound(new { error = $"mission '{wanted}' not found" });
            }

            missionData.RecordChange(new MissionChangeEntry(
                "ADD_CONTENT", mission.Name, mission.Id, clock.UtcNow, Actor(ctx), null, hash));
            await MissionChangeBroadcaster.PushAsync(
                broker, cotStore, clock, mission, "ADD_CONTENT", hash, Actor(ctx), ct);

            audit.Record(Actor(ctx), "elevation.mission.attach", job.Name,
                $"package {pkg.Name} → mission {mission.Name}");
            return Results.Ok(new { mission = mission.Name, package = pkg.Name });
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

public sealed record AttachElevationToMissionRequest(string? Mission);

public sealed record MergeElevationRequest(string? PackageId);
