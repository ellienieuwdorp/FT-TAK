using FrostTak.Api.Events;
using FrostTak.Api.Import;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Domain.DataPackages;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Admin REST for offline map areas (Admin → Offline Maps): estimate, queue,
/// track, cancel and delete tile downloads; fetch the finished MBTiles (drops
/// straight into ATAK), or publish it as a data package so devices pull it
/// over the normal package sync.
/// </summary>
public static class OfflineMapEndpoints
{
    public static void MapOfflineMapEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/offlinemaps");

        api.MapGet("", (HttpContext ctx, FtTakOptions options, OfflineMapService maps) =>
            !IsAdmin(ctx)
                ? Forbidden()
                : Results.Ok(new
                {
                    maxTiles = OfflineMapService.MaxTilesPerJob,
                    maxDted = ElevationService.MaxTilesPerJob,
                    sources = TileProxyEndpoints.ListSources(options)
                        .Select(s => new { id = s.Id, label = s.Label, maxZoom = s.MaxZoom }),
                    jobs = maps.List(),
                }));

        api.MapPost("/estimate", (CreateOfflineMapRequest req, HttpContext ctx, FtTakOptions options) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var error = Validate(req, options, out _, out _);
            if (error is not null)
            {
                return Results.BadRequest(new { error });
            }

            var (tiles, approxMb) = OfflineMapService.Estimate(
                req.MinZoom, req.MaxZoom, req.MinLat, req.MinLon, req.MaxLat, req.MaxLon);
            return Results.Ok(new { tiles, approxMb, maxTiles = OfflineMapService.MaxTilesPerJob });
        });

        api.MapPost("", async (CreateOfflineMapRequest req, HttpContext ctx, FtTakOptions options,
            OfflineMapService maps, IAdminStore<Domain.Missions.Mission> missions, AuditLog audit,
            CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var error = Validate(req, options, out var sourceLabel, out var contentType);
            if (error is not null)
            {
                return Results.BadRequest(new { error });
            }

            var (tiles, _) = OfflineMapService.Estimate(
                req.MinZoom, req.MaxZoom, req.MinLat, req.MinLon, req.MaxLat, req.MaxLon);
            if (tiles > OfflineMapService.MaxTilesPerJob)
            {
                return Results.BadRequest(new
                {
                    error = $"{tiles:N0} tiles exceeds the {OfflineMapService.MaxTilesPerJob:N0}-tile cap — shrink the area or lower the max zoom",
                });
            }

            // A chosen mission must exist up front, so the operator gets an
            // immediate error rather than a silent no-op when the job finishes.
            var mission = string.IsNullOrWhiteSpace(req.Mission) ? null : req.Mission.Trim();
            if (mission is not null && !(await missions.ListAsync(ct)).Any(m =>
                    string.Equals(m.Name, mission, StringComparison.OrdinalIgnoreCase) || m.Id == mission))
            {
                return Results.BadRequest(new { error = $"mission '{mission}' not found" });
            }

            var job = maps.Enqueue(req.Name.Trim(), req.Source, sourceLabel, contentType,
                req.MinZoom, req.MaxZoom, req.MinLat, req.MinLon, req.MaxLat, req.MaxLon,
                createdBy: Actor(ctx), autoPackage: req.PublishPackage == true, autoMission: mission);
            var dest = mission is not null ? $", → mission {mission}"
                : req.PublishPackage == true ? ", → data package" : "";
            audit.Record(Actor(ctx), "offlinemap.create", job.Name,
                $"{sourceLabel} z{job.MinZoom}-{job.MaxZoom}, {tiles:N0} tiles{dest}");
            return Results.Created($"/api/offlinemaps/{job.Id}", job);
        });

        // Multi-layer composer: one bbox + a tick-list of layers (base tiles,
        // DTED, a 3D-buildings package, image overlays) → one combined ATAK data
        // package, with a content label describing what's inside.
        api.MapPost("/compose/estimate", (ComposeOfflineRequest req, HttpContext ctx, FtTakOptions options) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            if (BadBbox(req))
            {
                return Results.BadRequest(new { error = "bounding box must have minLat < maxLat and minLon < maxLon within WGS84" });
            }

            long tiles = 0;
            double approxMb = 0;
            if (req.Tiles is { } t)
            {
                if (!TileProxyEndpoints.TryResolveSource(t.Source ?? "", options, out _, out _, out var sourceMax))
                {
                    return Results.BadRequest(new { error = "unknown tile source" });
                }

                if (t.MinZoom < 0 || t.MaxZoom > sourceMax || t.MinZoom > t.MaxZoom)
                {
                    return Results.BadRequest(new { error = $"zoom range must be within 0-{sourceMax} and min <= max" });
                }

                (tiles, approxMb) = OfflineMapService.Estimate(
                    t.MinZoom, t.MaxZoom, req.MinLat, req.MinLon, req.MaxLat, req.MaxLon);
            }

            var dtedTiles = req.DtedLevel is not null
                ? ElevationService.Cells(req.MinLat, req.MinLon, req.MaxLat, req.MaxLon).Count
                : 0;
            return Results.Ok(new
            {
                tiles,
                approxMb,
                dtedTiles,
                maxTiles = OfflineMapService.MaxTilesPerJob,
                maxDted = ElevationService.MaxTilesPerJob,
            });
        });

        api.MapPost("/compose", async (ComposeOfflineRequest req, HttpContext ctx, FtTakOptions options,
            OfflineMapService maps, IAdminStore<Domain.Missions.Mission> missions, AuditLog audit,
            CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var ingredients = BuildComposeIngredients(req, options, out var error);
            if (error is not null || ingredients is null)
            {
                return Results.BadRequest(new { error = error ?? "invalid request" });
            }

            var delivery = (req.Delivery ?? "none").Trim().ToLowerInvariant();
            if (delivery is not ("none" or "package" or "mission"))
            {
                return Results.BadRequest(new { error = "delivery must be none, package or mission" });
            }

            var mission = string.IsNullOrWhiteSpace(req.Mission) ? null : req.Mission.Trim();
            if (delivery == "mission")
            {
                if (mission is null)
                {
                    return Results.BadRequest(new { error = "a mission is required for mission delivery" });
                }

                if (!(await missions.ListAsync(ct)).Any(m =>
                        string.Equals(m.Name, mission, StringComparison.OrdinalIgnoreCase) || m.Id == mission))
                {
                    return Results.BadRequest(new { error = $"mission '{mission}' not found" });
                }
            }

            var groups = (req.Groups ?? [])
                .Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).Distinct().ToList();
            var spec = new OfflineComposeSpec(req.Name.Trim(),
                req.MinLat, req.MinLon, req.MaxLat, req.MaxLon, ingredients, groups, delivery, mission);
            var job = maps.EnqueueComposite(spec, Actor(ctx));

            var dest = delivery == "mission" ? $", → mission {mission}"
                : delivery == "package" ? ", → data package" : "";
            audit.Record(Actor(ctx), "offlinemap.compose", job.Name,
                $"{string.Join(" + ", ingredients.Select(i => i.Label))}{dest}");
            return Results.Created($"/api/offlinemaps/{job.Id}", job);
        });

        api.MapPost("/upload", async (
            HttpRequest request, HttpContext ctx, OfflineMapService maps, AuditLog audit, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            // MBTiles run to hundreds of MB — lift Kestrel's default body cap
            // (nginx fronting this already allows 4g on /api/).
            var sizeFeature = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (sizeFeature is { IsReadOnly: false })
            {
                sizeFeature.MaxRequestBodySize = 4L * 1024 * 1024 * 1024;
            }

            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
            {
                return Results.BadRequest(new { error = "attach an .mbtiles file" });
            }

            try
            {
                await using var stream = file.OpenReadStream();
                var name = form["name"].ToString();
                var job = await maps.ImportUploadAsync(stream,
                    string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(file.FileName) : name, ct);
                audit.Record(Actor(ctx), "offlinemap.upload", job.Name, $"{job.TilesTotal:N0} tiles");
                return Results.Created($"/api/offlinemaps/{job.Id}", job);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                return Results.BadRequest(new { error = $"not a readable MBTiles file — {ex.Message}" });
            }
        }).DisableAntiforgery();

        // The two below serve the operator map, so any authenticated principal
        // may call them (the auth middleware already gated the request).
        api.MapGet("/layers", (OfflineMapService maps) =>
            Results.Ok(maps.List().Where(j => j.Status == "done").Select(j => new
            {
                id = j.Id,
                name = j.Name,
                minZoom = j.MinZoom,
                maxZoom = j.MaxZoom,
                bounds = new[] { j.MinLon, j.MinLat, j.MaxLon, j.MaxLat },
                format = j.ContentType == "image/jpeg" ? "jpg" : "png",
                // Elevation (DEM) downloads prime the 3D-terrain cache; they are
                // not viewable raster overlays, so the map skips them as layers.
                dem = j.Source == TileProxyEndpoints.TerrainSource,
            })));

        api.MapGet("/{id}/tiles/{z:int}/{x:int}/{y:int}", async (
            string id, int z, int x, int y, HttpContext ctx, OfflineMapService maps, CancellationToken ct) =>
        {
            var job = maps.Get(id);
            if (job is null || job.Status != "done")
            {
                return Results.NotFound();
            }

            var bytes = await maps.ReadTileAsync(job, z, x, y, ct);
            if (bytes is null)
            {
                return Results.NotFound();
            }

            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.File(bytes, job.ContentType);
        });

        api.MapPost("/{id}/cancel", (string id, HttpContext ctx, OfflineMapService maps, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            if (!maps.Cancel(id))
            {
                return Results.NotFound();
            }

            audit.Record(Actor(ctx), "offlinemap.cancel", id, null);
            return Results.Ok(maps.Get(id));
        });

        api.MapDelete("/{id}", (string id, HttpContext ctx, OfflineMapService maps, AuditLog audit) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var job = maps.Get(id);
            if (job is null || !maps.Delete(id))
            {
                return Results.NotFound();
            }

            audit.Record(Actor(ctx), "offlinemap.delete", job.Name, null);
            return Results.NoContent();
        });

        api.MapGet("/{id}/file", (string id, HttpContext ctx, OfflineMapService maps) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var job = maps.Get(id);
            var path = job is null ? null : maps.FilePath(job);
            if (job is null || job.Status != "done" || !File.Exists(path))
            {
                return Results.NotFound(new { error = "no finished download for this id" });
            }

            var safe = string.Concat(job.Name.Select(c => char.IsLetterOrDigit(c) ? c : '-')).Trim('-');
            return Results.File(path!, "application/octet-stream",
                $"{(safe.Length == 0 ? "offline-map" : safe)}.mbtiles");
        });

        api.MapPost("/{id}/package", async (string id, HttpContext ctx, OfflineMapService maps,
            IAdminStore<DataPackage> packages, AuditLog audit, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var job = maps.Get(id);
            if (job is null || job.Status != "done" || !File.Exists(maps.FilePath(job)))
            {
                return Results.NotFound(new { error = "no finished download for this id" });
            }

            var pkg = await maps.PublishPackageAsync(job, packages, ct);
            audit.Record(Actor(ctx), "offlinemap.package", job.Name, $"data package {pkg.Name}");
            return Results.Ok(new { package = pkg, job = maps.Get(id) });
        });

        // Attach a finished map's data package to an EXISTING mission on the fly,
        // publishing the package first if it was never packaged. Mission sync
        // resolves the hash, so the ADD_CONTENT change + mission-change CoT is all
        // subscribed EUDs need to pull it.
        api.MapPost("/{id}/mission", async (string id, AttachOfflineMapToMissionRequest req,
            HttpContext ctx, OfflineMapService maps, CancellationToken ct) =>
        {
            if (!IsAdmin(ctx))
            {
                return Forbidden();
            }

            var job = maps.Get(id);
            if (job is null || job.Status != "done" || !File.Exists(maps.FilePath(job)))
            {
                return Results.NotFound(new { error = "no finished download for this id" });
            }

            var mission = (req.Mission ?? "").Trim();
            if (mission.Length == 0)
            {
                return Results.BadRequest(new { error = "mission is required" });
            }

            var attached = await maps.AttachToMissionAsync(job, mission, Actor(ctx), ct);
            if (attached is null)
            {
                return Results.NotFound(new { error = $"mission '{mission}' not found" });
            }

            return Results.Ok(new { mission = attached, job = maps.Get(id) });
        });
    }

    private static string? Validate(CreateOfflineMapRequest req, FtTakOptions options,
        out string sourceLabel, out string contentType)
    {
        sourceLabel = req.Source;
        contentType = "image/png";
        if (string.IsNullOrWhiteSpace(req.Name))
        {
            return "name is required";
        }

        if (!TileProxyEndpoints.TryResolveSource(req.Source ?? "", options, out _, out contentType, out var sourceMax))
        {
            return "unknown tile source";
        }

        sourceLabel = TileProxyEndpoints.ListSources(options)
            .FirstOrDefault(s => string.Equals(s.Id, req.Source, StringComparison.OrdinalIgnoreCase)).Label ?? req.Source!;

        if (req.MinZoom < 0 || req.MaxZoom > sourceMax || req.MinZoom > req.MaxZoom)
        {
            return $"zoom range must be within 0-{sourceMax} and min <= max";
        }

        if (req.MinLat is < -85.1 or > 85.1 || req.MaxLat is < -85.1 or > 85.1
            || req.MinLon is < -180 or > 180 || req.MaxLon is < -180 or > 180
            || req.MinLat >= req.MaxLat || req.MinLon >= req.MaxLon)
        {
            return "bounding box must have minLat < maxLat and minLon < maxLon within WGS84";
        }

        return null;
    }

    private static bool BadBbox(ComposeOfflineRequest req) =>
        req.MinLat is < -85.1 or > 85.1 || req.MaxLat is < -85.1 or > 85.1
        || req.MinLon is < -180 or > 180 || req.MaxLon is < -180 or > 180
        || req.MinLat >= req.MaxLat || req.MinLon >= req.MaxLon;

    /// <summary>
    /// Validates a composer request and turns it into the ordered ingredient
    /// list (tiles → DTED → buildings → overlays). Returns null + sets
    /// <paramref name="error"/> on the first problem; at least one layer required.
    /// </summary>
    private static List<OfflineMapIngredient>? BuildComposeIngredients(
        ComposeOfflineRequest req, FtTakOptions options, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(req.Name))
        {
            error = "name is required";
            return null;
        }

        if (BadBbox(req))
        {
            error = "bounding box must have minLat < maxLat and minLon < maxLon within WGS84";
            return null;
        }

        var list = new List<OfflineMapIngredient>();

        if (req.Tiles is { } t)
        {
            if (!TileProxyEndpoints.TryResolveSource(t.Source ?? "", options, out _, out _, out var sourceMax))
            {
                error = "unknown tile source";
                return null;
            }

            if (t.MinZoom < 0 || t.MaxZoom > sourceMax || t.MinZoom > t.MaxZoom)
            {
                error = $"zoom range must be within 0-{sourceMax} and min <= max";
                return null;
            }

            var (tiles, _) = OfflineMapService.Estimate(t.MinZoom, t.MaxZoom, req.MinLat, req.MinLon, req.MaxLat, req.MaxLon);
            if (tiles > OfflineMapService.MaxTilesPerJob)
            {
                error = $"{tiles:N0} tiles exceeds the {OfflineMapService.MaxTilesPerJob:N0}-tile cap — shrink the area or lower the max zoom";
                return null;
            }

            var label = TileProxyEndpoints.ListSources(options)
                .FirstOrDefault(s => string.Equals(s.Id, t.Source, StringComparison.OrdinalIgnoreCase)).Label ?? t.Source;
            list.Add(new OfflineMapIngredient
            {
                Type = "tiles",
                Source = t.Source,
                SourceLabel = label,
                MinZoom = t.MinZoom,
                MaxZoom = t.MaxZoom,
                Label = $"{label} z{t.MinZoom}–{t.MaxZoom}",
            });
        }

        if (req.DtedLevel is { } level)
        {
            if (level is < 0 or > 2)
            {
                error = "DTED level must be 0, 1 or 2";
                return null;
            }

            var cells = ElevationService.Cells(req.MinLat, req.MinLon, req.MaxLat, req.MaxLon).Count;
            if (cells > ElevationService.MaxTilesPerJob)
            {
                error = $"{cells} DTED tiles exceeds the {ElevationService.MaxTilesPerJob}-tile cap — shrink the area";
                return null;
            }

            list.Add(new OfflineMapIngredient { Type = "dted", Level = level, Label = $"DTED{level}" });
        }

        if (!string.IsNullOrWhiteSpace(req.BuildingsPackage))
        {
            var slug = Path.GetFileName(req.BuildingsPackage.Trim());
            var pkg = Path.Combine(options.DataDir, "mapbuilder", "packages", slug + ".mbtiles");
            if (slug.Contains("..") || !File.Exists(pkg))
            {
                error = $"3D-buildings package '{req.BuildingsPackage}' not found";
                return null;
            }

            list.Add(new OfflineMapIngredient { Type = "buildings", Ref = slug, Label = slug });
        }

        if (req.OverlayIds is { Length: > 0 } ids)
        {
            var overlays = ImageOverlayEndpoints.Repository(options).List();
            foreach (var id in ids.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct())
            {
                var ov = overlays.FirstOrDefault(o => o.Id == id);
                if (ov is null)
                {
                    error = $"overlay '{id}' not found";
                    return null;
                }

                list.Add(new OfflineMapIngredient { Type = "overlay", Ref = ov.Id, Label = ov.Name });
            }
        }

        if (list.Count == 0)
        {
            error = "pick at least one layer — base tiles, DTED, 3D buildings, or an overlay";
            return null;
        }

        return list;
    }

    private static bool IsAdmin(HttpContext ctx) =>
        ctx.Items["AuthToken"] is AuthToken token && token.Role == "administrator";

    private static string Actor(HttpContext ctx) => ctx.Items["username"] as string ?? "system";

    private static IResult Forbidden() =>
        Results.Json(new { error = "administrator required" }, statusCode: 403);
}

public sealed record CreateOfflineMapRequest(
    string Name, string Source, int MinZoom, int MaxZoom,
    double MinLat, double MinLon, double MaxLat, double MaxLon,
    bool? PublishPackage = null, string? Mission = null);

public sealed record AttachOfflineMapToMissionRequest(string? Mission);

/// <summary>The multi-layer composer request: one bbox + the layers to bundle.
/// Any layer field left null is simply not included.</summary>
public sealed record ComposeOfflineRequest(
    string Name,
    double MinLat, double MinLon, double MaxLat, double MaxLon,
    ComposeTilesSpec? Tiles = null,
    int? DtedLevel = null,
    string? BuildingsPackage = null,
    string[]? OverlayIds = null,
    string[]? Groups = null,
    string? Delivery = null,
    string? Mission = null);

/// <summary>Base-tiles layer of a composer request: a tile source + zoom range.</summary>
public sealed record ComposeTilesSpec(string Source, int MinZoom, int MaxZoom);
