using FrostTak.Application.Options;
using FrostTak.Infrastructure.Persistence;
using Microsoft.AspNetCore.StaticFiles;

namespace FrostTak.Api.Import;

/// <summary>
/// A georeferenced image overlay (imported from a KMZ GroundOverlay) draped on
/// the web map: bounds + optional rotation, with per-overlay opacity and an
/// enabled toggle shared by every operator (server-side, unlike the per-browser
/// raster-overlay prefs).
/// </summary>
public sealed class ImageOverlay
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string ImageFile { get; set; } = ""; // file name under {DataDir}/overlays
    public double North { get; set; }
    public double South { get; set; }
    public double East { get; set; }
    public double West { get; set; }
    public double RotationDeg { get; set; } // KML LatLonBox rotation, CCW

    /// <summary>
    /// Explicit image corners as [lat,lon], order TL·TR·BR·BL — present when
    /// the source KML used <c>gx:LatLonQuad</c> (ATAK GRG exports). Renderers
    /// prefer this over the box+rotation fields when set.
    /// </summary>
    public List<double[]>? Quad { get; set; }

    /// <summary>
    /// Where the overlay came from — the data package / KMZ name it was
    /// imported out of (e.g. "DE26-DP"). Null for rows predating the field
    /// (JSON self-heals) or with no known source. Lets the roster show the
    /// overlay next to its mission/package.
    /// </summary>
    public string? Origin { get; set; }

    public int OpacityPct { get; set; } = 70;
    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// CRUD + image serving for imported image overlays. The importer's "Map
/// overlay" action adds rows via <see cref="Repository"/>.
/// </summary>
public static class ImageOverlayEndpoints
{
    public static string ImageDir(FtTakOptions options) => Path.Combine(options.DataDir, "overlays");

    public static JsonFileRepository<ImageOverlay> Repository(FtTakOptions options) =>
        new(Path.Combine(ImageDir(options), "overlays.json"));

    public static void MapImageOverlayEndpoints(this WebApplication app, FtTakOptions options)
    {
        var api = app.MapGroup("/api");
        var mime = new FileExtensionContentTypeProvider();

        api.MapGet("/overlays", () => Results.Ok(Repository(options).List().OrderBy(o => o.Name)));

        api.MapGet("/overlays/{id}/image", (string id) =>
        {
            var o = Repository(options).List().FirstOrDefault(x => x.Id == id);
            // Id-keyed lookup only — the stored file name is server-generated,
            // but keep a traversal guard in case a row was ever hand-edited.
            if (o is null || o.ImageFile.Contains("..") || o.ImageFile.Contains('/') || o.ImageFile.Contains('\\'))
            {
                return Results.NotFound();
            }

            var path = Path.Combine(ImageDir(options), o.ImageFile);
            if (!File.Exists(path))
            {
                return Results.NotFound();
            }

            mime.TryGetContentType(o.ImageFile, out var type);
            return Results.File(path, type ?? "application/octet-stream");
        });

        // Warped XYZ tiles of the overlay so MapLibre drapes it on the DEM in
        // 3D/3D+ (an `image` source stays a flat sea-level plane). Rendered once
        // then cached under {DataDir}/tiles/overlay-{id}/; fetched by the map with
        // the bearer via transformRequest, like /overlays/{id}/image.
        api.MapGet("/overlays/{id}/tiles/{z:int}/{x:int}/{y:int}.png", (
            string id, int z, int x, int y, HttpContext ctx) =>
        {
            var o = Repository(options).List().FirstOrDefault(v => v.Id == id);
            if (o is null || z is < 0 or > 24
                || o.ImageFile.Contains("..") || o.ImageFile.Contains('/') || o.ImageFile.Contains('\\'))
            {
                return Results.NotFound();
            }

            var cacheFile = Path.Combine(options.DataDir, "tiles", $"overlay-{id}", z.ToString(), $"{x}_{y}.png");
            byte[]? png = null;
            try
            {
                if (File.Exists(cacheFile))
                {
                    png = File.ReadAllBytes(cacheFile);
                }
            }
            catch (IOException)
            {
                // racing writer — fall through and re-render
            }

            if (png is null)
            {
                var imgPath = Path.Combine(ImageDir(options), o.ImageFile);
                if (!File.Exists(imgPath))
                {
                    return Results.NotFound();
                }

                png = OverlayTiler.RenderTile(o, imgPath, z, x, y);
                if (png is null)
                {
                    return Results.NotFound(); // tile is outside the overlay
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
                    var tmp = cacheFile + ".tmp" + Guid.NewGuid().ToString("N")[..8];
                    File.WriteAllBytes(tmp, png);
                    File.Move(tmp, cacheFile, overwrite: true);
                }
                catch (IOException)
                {
                    // best-effort cache
                }
            }

            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.File(png, "image/png");
        });

        api.MapPut("/overlays/{id}", (string id, ImageOverlayPatch patch) =>
        {
            var found = Repository(options).Update(x => x.Id == id, o =>
            {
                if (!string.IsNullOrWhiteSpace(patch.Name)) { o.Name = patch.Name.Trim(); }
                if (patch.OpacityPct is { } p) { o.OpacityPct = Math.Clamp(p, 0, 100); }
                if (patch.Enabled is { } e) { o.Enabled = e; }
                return o;
            });
            return found ? Results.Ok() : Results.NotFound();
        });

        api.MapDelete("/overlays/{id}", (string id) =>
        {
            var repo = Repository(options);
            var o = repo.List().FirstOrDefault(x => x.Id == id);
            if (o is null)
            {
                return Results.NotFound();
            }

            repo.Remove(x => x.Id == id);
            try { File.Delete(Path.Combine(ImageDir(options), o.ImageFile)); } catch { /* best effort */ }
            return Results.Ok(new { deleted = id });
        });
    }
}

internal sealed record ImageOverlayPatch(string? Name, int? OpacityPct, bool? Enabled);
