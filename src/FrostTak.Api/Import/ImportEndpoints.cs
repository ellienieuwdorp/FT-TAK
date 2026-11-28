using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Options;
using FrostTak.Infrastructure.Persistence;
using Microsoft.AspNetCore.StaticFiles;

namespace FrostTak.Api.Import;

/// <summary>
/// Universal importer: inspect uploaded files (single file, multi-select, or a
/// whole folder) into typed items — walking zips/data packages recursively and
/// decoding TAK <c>MissionPackageManifest</c> declarations — then apply a
/// per-item routing plan (live board · a mission · map sources · attach as
/// content · skip). KML/KMZ geometry is converted to CoT so it renders and
/// missions it like anything else. Staged under {DataDir}/imports/{id} between
/// the two calls so apply re-reads exactly what inspect classified.
/// </summary>
public static class ImportEndpoints
{
    public static void MapImportEndpoints(this WebApplication app, FtTakOptions options)
    {
        var api = app.MapGroup("/api");
        var root = Path.Combine(options.DataDir, "imports");

        // ---- inspect: classify uploaded file(s) into routable items ----
        api.MapPost("/import/inspect", async (HttpRequest request, ISystemClock clock, CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
            {
                return Results.BadRequest(new { error = "multipart file upload required" });
            }

            var files = (await request.ReadFormAsync(ct)).Files;
            if (files.Count == 0)
            {
                return Results.BadRequest(new { error = "a file is required" });
            }

            var importId = Guid.NewGuid().ToString("N");
            var dir = Path.Combine(root, importId);
            Directory.CreateDirectory(dir);

            // Folder uploads arrive as many files (FileName carries the relative
            // path); classify each under a per-file id prefix so ids stay unique.
            var items = new List<object>();
            for (var i = 0; i < files.Count; i++)
            {
                await using var ms = new MemoryStream();
                await files[i].CopyToAsync(ms, ct);
                Classify(files[i].FileName, ms.ToArray(), clock, dir, files.Count > 1 ? $"f{i}." : "", items);
            }

            if (items.Count == 0)
            {
                try { Directory.Delete(dir, true); } catch { /* best effort */ }
                return Results.BadRequest(new { error = "nothing importable found (expected KMZ/KML, CoT, customMapSource, a data package zip, or a folder)" });
            }

            var label = files.Count == 1 ? files[0].FileName : $"{files.Count} files";
            return Results.Ok(new { importId, file = label, items });
        });

        // ---- apply: execute the routing plan ----
        api.MapPost("/import/apply", async (
            ImportApplyRequest req,
            ICommandHandler<IngestCotCommand, IngestResult> ingest,
            MissionDataService missionData,
            IAdminStore<Domain.Missions.Mission> missions,
            IAdminStore<Domain.Access.Group> groups,
            ISystemClock clock,
            Application.Messaging.ICotBroker broker,
            Application.Ports.ICotStore cotStore,
            OfflineMapService offlineMaps,
            CancellationToken ct) =>
        {
            var dir = Path.Combine(root, req.ImportId ?? "");
            if (string.IsNullOrWhiteSpace(req.ImportId) || !Directory.Exists(dir))
            {
                return Results.NotFound(new { error = "import session not found (inspect first)" });
            }

            var mapRepo = MapSourceEndpoints.Repository(options);
            var mapSourceNames = mapRepo.List().Select(m => m.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var missionList = (await missions.ListAsync(ct)).ToList();
            // "Attach as content" lands in the Marti sync store (same blobs ATAK's
            // package/file transfer uses) — content-addressed by SHA-256.
            var contentRepo = new JsonFileRepository<SyncContentEntry>(Path.Combine(options.DataDir, "missions", "content.json"));
            var contentDir = Path.Combine(options.DataDir, "missions", "content");
            var mimeProvider = new FileExtensionContentTypeProvider();
            var result = new List<object>();

            foreach (var plan in req.Items ?? [])
            {
                // Ids are server-generated tokens — never path-like.
                if (plan.Id is null || plan.Id.Contains('/') || plan.Id.Contains('\\') || plan.Id.Contains(".."))
                {
                    continue;
                }

                var staged = Path.Combine(dir, plan.Id);
                if (plan.Action is null or "ignore" || !File.Exists(staged))
                {
                    continue;
                }

                if (plan.Action == "content")
                {
                    var bytes = await File.ReadAllBytesAsync(staged, ct);
                    var fileName = File.Exists(staged + ".name")
                        ? Path.GetFileName((await File.ReadAllTextAsync(staged + ".name", ct)).Trim())
                        : plan.Id;
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        fileName = plan.Id;
                    }

                    var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
                    Directory.CreateDirectory(contentDir);
                    var final = Path.Combine(contentDir, hash);
                    if (!File.Exists(final))
                    {
                        await File.WriteAllBytesAsync(final, bytes, ct);
                    }

                    if (!contentRepo.List().Any(c => c.Hash == hash))
                    {
                        mimeProvider.TryGetContentType(fileName, out var mime);
                        contentRepo.Add(new SyncContentEntry(
                            hash, Guid.NewGuid().ToString(), fileName, mime ?? "application/octet-stream",
                            bytes.LongLength, ["import"], null, "import", clock.UtcNow));
                    }

                    result.Add(new { plan.Id, action = "content", added = 1, name = fileName, hash });
                    continue;
                }

                if (plan.Action == "offlinemap")
                {
                    // Register the staged MBTiles as a server offline map —
                    // same path as Admin → Offline Maps upload.
                    var mapName = File.Exists(staged + ".name")
                        ? Path.GetFileNameWithoutExtension((await File.ReadAllTextAsync(staged + ".name", ct)).Trim())
                        : plan.Id;
                    try
                    {
                        await using var fs = File.OpenRead(staged);
                        var job = await offlineMaps.ImportUploadAsync(fs, mapName, ct);
                        result.Add(new { plan.Id, action = "offlinemap", added = 1, mapId = job.Id, name = job.Name });
                    }
                    catch (Exception ex)
                    {
                        result.Add(new { plan.Id, action = plan.Action, error = $"offline-map import failed: {ex.Message}" });
                    }

                    continue;
                }

                if (plan.Action == "overlay")
                {
                    // Install a staged GroundOverlay image as a shared map overlay.
                    var metaPath = staged + ".meta";
                    if (!File.Exists(metaPath))
                    {
                        result.Add(new { plan.Id, action = plan.Action, error = "overlay metadata missing" });
                        continue;
                    }

                    using var meta = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(metaPath, ct));
                    var r = meta.RootElement;
                    var overlayId = Guid.NewGuid().ToString("N");
                    var ext = Path.GetExtension(r.GetProperty("file").GetString() ?? "") is { Length: > 0 } e ? e : ".png";
                    var imageFile = overlayId + ext.ToLowerInvariant();
                    Directory.CreateDirectory(ImageOverlayEndpoints.ImageDir(options));
                    File.Copy(staged, Path.Combine(ImageOverlayEndpoints.ImageDir(options), imageFile), overwrite: true);
                    ImageOverlayEndpoints.Repository(options).Add(new ImageOverlay
                    {
                        Id = overlayId,
                        Name = r.GetProperty("name").GetString() ?? "Image overlay",
                        ImageFile = imageFile,
                        North = r.GetProperty("north").GetDouble(),
                        South = r.GetProperty("south").GetDouble(),
                        East = r.GetProperty("east").GetDouble(),
                        West = r.GetProperty("west").GetDouble(),
                        RotationDeg = r.TryGetProperty("rotation", out var rot) ? rot.GetDouble() : 0,
                        Quad = r.TryGetProperty("quad", out var q) && q.ValueKind == System.Text.Json.JsonValueKind.Array
                            ? q.EnumerateArray()
                                .Select(c => c.EnumerateArray().Select(v => v.GetDouble()).ToArray())
                                .ToList()
                            : null,
                        Origin = r.TryGetProperty("source", out var src) ? src.GetString() : null,
                        CreatedAt = clock.UtcNow,
                    });
                    result.Add(new { plan.Id, action = "overlay", added = 1, overlayId });
                    continue;
                }

                var content = await File.ReadAllTextAsync(staged, ct);

                if (plan.Action == "mapsource")
                {
                    var added = 0;
                    foreach (var src in MapSourceEndpoints.ParseManyPublic(content))
                    {
                        if (!mapSourceNames.Add(src.Name))
                        {
                            continue;
                        }

                        src.Id = Guid.NewGuid().ToString("N");
                        src.CreatedAt = clock.UtcNow;
                        mapRepo.Add(src);
                        added++;
                    }

                    result.Add(new { plan.Id, action = "mapsource", added });
                    continue;
                }

                // board | mission:<name> — ingest each staged CoT event. A mission
                // name that doesn't exist yet is created on the fly (the importer's
                // "New mission…" flow), once, then reused for subsequent items.
                Domain.Missions.Mission? mission = null;
                if (plan.Action.StartsWith("mission:", StringComparison.Ordinal))
                {
                    var missionName = plan.Action["mission:".Length..].Trim();
                    if (missionName.Length == 0)
                    {
                        result.Add(new { plan.Id, action = plan.Action, error = "mission name required" });
                        continue;
                    }

                    mission = missionList.FirstOrDefault(m => string.Equals(m.Name, missionName, StringComparison.OrdinalIgnoreCase));
                    if (mission is null)
                    {
                        mission = new Domain.Missions.Mission
                        {
                            // Full UUID: ATAK parses mission guid as java.util.UUID and
                            // silently drops missions whose guid is not one.
                            Id = Guid.NewGuid().ToString(),
                            Name = missionName,
                            Tool = "public",
                            CreatorUid = "import",
                            CreateTime = clock.UtcNow,
                        };
                        await missions.AddAsync(mission, ct);
                        missionList.Add(mission);
                    }
                }

                // Tag the batch with a feed-style channel named after its source
                // package (plus __ANON__ so default-lane delivery is unchanged):
                // the web roster then groups the import under its own name and
                // can hide the whole batch from the map as one unit.
                string[]? outChannels = null;
                var originPath = staged + ".origin";
                var origin = File.Exists(originPath) ? (await File.ReadAllTextAsync(originPath, ct)).Trim() : null;
                if (ImportChannel(origin) is { } channelName)
                {
                    if (await groups.GetAsync(channelName, ct) is null)
                    {
                        await groups.AddAsync(new Domain.Access.Group
                        {
                            Id = channelName,
                            Name = channelName,
                            Type = "channel",
                            Description = $"Import batch “{origin}” (created by the importer)",
                        }, ct);
                    }

                    outChannels = [Security.ChannelRoutingService.Anon, channelName];
                }

                var ingested = 0;
                foreach (var xml in content.Split("\n---\n", StringSplitOptions.RemoveEmptyEntries))
                {
                    var res = await ingest.HandleAsync(new IngestCotCommand(xml.Trim(), "import", outChannels), ct);
                    if (!res.Accepted || res.Event is null)
                    {
                        continue;
                    }

                    ingested++;
                    if (mission is not null && missionData.AddUid(mission.Name, res.Event.Uid, clock.UtcNow, "import"))
                    {
                        missionData.RecordChange(new MissionChangeEntry(
                            "ADD_CONTENT", mission.Name, mission.Id, clock.UtcNow, "import", res.Event.Uid, null));
                        await MissionChangeBroadcaster.PushAsync(broker, cotStore, clock, mission, "ADD_CONTENT", res.Event.Uid, "import", ct);
                    }
                }

                result.Add(new { plan.Id, action = plan.Action, ingested });
            }

            try { Directory.Delete(dir, true); } catch { /* best effort */ }
            return Results.Ok(new { applied = result });
        });
    }

    // Certificate/key material — never auto-imported; the only sane action is skip.
    private static readonly HashSet<string> CertExts = new(StringComparer.OrdinalIgnoreCase)
        { ".p12", ".pfx", ".jks", ".bks", ".pem", ".crt", ".cer", ".key", ".csr", ".der" };

    // Classify one uploaded file and stage each item's payload under `dir`.
    private static void Classify(string name, byte[] bytes, ISystemClock clock, string dir, string idPrefix, List<object> items)
    {
        var lower = name.ToLowerInvariant();
        var label = name.Replace('\\', '/');
        // The import batch everything in this file belongs to — the uploaded
        // file's base name (a zip's own manifest name wins inside ClassifyZip).
        var origin = Path.GetFileNameWithoutExtension(label.Split('/')[^1]);

        // Explicit KMZ → geo CoT (any other zip is walked entry by entry below,
        // which also catches a renamed KMZ via its inner .kml).
        if (lower.EndsWith(".kmz"))
        {
            var kml = KmlImporter.ExtractKml(bytes);
            if (kml is not null)
            {
                var feats = KmlImporter.Parse(kml, clock);
                StageCot(items, dir, idPrefix + "geo.cots", "geo", $"{label} · {feats.Count} feature(s)",
                    feats.Select(f => f.CotXml), "board", origin: origin);
                StageGroundOverlays(items, dir, idPrefix, bytes, kml, label, origin);
            }

            return;
        }

        var text = TryText(bytes);
        if (lower.EndsWith(".kml") || (text?.Contains("<kml", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            var feats = KmlImporter.Parse(text ?? "", clock);
            StageCot(items, dir, idPrefix + "geo.cots", "geo", $"{label} · {feats.Count} feature(s)",
                feats.Select(f => f.CotXml), "board", origin: origin);
            return;
        }

        if (text is not null && MapSourceEndpoints.LooksLikeMapSourceXml(text))
        {
            AddMapSourceItem(items, dir, idPrefix + "mapsource.xml", label, text, null);
            return;
        }

        if (text is not null && text.Contains("<event", StringComparison.OrdinalIgnoreCase))
        {
            StageCot(items, dir, idPrefix + "cot.cots", "cot", $"{label} · CoT", SplitEvents(text), "board", origin: origin);
            return;
        }

        // Zip / TAK data package → walk every entry (recursively).
        if (bytes.Length > 1 && bytes[0] == 'P' && bytes[1] == 'K')
        {
            ClassifyZip(bytes, label + "/", idPrefix + "z.", items, clock, dir, 0, origin);
            return;
        }

        // MBTiles tile archive → offline map (SQLite magic, extension optional).
        if (IsMbtiles(label, bytes))
        {
            AddMbtilesItem(items, dir, idPrefix + "mbt", label, Path.GetFileName(label), bytes, null);
            return;
        }

        // Anything else — a plain file (image, document, cert, …).
        AddFileItem(items, dir, idPrefix + "file", label, Path.GetFileName(label), bytes, null, false);
    }

    /// <summary>SQLite magic + .mbtiles name — a tile archive for Offline Maps.</summary>
    private static bool IsMbtiles(string name, byte[] bytes) =>
        name.EndsWith(".mbtiles", StringComparison.OrdinalIgnoreCase)
        && bytes.Length > 16
        && Encoding.ASCII.GetString(bytes, 0, 15) == "SQLite format 3";

    // An MBTiles archive can be installed as a server offline map (served as a
    // web layer, publishable as a data package) or attached as plain content.
    private static void AddMbtilesItem(List<object> items, string dir, string id, string label, string fileName,
        byte[] bytes, string? declared)
    {
        File.WriteAllBytes(Path.Combine(dir, id), bytes);
        File.WriteAllText(Path.Combine(dir, id + ".name"), fileName);
        items.Add(new
        {
            id,
            kind = "mbtiles",
            name = $"{label} · MBTiles tile archive",
            count = 1,
            defaultAction = "offlinemap",
            actions = new[] { "offlinemap", "content", "ignore" },
            declared,
        });
    }

    /// <summary>
    /// Walk a zip (a TAK data package or any archive) recursively: decode any
    /// MANIFEST/manifest.xml mission-package manifest to annotate entries with
    /// their declared types, classify every entry, and descend into nested zips.
    /// </summary>
    private static void ClassifyZip(byte[] bytes, string pathPrefix, string idPrefix, List<object> items, ISystemClock clock, string dir, int depth, string? origin)
    {
        if (depth > 4)
        {
            return; // sanity bound on nesting
        }

        ZipArchive zip;
        try
        {
            zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        }
        catch (InvalidDataException)
        {
            return; // not a zip after all
        }

        using (zip)
        {
            // Pass 1 — decode the data-package manifest(s): declared type info
            // per zipEntry, plus entries the package itself marks ignore=true.
            var declared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var declaredIgnore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var manifestEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var mi = 0;
            foreach (var entry in zip.Entries.Where(e => e.Length is > 0 and <= 1_000_000
                         && e.Name.Equals("manifest.xml", StringComparison.OrdinalIgnoreCase)))
            {
                using var r = new StreamReader(entry.Open());
                var manifest = ParseManifest(r.ReadToEnd());
                if (manifest is null)
                {
                    continue; // some other manifest.xml, classify it as a file below
                }

                manifestEntries.Add(entry.FullName);
                foreach (var c in manifest.Contents)
                {
                    if (string.IsNullOrWhiteSpace(c.ZipEntry))
                    {
                        continue;
                    }

                    declared[c.ZipEntry] = c.Declared;
                    if (c.Ignore)
                    {
                        declaredIgnore.Add(c.ZipEntry);
                    }
                }

                items.Add(new
                {
                    id = $"{idPrefix}m{mi++}",
                    kind = "manifest",
                    name = $"{pathPrefix}{entry.FullName} · data package manifest{(manifest.PackageName is null ? "" : $" “{manifest.PackageName}”")}",
                    count = manifest.Contents.Count,
                    defaultAction = "ignore",
                    actions = new[] { "ignore" },
                    declared = $"{manifest.Contents.Count} declared content entr{(manifest.Contents.Count == 1 ? "y" : "ies")}",
                });

                // The package's self-declared name is the best batch label for
                // everything inside this zip (beats the uploaded file name).
                if (!string.IsNullOrWhiteSpace(manifest.PackageName))
                {
                    origin = manifest.PackageName.Trim();
                }
            }

            // Pass 2 — classify every entry.
            var n = 0;
            foreach (var entry in zip.Entries.Where(e => e.Length > 0))
            {
                var id = $"{idPrefix}e{n++}";
                var path = pathPrefix + entry.FullName;
                var el = entry.FullName.ToLowerInvariant();
                if (manifestEntries.Contains(entry.FullName))
                {
                    continue; // already listed as the manifest item
                }

                byte[] data;
                using (var es = entry.Open())
                {
                    using var ems = new MemoryStream();
                    es.CopyTo(ems);
                    data = ems.ToArray();
                }

                declared.TryGetValue(entry.FullName, out var decl);
                var manifestSkips = declaredIgnore.Contains(entry.FullName);

                // Nested archive → recurse.
                if (el.EndsWith(".zip") || el.EndsWith(".dpk"))
                {
                    ClassifyZip(data, path + "/", id + ".", items, clock, dir, depth + 1, origin);
                    continue;
                }

                if (el.EndsWith(".kmz"))
                {
                    var kml = KmlImporter.ExtractKml(data);
                    if (kml is not null)
                    {
                        StageCot(items, dir, id, "geo", $"{path} · overlay", KmlImporter.Parse(kml, clock).Select(f => f.CotXml), "board", decl, origin);
                        // GroundOverlay imagery inside a data package's KMZ —
                        // the DE26 case — used to be dropped here entirely.
                        StageGroundOverlays(items, dir, id + ".", data, kml, path, origin);
                        continue;
                    }
                }

                if (IsMbtiles(entry.FullName, data))
                {
                    AddMbtilesItem(items, dir, id, path, Path.GetFileName(entry.FullName), data, decl);
                    continue;
                }

                var body = TryText(data);
                if (el.EndsWith(".kml") || (body?.Contains("<kml", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    StageCot(items, dir, id, "geo", $"{path} · overlay", KmlImporter.Parse(body ?? "", clock).Select(f => f.CotXml), "board", decl, origin);
                    continue;
                }

                if (body is not null && MapSourceEndpoints.LooksLikeMapSourceXml(body))
                {
                    AddMapSourceItem(items, dir, id, path, body, decl);
                    continue;
                }

                if (body is not null && body.Contains("<event", StringComparison.OrdinalIgnoreCase)
                    && SplitEvents(body).Any())
                {
                    StageCot(items, dir, id, "cot", $"{path} · CoT", SplitEvents(body), "board", decl, origin);
                    continue;
                }

                AddFileItem(items, dir, id, path, entry.Name, data, decl, manifestSkips);
            }
        }
    }

    private static void StageCot(List<object> items, string dir, string id, string kind, string label,
        IEnumerable<string> cots, string defaultAction, string? declared = null, string? origin = null)
    {
        var list = cots.ToList();
        if (list.Count == 0)
        {
            return;
        }

        File.WriteAllText(Path.Combine(dir, id), string.Join("\n---\n", list));
        if (!string.IsNullOrWhiteSpace(origin))
        {
            // Batch sidecar: apply tags the ingested events with this import's
            // channel so the operator UI can group/hide the batch as one unit.
            File.WriteAllText(Path.Combine(dir, id + ".origin"), origin.Trim());
        }

        items.Add(new { id, kind, name = label, count = list.Count, defaultAction, actions = new[] { "board", "mission", "ignore" }, declared });
    }

    /// <summary>
    /// Stage every GroundOverlay image found in a KMZ as an installable
    /// image-overlay item (imagery-only KMZs have zero Placemarks and used to
    /// vanish from inspect entirely). <paramref name="origin"/> records the
    /// source package so the overlay can be shown next to it later.
    /// </summary>
    private static void StageGroundOverlays(List<object> items, string dir, string idBase, byte[] kmz, string kml, string label, string? origin)
    {
        var gi = 0;
        foreach (var go in KmlImporter.GroundOverlays(kml))
        {
            var img = KmlImporter.ExtractEntry(kmz, go.Href);
            if (img is null)
            {
                // External URL or missing archive entry. Surface it instead of
                // silently dropping — an invisible skip reads as a broken importer.
                items.Add(new
                {
                    id = $"{idBase}ovlskip{gi++}",
                    kind = "overlay",
                    name = $"{label} · {go.Name} — image not inside the archive "
                         + $"({(go.Href.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? "external URL" : go.Href)}); cannot install",
                    count = 0,
                    defaultAction = "ignore",
                    actions = new[] { "ignore" },
                    declared = (string?)null,
                });
                continue;
            }

            var id = $"{idBase}ovl{gi++}";
            File.WriteAllBytes(Path.Combine(dir, id), img);
            File.WriteAllText(Path.Combine(dir, id + ".meta"), System.Text.Json.JsonSerializer.Serialize(new
            {
                name = go.Name,
                file = Path.GetFileName(go.Href.Replace('\\', '/')),
                north = go.North,
                south = go.South,
                east = go.East,
                west = go.West,
                rotation = go.Rotation,
                quad = go.Quad, // TL·TR·BR·BL [lat,lon] corners (gx:LatLonQuad GRGs)
                source = string.IsNullOrWhiteSpace(origin) ? null : origin.Trim(),
            }));
            items.Add(new
            {
                id,
                kind = "overlay",
                name = $"{label} · {go.Name} · image overlay",
                count = 1,
                defaultAction = "overlay",
                actions = new[] { "overlay", "ignore" },
                declared = (string?)null,
            });
        }
    }

    /// <summary>
    /// Feed-style channel name for an import batch: <c>_&lt;origin&gt;_</c> —
    /// the same <c>_X_</c> convention the web roster groups plugin feeds
    /// (<c>_AIS_</c>…) under. Null when there is no usable origin.
    /// </summary>
    private static string? ImportChannel(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return null;
        }

        var core = new string(origin.Trim()
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' or ' ' ? c : '-')
            .ToArray()).Trim('-', ' ', '.');
        if (core.Length == 0)
        {
            return null;
        }

        if (core.Length > 24)
        {
            core = core[..24].TrimEnd('-', ' ', '.');
        }

        return $"_{core}_";
    }

    private static void AddMapSourceItem(List<object> items, string dir, string id, string label, string xml, string? declared)
    {
        File.WriteAllText(Path.Combine(dir, id), xml);
        var count = MapSourceEndpoints.ParseManyPublic(xml).Count;
        items.Add(new { id, kind = "mapsource", name = $"{label} · {count} source(s)", count, defaultAction = count > 0 ? "mapsource" : "ignore", actions = new[] { "mapsource", "ignore" }, declared });
    }

    // Any other file: certs/keys are skip-only; everything else can be attached
    // to the server's content store (or skipped). Prefs and dotfiles default to
    // skip, as do entries the package manifest itself marks ignore=true.
    private static void AddFileItem(List<object> items, string dir, string id, string label, string fileName,
        byte[] bytes, string? declared, bool manifestSkips)
    {
        var ext = Path.GetExtension(fileName);
        if (CertExts.Contains(ext))
        {
            items.Add(new { id, kind = "cert", name = label, count = 1, defaultAction = "ignore", actions = new[] { "ignore" }, declared });
            return;
        }

        File.WriteAllBytes(Path.Combine(dir, id), bytes);
        File.WriteAllText(Path.Combine(dir, id + ".name"), fileName);
        var quiet = manifestSkips
            || fileName.StartsWith('.')
            || ext.Equals(".pref", StringComparison.OrdinalIgnoreCase);
        items.Add(new { id, kind = "file", name = label, count = 1, defaultAction = quiet ? "ignore" : "content", actions = new[] { "content", "ignore" }, declared });
    }

    private sealed record ManifestInfo(string? PackageName, List<ManifestContent> Contents);

    private sealed record ManifestContent(string? ZipEntry, bool Ignore, string Declared);

    /// <summary>
    /// Decode a TAK data-package manifest (<c>&lt;MissionPackageManifest&gt;</c>
    /// with <c>&lt;Contents&gt;&lt;Content zipEntry=…&gt;</c>), case-insensitive
    /// and namespace-agnostic. Null when the XML is something else.
    /// </summary>
    private static ManifestInfo? ParseManifest(string xml)
    {
        XElement root;
        try
        {
            root = XElement.Parse(xml.TrimStart('\uFEFF'));
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }

        if (!root.Name.LocalName.Equals("MissionPackageManifest", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        static string? Attr(XElement e, string name) =>
            e.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;

        static IEnumerable<XElement> Named(IEnumerable<XElement> els, string name) =>
            els.Where(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));

        var packageName = Named(root.Descendants(), "Configuration")
            .SelectMany(c => Named(c.Elements(), "Parameter"))
            .Where(p => string.Equals(Attr(p, "name"), "name", StringComparison.OrdinalIgnoreCase))
            .Select(p => Attr(p, "value"))
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        var contents = new List<ManifestContent>();
        foreach (var c in Named(root.Descendants(), "Content"))
        {
            var pars = Named(c.Elements(), "Parameter")
                .Select(p => (Name: Attr(p, "name"), Value: Attr(p, "value")))
                .Where(p => !string.IsNullOrWhiteSpace(p.Name) && !string.IsNullOrWhiteSpace(p.Value))
                .Select(p => $"{p.Name}={p.Value}")
                .ToList();
            contents.Add(new ManifestContent(
                Attr(c, "zipEntry"),
                string.Equals(Attr(c, "ignore"), "true", StringComparison.OrdinalIgnoreCase),
                pars.Count > 0 ? "manifest: " + string.Join(" · ", pars) : "listed in manifest"));
        }

        return new ManifestInfo(packageName, contents);
    }

    private static IEnumerable<string> SplitEvents(string xml)
    {
        XElement root;
        try { root = XElement.Parse(xml); }
        catch (System.Xml.XmlException) { yield break; }

        if (root.Name.LocalName == "event")
        {
            yield return root.ToString(SaveOptions.DisableFormatting);
            yield break;
        }

        foreach (var e in root.Descendants().Where(e => e.Name.LocalName == "event"))
        {
            yield return e.ToString(SaveOptions.DisableFormatting);
        }
    }

    private static string? TryText(byte[] bytes)
    {
        try
        {
            var s = Encoding.UTF8.GetString(bytes);
            return s.Contains('�') ? null : s; // looks binary
        }
        catch
        {
            return null;
        }
    }
}

internal sealed record ImportApplyRequest(string? ImportId, List<ImportItemPlan>? Items);

internal sealed record ImportItemPlan(string? Id, string? Action);
