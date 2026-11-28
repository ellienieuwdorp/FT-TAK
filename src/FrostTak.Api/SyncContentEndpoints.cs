using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using FrostTak.Api.Security;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Options;
using FrostTak.Domain.Access;
using FrostTak.Domain.DataPackages;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>Metadata for one piece of synced content (file/attachment/data package), content-addressed by SHA-256.</summary>
public sealed record SyncContentEntry(
    string Hash,
    string Uid,
    string Name,
    string Mime,
    long Size,
    List<string> Keywords,
    string? CreatorUid,
    string Submitter,
    DateTimeOffset SubmissionTime);

/// <summary>
/// The Marti sync/content API (OTS wire-compatible): the Data Sync plugin and
/// data-package transfer upload blobs here, probe with <c>missionquery</c>, and
/// download via <c>/Marti/sync/content?hash=…</c>. Blobs live content-addressed
/// under <c>{DataDir}/missions/content</c>; metadata is a JSON repo.
/// </summary>
public static class SyncContentEndpoints
{
    // OTS responses here use PascalCase/legacy keys (UID, MIMEType, Hash…) that
    // TAK clients match exactly — the default camelCase policy must not apply.
    private static readonly System.Text.Json.JsonSerializerOptions Pascal = new() { PropertyNamingPolicy = null };

    public static void MapSyncContentEndpoints(this WebApplication app, FtTakOptions options)
    {
        var dir = Path.Combine(options.DataDir, "missions", "content");
        var repo = new JsonFileRepository<SyncContentEntry>(Path.Combine(options.DataDir, "missions", "content.json"));

        // Persist uploaded bytes content-addressed and upsert the metadata.
        // Accepts either a multipart file (ATAK's package/mission upload) or a
        // raw request body (the Data Sync plugin / iTAK) — content is hashed
        // either way, so the stored blob and the <hash> the client sent agree.
        // The uploader's identity: the mTLS client-cert CN on :8443, the bearer
        // principal on the web port, else anonymous (plain enrollment-port hits).
        static string CallerName(HttpContext ctx) =>
            ctx.Connection.ClientCertificate?.GetNameInfo(
                System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false)
            ?? ctx.Items["username"] as string
            ?? "anonymous";

        async Task<(SyncContentEntry Entry, bool IsNew)> StoreAsync(
            HttpRequest request, string? nameHint, string submitter, ISystemClock clock, CancellationToken ct)
        {
            string name;
            string mime;
            Stream source;
            IFormFile? formFile = null;

            if (request.HasFormContentType)
            {
                var form = await request.ReadFormAsync(ct);
                formFile = form.Files.GetFile("assetfile") ?? form.Files.FirstOrDefault();
                name = Path.GetFileName(formFile?.FileName ?? nameHint ?? "");
                mime = formFile?.ContentType ?? "application/octet-stream";
                source = formFile?.OpenReadStream() ?? Stream.Null;
            }
            else
            {
                name = Path.GetFileName(nameHint ?? "");
                mime = request.ContentType ?? "application/octet-stream";
                source = request.Body;
            }

            // ATAK uploads a data-package zip whose filename carries no extension.
            if (string.IsNullOrEmpty(Path.GetExtension(name)) && mime.Contains("zip", StringComparison.OrdinalIgnoreCase))
            {
                name += ".zip";
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                name = "package.zip";
            }

            var creatorUid = request.Query["creatorUid"].ToString();
            if (string.IsNullOrWhiteSpace(creatorUid))
            {
                creatorUid = request.Query["CreatorUid"].ToString();
            }

            Directory.CreateDirectory(dir);
            var tmp = Path.Combine(dir, Guid.NewGuid().ToString("N"));
            string hash;
            long size;
            using (var sha = SHA256.Create())
            await using (var fs = File.Create(tmp))
            await using (var crypto = new CryptoStream(fs, sha, CryptoStreamMode.Write))
            {
                await source.CopyToAsync(crypto, ct);
                await crypto.FlushFinalBlockAsync(ct);
                hash = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
                size = fs.Length;
            }

            var final = Path.Combine(dir, hash);
            if (File.Exists(final))
            {
                File.Delete(tmp);
            }
            else
            {
                File.Move(tmp, final);
            }

            var existing = repo.List().FirstOrDefault(c => c.Hash == hash);
            if (existing is not null)
            {
                if (existing.Name != name)
                {
                    repo.Update(c => c.Hash == hash, c => c with { Name = name });
                    existing = existing with { Name = name };
                }

                return (existing, false);
            }

            var entry = new SyncContentEntry(
                hash, Guid.NewGuid().ToString(), name, mime, size,
                request.Query["keywords"].Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k!).ToList(),
                string.IsNullOrWhiteSpace(creatorUid) ? null : creatorUid,
                submitter, clock.UtcNow);
            repo.Add(entry);

            // ATAK's "Send to Server" delivers map-source XML (bare, or inside a
            // data-package zip) through this store — surface those in
            // Admin → Map Sources instead of leaving them opaque blobs.
            try
            {
                var imported = MapSourceEndpoints.ImportFromUpload(options, final);
                if (imported.Count > 0)
                {
                    app.Logger.LogInformation(
                        "Imported {Count} map source(s) from upload {Name}: {Sources}",
                        imported.Count, name, string.Join(", ", imported));
                }
            }
            catch (Exception ex)
            {
                app.Logger.LogWarning(ex, "Map-source scan of upload {Name} failed", name);
            }

            return (entry, true);
        }

        // /Marti/sync/upload — Data Sync plugin; responds with the JSON content
        // descriptor (OTS upload_content). name/filename carried as a query param.
        app.MapPost("/Marti/sync/upload", async (
            HttpContext ctx, HttpRequest request, ISystemClock clock, Events.AuditLog audit, CancellationToken ct) =>
        {
            var nameHint = request.Query["name"].ToString();
            if (string.IsNullOrWhiteSpace(nameHint))
            {
                nameHint = request.Query["filename"].ToString();
            }

            var submitter = CallerName(ctx);
            var (entry, _) = await StoreAsync(request, nameHint, submitter, clock, ct);
            audit.Record(submitter, "package.upload", entry.Name, $"{entry.Size:N0} bytes via sync/upload");
            return Results.Json(new
            {
                UID = entry.Uid,
                SubmissionDateTime = Iso(entry.SubmissionTime),
                MIMEType = entry.Mime,
                SubmissionUser = entry.Submitter,
                PrimaryKey = 1,
                Hash = entry.Hash,
                CreatorUid = entry.CreatorUid,
                Name = entry.Name,
            }, Pascal);
        });

        // /Marti/sync/missionupload — ATAK's "upload to server" from the data
        // package / mission manager: a multipart file, answered with the plain
        // metadata URL (OTS data_package_share), which ATAK then confirms.
        app.MapPost("/Marti/sync/missionupload", async (
            HttpContext ctx, HttpRequest request, ISystemClock clock, Events.AuditLog audit, CancellationToken ct) =>
        {
            if (!request.HasFormContentType || (await request.ReadFormAsync(ct)).Files.Count == 0)
            {
                return Results.BadRequest(new { success = false, error = "A file is required" });
            }

            var nameHint = request.Query["filename"].ToString();
            if (string.IsNullOrWhiteSpace(nameHint))
            {
                nameHint = request.Query["name"].ToString();
            }

            var submitter = CallerName(ctx);
            var (entry, _) = await StoreAsync(request, nameHint, submitter, clock, ct);
            audit.Record(submitter, "package.upload", entry.Name, $"{entry.Size:N0} bytes via missionupload");
            var host = !string.IsNullOrWhiteSpace(options.BaseHostname) ? options.BaseHostname : request.Host.Host;
            return Results.Text($"https://{host}:{options.Enrollment.SecureApiPort}/Marti/api/sync/metadata/{entry.Hash}/tool");
        });

        // Resolve a hash across BOTH stores: mission sync content and the
        // admin-uploaded data packages (OTS queries DataPackage then
        // MissionContent) — otherwise devices cannot see admin packages.
        // Resolve a hash to a file ON DISK, enforcing data-package group scope:
        // an admin package is only served to a device whose user shares one of
        // its groups (empty groups = public). Mission sync content is governed by
        // mission subscription, not package groups, so it's returned as-is.
        (string Path, string Mime, string Name)? Resolve(string? hash, IAdminStore<DataPackage> packages, IReadOnlySet<string> callerGroups)
        {
            if (hash is null)
            {
                return null;
            }

            var entry = repo.List().FirstOrDefault(c => c.Hash == hash);
            if (entry is not null)
            {
                var p = Path.Combine(dir, entry.Hash);
                return File.Exists(p) ? (p, entry.Mime, entry.Name) : null;
            }

            var dp = packages.ListAsync(CancellationToken.None).GetAwaiter().GetResult()
                .FirstOrDefault(d => d.Hash == hash);
            if (dp is not null && CallerGroups.CanSee(dp.AssignedGroups, callerGroups))
            {
                var p = Path.Combine(options.DataDir, "datapackages", dp.Hash!);
                return File.Exists(p) ? (p, dp.MimeType ?? "application/zip", dp.Name) : null;
            }

            return null;
        }

        app.MapMethods("/Marti/sync/content", ["GET", "HEAD"], async (
            HttpContext ctx, HttpRequest request, string? hash, string? clientUid,
            IAdminStore<DataPackage> packages, IAdminStore<GroupMember> members,
            IDbContextFactory<TakDbContext> dbf, Events.AuditLog audit, CancellationToken ct) =>
        {
            var found = Resolve(hash, packages, await GroupsAsync(ctx, members, dbf, clientUid, ct));
            if (found is null)
            {
                return request.Method == "HEAD"
                    ? Results.NotFound()
                    : Results.Json(new { success = false, error = $"No content found with hash {hash}" }, statusCode: 404);
            }

            if (request.Method == "HEAD")
            {
                return Results.Ok();
            }

            var caller = CallerName(ctx);
            audit.Record(caller == "anonymous" && !string.IsNullOrWhiteSpace(clientUid) ? clientUid! : caller,
                "package.download", found.Value.Name, $"hash {hash![..Math.Min(12, hash.Length)]}…");
            return Results.File(found.Value.Path, found.Value.Mime, found.Value.Name);
        });

        // Probe: 200 + the metadata URL when the hash exists (OTS format), 404 otherwise.
        app.MapGet("/Marti/sync/missionquery", async (
            HttpContext ctx, HttpRequest request, string? hash, string? clientUid,
            IAdminStore<DataPackage> packages, IAdminStore<GroupMember> members,
            IDbContextFactory<TakDbContext> dbf, CancellationToken ct) =>
        {
            if (Resolve(hash, packages, await GroupsAsync(ctx, members, dbf, clientUid, ct)) is null)
            {
                return Results.Json(new { success = false, error = "File not found" }, statusCode: 404);
            }

            var host = !string.IsNullOrWhiteSpace(options.BaseHostname) ? options.BaseHostname : request.Host.Host;
            return Results.Text($"https://{host}:{options.Enrollment.SecureApiPort}/Marti/api/sync/metadata/{hash}/tool");
        });

        // ATAK downloads a package via the URL missionquery returned.
        app.MapMethods("/Marti/api/sync/metadata/{hash}/tool", ["GET", "PUT"], async (
            HttpContext ctx, HttpRequest request, string hash, string? clientUid,
            IAdminStore<DataPackage> packages, IAdminStore<GroupMember> members,
            IDbContextFactory<TakDbContext> dbf, CancellationToken ct) =>
        {
            if (request.Method == "PUT")
            {
                return Results.Ok(); // tool assignment is accepted and ignored (public)
            }

            var found = Resolve(hash, packages, await GroupsAsync(ctx, members, dbf, clientUid, ct));
            return found is null
                ? Results.NotFound()
                : Results.File(found.Value.Path, found.Value.Mime, found.Value.Name);
        });

        // Search, both dialects (Resource envelope + resultCount list) — unioning
        // mission sync content with admin-uploaded data packages so devices can
        // browse and download the packages the admin publishes.
        // Admin data packages are filtered to those the caller's device may see
        // (shares a group, or the package is public); mission sync content is
        // included as-is (mission-subscription governed).
        IEnumerable<SyncContentEntry> AllContent(IAdminStore<DataPackage> packages, IReadOnlySet<string> callerGroups) =>
            repo.List().Concat(
                packages.ListAsync(CancellationToken.None).GetAwaiter().GetResult()
                    .Where(d => d.Hash is not null && CallerGroups.CanSee(d.AssignedGroups, callerGroups))
                    .Select(d => new SyncContentEntry(
                        d.Hash!, d.Hash!, d.Name, d.MimeType ?? "application/zip",
                        d.SizeBytes, ["missionpackage"], null, "anonymous", d.CreatedAt)));

        // Resolve the calling device's group memberships for RBAC scoping.
        Task<HashSet<string>> GroupsAsync(
            HttpContext ctx, IAdminStore<GroupMember> members,
            IDbContextFactory<TakDbContext> dbf, string? clientUid, CancellationToken ct) =>
            CallerGroups.ResolveAsync(ctx, members, dbf, clientUid, ct);

        app.MapGet("/Marti/api/sync/search", async (
            HttpContext ctx, string? hash, string? uid, string? clientUid,
            IAdminStore<DataPackage> packages, IAdminStore<GroupMember> members,
            IDbContextFactory<TakDbContext> dbf, CancellationToken ct) =>
        {
            var data = AllContent(packages, await GroupsAsync(ctx, members, dbf, clientUid, ct))
                .Where(c => (hash is null || c.Hash == hash) && (uid is null || c.Hash == uid || c.Uid == uid))
                .Select(c => new
                {
                    filename = c.Name,
                    keywords = c.Keywords,
                    mimeType = c.Mime,
                    name = c.Name,
                    submissionTime = Iso(c.SubmissionTime),
                    submitter = c.Submitter,
                    uid = c.Hash,
                    creatorUid = c.CreatorUid,
                    hash = c.Hash,
                    size = c.Size,
                    tool = "public",
                    groups = Array.Empty<string>(),
                    expiration = (int?)null,
                    latitude = 0,
                    longitude = 0,
                    altitude = 0,
                })
                .ToList();
            return Results.Json(new
            {
                version = "3",
                type = "gov.tak.api.comms.takserver.mission.data.Resource",
                data,
                messages = Array.Empty<string>(),
                nodeId = "FrostTak-01",
            });
        });

        // ATAK's file/package manager lists from here (Resource envelope).
        app.MapGet("/Marti/api/files/metadata", async (
            HttpContext ctx, string? name, string? clientUid,
            IAdminStore<DataPackage> packages, IAdminStore<GroupMember> members,
            IDbContextFactory<TakDbContext> dbf, CancellationToken ct) =>
        {
            var data = AllContent(packages, await GroupsAsync(ctx, members, dbf, clientUid, ct))
                .Where(c => name is null || string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                .Select(c => new
                {
                    Name = c.Name,
                    Hash = c.Hash,
                    MIMEType = c.Mime,
                    Size = c.Size,
                    SubmissionTime = Iso(c.SubmissionTime),
                    SubmissionUser = c.Submitter,
                    CreatorUid = c.CreatorUid,
                    Keywords = c.Keywords,
                    Tool = "public",
                    Expiration = -1,
                })
                .ToList();
            return Results.Json(new
            {
                version = "3",
                type = "gov.tak.api.comms.takserver.mission.data.Resource",
                data,
                nodeId = "FrostTak-01",
            }, Pascal);
        });

        app.MapGet("/Marti/sync/search", async (
            HttpContext ctx, string? uid, string? clientUid,
            IAdminStore<DataPackage> packages, IAdminStore<GroupMember> members,
            IDbContextFactory<TakDbContext> dbf, CancellationToken ct) =>
        {
            var results = AllContent(packages, await GroupsAsync(ctx, members, dbf, clientUid, ct))
                .Where(c => uid is null || c.Hash == uid || c.Uid == uid)
                .Select(c => new
                {
                    UID = c.Hash,
                    Name = c.Name,
                    Hash = c.Hash,
                    CreatorUid = c.CreatorUid,
                    SubmissionDateTime = Iso(c.SubmissionTime),
                    EXPIRATION = "-1",
                    Keywords = new[] { "missionpackage" },
                    MIMEType = c.Mime,
                    Size = c.Size.ToString(),
                    SubmissionUser = c.Submitter,
                    PrimaryKey = "1",
                    Tool = "public",
                })
                .ToList();
            return Results.Json(new { resultCount = results.Count, results }, Pascal);
        });
    }

    /// <summary>Lookup used by the mission-contents association to embed contentResource details.</summary>
    public static SyncContentEntry? Find(FtTakOptions options, string hash) =>
        new JsonFileRepository<SyncContentEntry>(Path.Combine(options.DataDir, "missions", "content.json"))
            .List()
            .FirstOrDefault(c => c.Hash == hash);

    private static string Iso(DateTimeOffset ts) =>
        ts.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
}
