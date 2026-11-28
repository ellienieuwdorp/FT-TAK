using System.IO.Compression;
using FrostTak.Api.Realtime;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Application.Ports;
using FrostTak.Domain.DataPackages;

namespace FrostTak.Api;

/// <summary>
/// Web-operator history/timeline, file downloads, and the data-package explorer
/// + builder. The timeline replays the CoT journal; downloads serve any stored
/// blob (mission sync content or data package) by hash; the explorer lists the
/// entries inside a package zip; the builder assembles a new package zip from
/// chosen content and registers it.
/// </summary>
public static class HistoryFilesEndpoints
{
    public static void MapHistoryFilesEndpoints(this WebApplication app, FtTakOptions options)
    {
        var api = app.MapGroup("/api");
        var contentDir = Path.Combine(options.DataDir, "missions", "content");
        var pkgDir = Path.Combine(options.DataDir, "datapackages");

        // --- Timeline / event replay ---------------------------------------
        // from/to are ISO instants (server receive time); uid narrows to a track.
        api.MapGet("/history", async (
            DateTimeOffset? from, DateTimeOffset? to, string? uid, int? limit,
            ICotStore store, CancellationToken ct) =>
        {
            var rows = await store.GetHistoryAsync(from, to, uid, Math.Clamp(limit ?? 5000, 1, 50000), ct);
            return Results.Ok(rows.Select(r => new
            {
                receivedAt = r.ReceivedAt,
                frame = CotFrameDto.From(r.Event),
            }));
        });

        // The received-time span of the journal, so the timeline UI can bound its scrubber.
        api.MapGet("/history/range", async (ICotStore store, CancellationToken ct) =>
        {
            var first = await store.GetHistoryAsync(null, null, null, 1, ct);
            var recent = await store.GetRecentAsync(1, ct);
            return Results.Ok(new
            {
                earliest = first.Count > 0 ? first[0].ReceivedAt : (DateTimeOffset?)null,
                latest = recent.Count > 0 ? recent[0].Time : (DateTimeOffset?)null,
            });
        });

        // --- File / content download ---------------------------------------
        // Resolve a hash across mission sync content and admin data packages.
        api.MapGet("/content/{hash}/download", (string hash, IAdminStore<DataPackage> packages) =>
        {
            var c = SyncContentEndpoints.Find(options, hash);
            if (c is not null)
            {
                var p = Path.Combine(contentDir, c.Hash);
                return File.Exists(p) ? Results.File(p, c.Mime, c.Name) : Results.NotFound();
            }

            var dp = packages.ListAsync(CancellationToken.None).GetAwaiter().GetResult()
                .FirstOrDefault(d => d.Hash == hash);
            if (dp?.Hash is not null)
            {
                var p = Path.Combine(pkgDir, dp.Hash);
                return File.Exists(p) ? Results.File(p, dp.MimeType ?? "application/zip", dp.Name) : Results.NotFound();
            }

            return Results.NotFound();
        });

        // --- Data-package explorer -----------------------------------------
        // List the entries inside a stored package zip (name, size, directory).
        api.MapGet("/datapackages/{id}/contents", async (
            string id, IAdminStore<DataPackage> packages, CancellationToken ct) =>
        {
            var dp = (await packages.ListAsync(ct)).FirstOrDefault(d => d.Id == id);
            if (dp?.Hash is null)
            {
                return Results.NotFound(new { error = "package not found" });
            }

            var path = Path.Combine(pkgDir, dp.Hash);
            if (!File.Exists(path))
            {
                return Results.NotFound(new { error = "package blob missing" });
            }

            try
            {
                using var zip = ZipFile.OpenRead(path);
                var entries = zip.Entries
                    .Where(e => e.Length > 0 || !e.FullName.EndsWith('/'))
                    .Select(e => new { path = e.FullName, size = e.Length, compressed = e.CompressedLength < e.Length })
                    .ToList();
                return Results.Ok(new { id = dp.Id, name = dp.Name, hash = dp.Hash, entries });
            }
            catch (InvalidDataException)
            {
                return Results.BadRequest(new { error = "not a valid zip" });
            }
        });

        // Download a single entry out of a package zip.
        api.MapGet("/datapackages/{id}/entry", async (
            string id, string path, IAdminStore<DataPackage> packages, CancellationToken ct) =>
        {
            var dp = (await packages.ListAsync(ct)).FirstOrDefault(d => d.Id == id);
            if (dp?.Hash is null)
            {
                return Results.NotFound();
            }

            var blob = Path.Combine(pkgDir, dp.Hash);
            if (!File.Exists(blob))
            {
                return Results.NotFound();
            }

            using var zip = ZipFile.OpenRead(blob);
            var entry = zip.GetEntry(path);
            if (entry is null)
            {
                return Results.NotFound();
            }

            using var s = entry.Open();
            var ms = new MemoryStream();
            await s.CopyToAsync(ms, ct);
            return Results.File(ms.ToArray(), "application/octet-stream", Path.GetFileName(entry.FullName));
        });

        // --- Data-package builder ------------------------------------------
        // Assemble a mission-package zip from chosen content hashes (+ uploaded
        // files) and register it as a DataPackage. ATAK-importable: MANIFEST +
        // a folder of the files.
        api.MapPost("/datapackages/build", async (
            HttpRequest request, IAdminStore<DataPackage> packages, ICotStore cotStore, ISystemClock clock, CancellationToken ct) =>
        {
            var form = await request.ReadFormAsync(ct);
            var name = form["name"].ToString().Trim();
            if (name.Length == 0)
            {
                return Results.BadRequest(new { error = "name is required" });
            }

            var folder = Guid.NewGuid().ToString("N");
            var files = new List<(string Entry, byte[] Bytes)>();

            // Existing content by hash.
            foreach (var hash in form["hashes"].Where(h => !string.IsNullOrWhiteSpace(h)))
            {
                var c = SyncContentEndpoints.Find(options, hash!);
                var blob = c is null ? null : Path.Combine(contentDir, c.Hash);
                if (c is not null && blob is not null && File.Exists(blob))
                {
                    files.Add(($"{folder}/{c.Name}", await File.ReadAllBytesAsync(blob, ct)));
                }
            }

            // Freshly uploaded files.
            foreach (var up in form.Files)
            {
                await using var s = up.OpenReadStream();
                using var ms = new MemoryStream();
                await s.CopyToAsync(ms, ct);
                files.Add(($"{folder}/{Path.GetFileName(up.FileName)}", ms.ToArray()));
            }

            // ATAK map sources: bundle each selected source's customMapSource XML
            // so importing the package adds the basemap to the device.
            var mapRepo = MapSourceEndpoints.Repository(options);
            foreach (var msId in form["mapSourceIds"].Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                var ms = mapRepo.List().FirstOrDefault(m => m.Id == msId);
                if (ms is not null)
                {
                    var safe = string.Join("_", ms.Name.Split(System.IO.Path.GetInvalidFileNameChars()));
                    files.Add(($"{folder}/{safe}.xml", System.Text.Encoding.UTF8.GetBytes(MapSourceEndpoints.BuildXml(ms))));
                }
            }

            // Selected map objects: each CoT uid's current event becomes a .cot
            // file ATAK imports as a map marker/shape.
            foreach (var uid in form["cotUids"].Where(x => !string.IsNullOrWhiteSpace(x)))
            {
                var evt = await cotStore.GetLatestByUidAsync(uid!, ct);
                if (evt is not null)
                {
                    var safe = string.Join("_", uid!.Split(System.IO.Path.GetInvalidFileNameChars()));
                    var doc = evt.RawXml.StartsWith("<?xml", StringComparison.Ordinal)
                        ? evt.RawXml
                        : $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n{evt.RawXml}";
                    files.Add(($"{folder}/{safe}.cot", System.Text.Encoding.UTF8.GetBytes(doc)));
                }
            }

            if (files.Count == 0)
            {
                return Results.BadRequest(new { error = "select at least one file or hash" });
            }

            var manifest =
                "<MissionPackageManifest version=\"2\"><Configuration>" +
                $"<Parameter name=\"uid\" value=\"{Guid.NewGuid()}\"/>" +
                $"<Parameter name=\"name\" value=\"{System.Security.SecurityElement.Escape(name)}\"/>" +
                "</Configuration><Contents>" +
                string.Concat(files.Select(f => $"<Content ignore=\"false\" zipEntry=\"{System.Security.SecurityElement.Escape(f.Entry)}\"/>")) +
                "</Contents></MissionPackageManifest>";

            using var zipMs = new MemoryStream();
            using (var zip = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
            {
                void Add(string path, byte[] bytes)
                {
                    var e = zip.CreateEntry(path, CompressionLevel.Optimal);
                    using var es = e.Open();
                    es.Write(bytes, 0, bytes.Length);
                }

                Add("MANIFEST/manifest.xml", System.Text.Encoding.UTF8.GetBytes(manifest));
                foreach (var (entry, bytes) in files)
                {
                    Add(entry, bytes);
                }
            }

            var zipBytes = zipMs.ToArray();
            Directory.CreateDirectory(pkgDir);
            var hashHex = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(zipBytes)).ToLowerInvariant();
            await File.WriteAllBytesAsync(Path.Combine(pkgDir, hashHex), zipBytes, ct);

            var pkg = new DataPackage
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? name : $"{name}.zip",
                Hash = hashHex,
                SizeBytes = zipBytes.Length,
                MimeType = "application/zip",
                CreatedAt = clock.UtcNow,
            };
            await packages.AddAsync(pkg, ct);
            return Results.Ok(new { id = pkg.Id, hash = hashHex, name = pkg.Name, size = pkg.SizeBytes, fileCount = files.Count });
        });
    }
}
