using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Options;
using FrostTak.Domain.Packages;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// The ATAK update server (app management), wire-compatible with OpenTAKServer:
/// devices HEAD/GET <c>/api/packages/product.infz</c> (a zip holding a
/// <c>product.inf</c> CSV row per package + icon files) and download APKs from
/// <c>/api/packages/{fileName}</c>. Admins upload APKs with their metadata via
/// the bearer-gated management endpoints. APKs live under
/// <c>{DataDir}/packages</c>; the index is a JSON file (no DB migration).
/// </summary>
public static class UpdateServerEndpoints
{
    public static void MapUpdateServerEndpoints(this WebApplication app, FtTakOptions options)
    {
        var packagesDir = Path.Combine(options.DataDir, "packages");
        var repo = new JsonFileRepository<ProductPackage>(Path.Combine(packagesDir, "packages.json"));
        app.Services.GetRequiredService<ILoggerFactory>(); // ensure logging infra up
        var revocation = app.Services.GetRequiredService<Security.ICertificateRevocationService>();

        // --- device-facing (ATAK app sync; cert-authed transport, no bearer) ---

        // Experimental: when options.RequireDeviceCert is on, these routes
        // additionally require the caller's existing mTLS client certificate
        // (issued by the FT-TAK CA, not revoked) — reusing the identity the
        // secure Marti API (:8443) already trusts, rather than a new secret.
        // Off by default, so today's fully-public behavior is unchanged.
        bool DeviceOk(HttpContext ctx) => !options.RequireDeviceCert || Security.DeviceCertAuth.Ok(ctx, revocation);

        // An EMPTY repo is a valid repo: serve an empty product list rather than
        // 404 (OTS 404s here, and ATAK then shows "Last Sync: not found" — a
        // server with no packages yet should still sync clean).
        app.MapMethods("/api/packages/product.infz", ["GET", "HEAD"], (HttpContext ctx) =>
            DeviceOk(ctx) ? BuildInfz(repo.List(), packagesDir) : Results.StatusCode(403));

        app.MapMethods("/api/packages/{atakVersion}/product.infz", ["GET", "HEAD"], (HttpContext ctx, string atakVersion) =>
            DeviceOk(ctx)
                ? BuildInfz(repo.List().Where(p => p.AtakVersion == atakVersion).ToList(), packagesDir)
                : Results.StatusCode(403));

        app.MapMethods("/api/packages/repositories.inf", ["GET", "HEAD"], (HttpContext ctx) =>
        {
            if (!DeviceOk(ctx))
            {
                return Results.StatusCode(403);
            }

            var versions = repo.List()
                .Select(p => p.AtakVersion)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct()
                .ToList();
            return Results.Text(versions.Count == 0 ? "" : string.Join("\n", versions) + "\n");
        });

        app.MapGet("/api/packages/{fileName}", (HttpContext ctx, string fileName) =>
            DeviceOk(ctx) ? ServeFile(packagesDir, fileName, "application/vnd.android.package-archive") : Results.StatusCode(403));

        app.MapGet("/api/packages/{atakVersion}/{fileName}", (HttpContext ctx, string atakVersion, string fileName) =>
            DeviceOk(ctx) ? ServeFile(packagesDir, fileName, "application/vnd.android.package-archive") : Results.StatusCode(403));

        // --- admin management (bearer-gated: exact /api/packages is NOT in the
        // middleware's public prefix, only the sub-paths above are) ---

        app.MapGet("/api/packages", () => Results.Ok(repo.List()
            .OrderByDescending(p => p.PublishTime)
            .Select(p => new
            {
                id = p.Id,
                platform = p.Platform,
                pluginType = p.PluginType,
                packageName = p.PackageName,
                name = p.Name,
                fileName = p.FileName,
                version = p.Version,
                revisionCode = p.RevisionCode,
                description = p.Description,
                apkHash = p.ApkHash,
                fileSize = p.FileSize,
                installOnEnrollment = p.InstallOnEnrollment,
                installOnConnection = p.InstallOnConnection,
                publishTime = p.PublishTime,
                atakVersion = p.AtakVersion,
            })));

        app.MapPost("/api/packages/upload", async (HttpRequest request, ISystemClock clock, CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
            {
                return Results.BadRequest(new { error = "multipart form expected" });
            }

            var form = await request.ReadFormAsync(ct);
            var apk = form.Files.GetFile("apk");
            if (apk is null || apk.Length == 0)
            {
                return Results.BadRequest(new { error = "apk file is required" });
            }

            var name = form["name"].ToString().Trim();
            var packageName = form["packageName"].ToString().Trim();
            var version = form["version"].ToString().Trim();
            if (name.Length == 0 || packageName.Length == 0 || version.Length == 0)
            {
                return Results.BadRequest(new { error = "name, packageName and version are required" });
            }

            Directory.CreateDirectory(packagesDir);
            var fileName = Path.GetFileName(apk.FileName);
            var apkPath = Path.Combine(packagesDir, fileName);
            await using (var file = File.Create(apkPath))
            {
                await apk.CopyToAsync(file, ct);
            }

            string hash;
            await using (var read = File.OpenRead(apkPath))
            {
                hash = Convert.ToHexString(await SHA256.HashDataAsync(read, ct)).ToLowerInvariant();
            }

            string? iconFileName = null;
            var icon = form.Files.GetFile("icon");
            if (icon is { Length: > 0 })
            {
                iconFileName = $"{packageName}{Path.GetExtension(icon.FileName)}";
                await using var iconFile = File.Create(Path.Combine(packagesDir, iconFileName));
                await icon.CopyToAsync(iconFile, ct);
            }

            var package = new ProductPackage
            {
                Id = Guid.NewGuid().ToString("N"),
                Platform = Or(form["platform"], "Android"),
                PluginType = Or(form["pluginType"], "plugin"),
                PackageName = packageName,
                Name = name,
                FileName = fileName,
                Version = version,
                RevisionCode = int.TryParse(form["revisionCode"], out var rev) ? rev : null,
                Description = NullIfEmpty(form["description"]),
                ApkHash = hash,
                OsRequirement = int.TryParse(form["osRequirement"], out var os) ? os : null,
                TakPrereq = NullIfEmpty(form["takPrereq"]),
                FileSize = apk.Length,
                IconFileName = iconFileName,
                InstallOnEnrollment = form["installOnEnrollment"] == "true",
                InstallOnConnection = form["installOnConnection"] == "true",
                PublishTime = clock.UtcNow,
                AtakVersion = NullIfEmpty(form["atakVersion"]),
            };

            // Re-upload of the same package name replaces the previous record.
            repo.Remove(p => p.PackageName == package.PackageName && p.AtakVersion == package.AtakVersion);
            repo.Add(package);
            return Results.Ok(new { id = package.Id, apkHash = hash });
        });

        app.MapDelete("/api/packages/manage/{id}", (string id) =>
        {
            var package = repo.List().FirstOrDefault(p => p.Id == id);
            if (package is null)
            {
                return Results.NotFound();
            }

            repo.Remove(p => p.Id == id);
            var apkPath = Path.Combine(packagesDir, Path.GetFileName(package.FileName));
            if (File.Exists(apkPath))
            {
                File.Delete(apkPath);
            }

            return Results.Ok(new { deleted = id });
        });
    }

    /// <summary>Package repository handle for other endpoint groups (device profiles bundle enrollment APKs).</summary>
    public static JsonFileRepository<ProductPackage> PackageRepository(FtTakOptions options) =>
        new(Path.Combine(options.DataDir, "packages", "packages.json"));

    // product.infz: a zip containing the product.inf CSV (column order is the
    // OTS/ATAK contract) plus each package's icon file.
    private static IResult BuildInfz(IReadOnlyList<ProductPackage> packages, string packagesDir)
    {
        var inf = new StringBuilder();
        foreach (var p in packages)
        {
            inf.AppendLine(string.Join(',',
                Csv(p.Platform), Csv(p.PluginType), Csv(p.PackageName), Csv(p.Name), Csv(p.Version),
                p.RevisionCode?.ToString() ?? "", Csv(p.FileName), Csv(p.IconFileName ?? ""),
                Csv(p.Description ?? ""), Csv(p.ApkHash ?? ""), p.OsRequirement?.ToString() ?? "",
                Csv(p.TakPrereq ?? ""), p.FileSize.ToString()));
        }

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("product.inf", CompressionLevel.Optimal);
            using (var s = new StreamWriter(entry.Open()))
            {
                s.Write(inf.ToString());
            }

            foreach (var p in packages.Where(p => p.IconFileName is not null))
            {
                var iconPath = Path.Combine(packagesDir, Path.GetFileName(p.IconFileName!));
                if (File.Exists(iconPath))
                {
                    zip.CreateEntryFromFile(iconPath, p.IconFileName!);
                }
            }
        }

        return Results.File(ms.ToArray(), "application/zip", "product.infz");
    }

    private static IResult ServeFile(string dir, string fileName, string contentType)
    {
        var path = Path.Combine(dir, Path.GetFileName(fileName)); // GetFileName defeats traversal
        return File.Exists(path)
            ? Results.File(path, contentType, Path.GetFileName(fileName))
            : Results.NotFound();
    }

    private static string Csv(string value) =>
        value.Contains(',') || value.Contains('"')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;

    private static string Or(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string? NullIfEmpty(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
