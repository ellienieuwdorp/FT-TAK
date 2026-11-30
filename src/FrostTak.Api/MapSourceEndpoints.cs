using System.Xml.Linq;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Options;
using FrostTak.Domain.Maps;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// ATAK-compatible map sources. Stores tile sources in ATAK's
/// <c>&lt;customMapSource&gt;</c> form, seeds the web client's default basemaps
/// as sources (so the web and ATAK share them), accepts uploaded source XML,
/// serves the XML an EUD imports, and exposes the URL in MapLibre placeholders
/// for the web map. Bundled into data packages via the package builder.
/// </summary>
public static class MapSourceEndpoints
{
    public static void MapMapSourceEndpoints(this WebApplication app, FtTakOptions options)
    {
        var repo = Repository(options);
        SeedDefaults(repo);

        var api = app.MapGroup("/api");

        api.MapGet("/mapsources", () => Results.Ok(repo.List().OrderByDescending(m => m.BuiltIn).ThenBy(m => m.Name).Select(ToDto)));

        api.MapPost("/mapsources", (MapSourceRequest req, ISystemClock clock) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Url))
            {
                return Results.BadRequest(new { error = "name and url are required" });
            }

            var source = new MapSource
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = req.Name.Trim(),
                Url = ToAtak(req.Url.Trim()),
                MinZoom = req.MinZoom ?? 0,
                MaxZoom = req.MaxZoom ?? 19,
                TileType = string.IsNullOrWhiteSpace(req.TileType) ? "png" : req.TileType!.Trim().ToLowerInvariant(),
                BackgroundColor = string.IsNullOrWhiteSpace(req.BackgroundColor) ? "#000000" : req.BackgroundColor!,
                CreatedAt = clock.UtcNow,
                InstallOnEnrollment = options.Enrollment.DeployNewMapSourcesByDefault,
            };
            repo.Add(source);
            return Results.Ok(ToDto(source));
        });

        // Upload an ATAK customMapSource XML (multipart file or raw body).
        api.MapPost("/mapsources/upload", async (HttpRequest request, ISystemClock clock, CancellationToken ct) =>
        {
            // Collect XML from every uploaded file (multi-select) or the raw body;
            // each document may itself hold several <customMapSource> entries.
            var docs = new List<string>();
            if (request.HasFormContentType)
            {
                foreach (var file in (await request.ReadFormAsync(ct)).Files)
                {
                    using var reader = new StreamReader(file.OpenReadStream());
                    docs.Add(await reader.ReadToEndAsync(ct));
                }
            }
            else
            {
                using var reader = new StreamReader(request.Body);
                docs.Add(await reader.ReadToEndAsync(ct));
            }

            var parsed = docs.SelectMany(ParseMany).ToList();
            if (parsed.Count == 0)
            {
                return Results.BadRequest(new { error = "no valid <customMapSource> (or WMS/WMTS variant) entries found" });
            }

            var existing = repo.List().Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = new List<object>();
            var skipped = 0;
            foreach (var m in parsed)
            {
                if (!existing.Add(m.Name))
                {
                    skipped++; // same-named source already present — don't duplicate
                    continue;
                }

                m.Id = Guid.NewGuid().ToString("N");
                m.CreatedAt = clock.UtcNow;
                m.InstallOnEnrollment = options.Enrollment.DeployNewMapSourcesByDefault;
                repo.Add(m);
                added.Add(ToDto(m));
            }

            return Results.Ok(new { imported = added.Count, skipped, sources = added });
        });

        // Export all CUSTOM (non-built-in) sources as one ATAK-importable XML
        // document — a <customMapSources> collection of <customMapSource> blocks.
        api.MapGet("/mapsources/export", () =>
        {
            var custom = repo.List().Where(m => !m.BuiltIn).ToList();
            var sb = new System.Text.StringBuilder();
            sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<customMapSources>\n");
            foreach (var m in custom)
            {
                sb.Append(BuildElement(m)).Append('\n');
            }

            sb.Append("</customMapSources>\n");
            return Results.Text(sb.ToString(), "application/xml");
        });

        // The ATAK XML an EUD imports (also what gets bundled into a package).
        api.MapGet("/mapsources/{id}/xml", (string id) =>
        {
            var m = repo.List().FirstOrDefault(m => m.Id == id);
            return m is null ? Results.NotFound() : Results.Text(BuildXml(m), "application/xml");
        });

        // Patch a source's enrollment flag (e.g. opt a one-off basemap out of
        // every EUD's enrollment bundle without deleting it).
        api.MapPut("/mapsources/{id}", (string id, UpdateMapSourceRequest req) =>
        {
            var updated = repo.Update(m => m.Id == id, m =>
            {
                if (req.InstallOnEnrollment is { } install)
                {
                    m.InstallOnEnrollment = install;
                }

                return m;
            });
            if (!updated)
            {
                return Results.NotFound();
            }

            return Results.Ok(ToDto(repo.List().First(m => m.Id == id)));
        });

        api.MapDelete("/mapsources/{id}", (string id) =>
        {
            var m = repo.List().FirstOrDefault(m => m.Id == id);
            if (m is { BuiltIn: true })
            {
                return Results.BadRequest(new { error = "built-in sources cannot be deleted" });
            }

            return repo.Remove(m2 => m2.Id == id) ? Results.Ok(new { deleted = id }) : Results.NotFound();
        });
    }

    /// <summary>Shared handle for the package builder (bundle a map source XML).</summary>
    public static JsonFileRepository<MapSource> Repository(FtTakOptions options) =>
        new(Path.Combine(options.DataDir, "mapsources", "mapsources.json"));

    /// <summary>
    /// Scan an uploaded blob for ATAK <c>&lt;customMapSource&gt;</c> documents —
    /// a bare .xml, or a .zip/data package containing them — and register any
    /// new ones (deduped by tile URL). ATAK's "Send to Server" delivers map
    /// sources through the Marti sync store, so this is what makes those sends
    /// appear under Admin → Map Sources. Returns the imported source names.
    /// </summary>
    public static IReadOnlyList<string> ImportFromUpload(FtTakOptions options, string blobPath)
    {
        if (!File.Exists(blobPath))
        {
            return [];
        }

        var docs = new List<string>();
        using (var fs = File.OpenRead(blobPath))
        {
            var magic = new byte[2];
            if (fs.Read(magic, 0, 2) == 2 && magic[0] == (byte)'P' && magic[1] == (byte)'K')
            {
                using var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Read);
                foreach (var entry in zip.Entries)
                {
                    if (!entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                        || entry.Length is 0 or > 1_000_000)
                    {
                        continue;
                    }

                    using var reader = new StreamReader(entry.Open());
                    docs.Add(reader.ReadToEnd());
                }
            }
            else if (fs.Length <= 1_000_000)
            {
                fs.Position = 0;
                using var reader = new StreamReader(fs);
                docs.Add(reader.ReadToEnd());
            }
        }

        var repo = Repository(options);
        var known = new HashSet<string>(repo.List().Select(m => m.Url), StringComparer.OrdinalIgnoreCase);
        var imported = new List<string>();
        var now = DateTimeOffset.UtcNow;
        foreach (var xml in docs)
        {
            var parsed = Parse(xml);
            if (parsed is null || !known.Add(parsed.Url))
            {
                continue;
            }

            parsed.Id = Guid.NewGuid().ToString("N");
            parsed.CreatedAt = now;
            repo.Add(parsed);
            imported.Add(parsed.Name);
        }

        return imported;
    }

    public static string BuildXml(MapSource m) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" + BuildElement(m);

    // The bare <customMapSource> element (no XML declaration) — safe to nest
    // inside a <customMapSources> collection for the export-all document.
    private static string BuildElement(MapSource m) =>
        "<customMapSource>\n" +
        $"  <name>{X(m.Name)}</name>\n" +
        $"  <minZoom>{m.MinZoom}</minZoom>\n" +
        $"  <maxZoom>{m.MaxZoom}</maxZoom>\n" +
        $"  <tileType>{X(m.TileType)}</tileType>\n" +
        "  <tileUpdate>None</tileUpdate>\n" +
        $"  <url>{X(m.Url)}</url>\n" +
        $"  <backgroundColor>{X(m.BackgroundColor)}</backgroundColor>\n" +
        "</customMapSource>";

    private static MapSource? Parse(string xml) => ParseMany(xml).FirstOrDefault();

    /// <summary>
    /// Every <c>&lt;customMapSource&gt;</c>-family element in a document — ATAK
    /// exports can be a single root element (the common case), several siblings,
    /// or a wrapper collection, and the root may also be a WMS/WMTS/multi-layer
    /// variant (<c>customWmsMapSource</c>, …). Matching is case-insensitive and
    /// namespace-agnostic; malformed/incomplete entries are skipped.
    /// </summary>
    /// <summary>Parse every customMapSource in a document (for the importer).</summary>
    public static List<MapSource> ParseManyPublic(string xml) => ParseMany(xml);

    /// <summary>Cheap pre-check: does this text contain an ATAK map-source element of any variant?</summary>
    public static bool LooksLikeMapSourceXml(string text) =>
        System.Text.RegularExpressions.Regex.IsMatch(
            text, @"<\s*(\w+:)?custom\w*MapSource\b",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // customMapSource, customWmsMapSource, customWmtsMapSource,
    // customMultiLayerMapSource — but not the plural <customMapSources> wrapper.
    private static bool IsSourceElement(XElement e) =>
        e.Name.LocalName.StartsWith("custom", StringComparison.OrdinalIgnoreCase)
        && e.Name.LocalName.EndsWith("MapSource", StringComparison.OrdinalIgnoreCase);

    // Case-insensitive, namespace-agnostic child element lookup.
    private static string? Child(XElement e, string name) =>
        e.Elements().FirstOrDefault(c => string.Equals(c.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))?.Value;

    private static List<MapSource> ParseMany(string xml)
    {
        try
        {
            // Tolerate a leading BOM that survived decoding (raw-body uploads).
            var root = XElement.Parse(xml.TrimStart('\uFEFF'));
            var elems = root.DescendantsAndSelf().Where(IsSourceElement).ToList();

            var sources = new List<MapSource>();
            foreach (var e in elems)
            {
                var url = Child(e, "url");
                var name = Child(e, "name");
                if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                sources.Add(new MapSource
                {
                    Name = name.Trim(),
                    Url = url.Trim(),
                    MinZoom = int.TryParse(Child(e, "minZoom"), out var mn) ? mn : 0,
                    MaxZoom = int.TryParse(Child(e, "maxZoom"), out var mx) ? mx : 19,
                    TileType = (Child(e, "tileType") ?? "png").Trim().ToLowerInvariant(),
                    BackgroundColor = string.IsNullOrWhiteSpace(Child(e, "backgroundColor")) ? "#000000" : Child(e, "backgroundColor")!.Trim(),
                });
            }

            return sources;
        }
        catch (System.Xml.XmlException)
        {
            return [];
        }
    }

    private static object ToDto(MapSource m) => new
    {
        id = m.Id,
        name = m.Name,
        url = m.Url,                 // ATAK {$z}/{$x}/{$y}
        webUrl = ToWeb(m.Url),       // MapLibre {z}/{x}/{y}
        minZoom = m.MinZoom,
        maxZoom = m.MaxZoom,
        tileType = m.TileType,
        backgroundColor = m.BackgroundColor,
        builtIn = m.BuiltIn,
        installOnEnrollment = m.InstallOnEnrollment,
        createdAt = m.CreatedAt,
    };

    // {z}/{x}/{y} (web)  ->  {$z}/{$x}/{$y} (ATAK), and back.
    private static string ToAtak(string url) => url
        .Replace("{z}", "{$z}").Replace("{x}", "{$x}").Replace("{y}", "{$y}")
        .Replace("{$$z}", "{$z}").Replace("{$$x}", "{$x}").Replace("{$$y}", "{$y}");

    private static string ToWeb(string url) => url
        .Replace("{$z}", "{z}").Replace("{$x}", "{x}").Replace("{$y}", "{y}");

    // Seed the web client's default basemaps as ATAK sources so both share them.
    private static void SeedDefaults(JsonFileRepository<MapSource> repo)
    {
        if (repo.List().Any(m => m.BuiltIn))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var (name, url, type) in new[]
        {
            ("OpenStreetMap", "https://tile.openstreetmap.org/{$z}/{$x}/{$y}.png", "png"),
            ("ESRI World Imagery", "https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{$z}/{$y}/{$x}", "jpg"),
        })
        {
            repo.Add(new MapSource
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name,
                Url = url,
                MinZoom = 0,
                MaxZoom = 19,
                TileType = type,
                BackgroundColor = "#000000",
                BuiltIn = true,
                CreatedAt = now,
            });
        }
    }

    private static string X(string value) => System.Security.SecurityElement.Escape(value) ?? value;
}

internal sealed record MapSourceRequest(string? Name, string? Url, int? MinZoom, int? MaxZoom, string? TileType, string? BackgroundColor);

internal sealed record UpdateMapSourceRequest(bool? InstallOnEnrollment);
