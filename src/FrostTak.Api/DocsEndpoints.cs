using System.Globalization;
using System.Text.RegularExpressions;
using FrostTak.Application.Admin;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Serves the project's Markdown documentation to the admin Docs page so the
/// portal shows the exact same guides that ship in git — the per-page admin
/// guides (<c>docs/admin/*.md</c>), the top-level feature/architecture guides
/// (<c>docs/*.md</c> plus the root README/DESIGN/FEATURES), and the bundled
/// plugin guides (<c>docs/plugins/*.md</c>). The catalogue is discovered from
/// the files actually present in the build (see <c>docker/api.Dockerfile</c>,
/// which copies <c>docs/</c> + the root guides into <c>/app/docs</c>), so adding
/// a doc to git makes it appear in the portal with no code change.
///
/// The doc list + content are admin-only. Embedded screenshots are served by a
/// separate, public <c>/api/manual/asset</c> route (the browser loads them as
/// plain &lt;img&gt; requests that carry no bearer token, exactly like the map
/// tile proxy); that route only ever returns an image file resolving *within*
/// the docs root, so there is no path-traversal surface. Read-only.
/// </summary>
public static class DocsEndpoints
{
    // Curated titles + category grouping for the hand-written guides. Any .md
    // that is NOT listed here is still served — it just gets a title derived from
    // its first heading and the default category for its folder.
    private static readonly Dictionary<string, (string Title, string Category, int Order)> RootMeta =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["README.md"] = ("README", "Overview", 0),
            ["FEATURES.md"] = ("Feature List", "Overview", 1),
            ["DESIGN.md"] = ("Design & Architecture", "Architecture", 0),
            ["FEATURE-PLAN.md"] = ("Feature Plan", "Architecture", 1),
            ["DATA-SYNC-PLAN.md"] = ("Data Sync Plan", "Architecture", 2),
            ["DEPLOYMENT-NGINX.md"] = ("Deployment & nginx", "Operations", 0),
            ["operator-map.md"] = ("Operator Map Guide", "Operations", 1),
            ["cot-gateway.md"] = ("CoT Gateways", "Operations", 2),
            ["3d-buildings.md"] = ("3D Buildings & 3D+", "Operations", 3),
            ["OPERATOR-MAP-TOOLS.md"] = ("Operator Map Tools (dev)", "Operations", 4),
            ["MEDIAMTX-INTEGRATION.md"] = ("MediaMTX Integration", "Integration", 0),
            ["PORTAL_API_CONTRACT.md"] = ("Portal API Contract", "Integration", 1),
            ["PLUGINS.md"] = ("Plugins Overview", "Developer", 0),
            ["PLUGIN-DEVELOPMENT.md"] = ("Plugin Development", "Developer", 1),
        };

    // Nav grouping order (lower = earlier). Admin Console first: those per-page
    // guides are the main reason an admin opens this page.
    private static readonly string[] CategoryOrder =
        ["Admin Console", "Overview", "Operations", "Integration", "Architecture", "Developer", "Plugins", "Reference"];

    private static readonly string[] ImageExts = [".png", ".jpg", ".jpeg", ".gif", ".webp"];

    private sealed record DocEntry(string Id, string Path, string Title, string Category, int CatOrder, int ItemOrder);

    public static void MapDocsEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // List the docs that are actually present in this build.
        api.MapGet("/manual", async (HttpContext ctx, IAdminStore<AuthToken> tokens, CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            var docs = BuildCatalog()
                .Select(d => new { id = d.Id, title = d.Title, category = d.Category })
                .ToList();
            return Results.Ok(new { docs });
        });

        // Rendered-ready Markdown for one doc. Image refs are rewritten to the
        // public /api/manual/asset route and doc-to-doc .md links to a doc:<id>
        // scheme the reader turns into in-portal navigation.
        api.MapGet("/manual/content", async (
            string? doc, HttpContext ctx, IAdminStore<AuthToken> tokens, CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            var catalog = BuildCatalog();
            var entry = catalog.FirstOrDefault(d => d.Id == doc);
            if (entry is null)
            {
                return Results.NotFound(new { error = "unknown doc" });
            }

            if (!File.Exists(entry.Path))
            {
                return Results.NotFound(new { error = "doc not shipped in this build" });
            }

            var markdown = await File.ReadAllTextAsync(entry.Path, ct);
            var root = FindDocsRoot();
            if (root is not null)
            {
                markdown = RewriteLocalRefs(markdown, Path.GetDirectoryName(entry.Path)!, root, catalog);
            }

            return Results.Ok(new { id = entry.Id, title = entry.Title, markdown });
        });

        // Screenshot/image assets embedded in the docs. PUBLIC on purpose: the
        // browser loads these as plain <img> requests that carry no bearer token,
        // so an admin gate would just render broken images (same reasoning as the
        // /api/tiles/ basemap proxy). Safe because it only ever serves an image
        // file that resolves strictly within the docs root.
        api.MapGet("/manual/asset", (string? path) =>
        {
            var root = FindDocsRoot();
            if (root is null || string.IsNullOrWhiteSpace(path))
            {
                return Results.NotFound();
            }

            var rootFull = Path.GetFullPath(root);
            string full;
            try
            {
                full = Path.GetFullPath(Path.Combine(rootFull, path));
            }
            catch
            {
                return Results.NotFound();
            }

            var within = full.Equals(rootFull, StringComparison.Ordinal)
                || full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            var ext = Path.GetExtension(full).ToLowerInvariant();
            if (!within || !ImageExts.Contains(ext) || !File.Exists(full))
            {
                return Results.NotFound();
            }

            return Results.File(full, MimeFor(ext));
        });
    }

    /// <summary>Discover every shipped doc and build the id → (file, title, category) catalogue.</summary>
    private static List<DocEntry> BuildCatalog()
    {
        var list = new List<DocEntry>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var namesAdded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string TakeId(string baseId)
        {
            var id = string.IsNullOrEmpty(baseId) ? "doc" : baseId;
            var candidate = id;
            var n = 2;
            while (!ids.Add(candidate))
            {
                candidate = $"{id}-{n++}";
            }
            return candidate;
        }

        int Cat(string category)
        {
            var i = Array.IndexOf(CategoryOrder, category);
            return i < 0 ? 99 : i;
        }

        // 1. Curated root guides — resolved across the container + local-dev layouts.
        foreach (var kv in RootMeta)
        {
            var path = Resolve(kv.Key);
            if (path is null)
            {
                continue;
            }

            list.Add(new DocEntry(
                TakeId(Slug(Path.GetFileNameWithoutExtension(kv.Key))),
                path, kv.Value.Title, kv.Value.Category, Cat(kv.Value.Category), kv.Value.Order));
            namesAdded.Add(kv.Key);
        }

        var root = FindDocsRoot();
        if (root is not null)
        {
            // 2. Any other top-level docs/*.md guide not curated above.
            foreach (var file in MarkdownFiles(root))
            {
                if (namesAdded.Contains(Path.GetFileName(file)))
                {
                    continue;
                }

                list.Add(new DocEntry(
                    TakeId(Slug(Path.GetFileNameWithoutExtension(file))),
                    file, DeriveTitle(file), "Reference", Cat("Reference"), 50));
            }

            // 3. Per-page admin-console guides — the main reason to open this page.
            foreach (var file in MarkdownFiles(Path.Combine(root, "admin")))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                var isReadme = string.Equals(stem, "README", StringComparison.OrdinalIgnoreCase);
                list.Add(new DocEntry(
                    TakeId("admin-" + Slug(stem)), file,
                    isReadme ? "Admin Console Overview" : DeriveTitle(file),
                    "Admin Console", Cat("Admin Console"), isReadme ? 0 : 1));
            }

            // 4. Bundled plugin guides shipped under docs/plugins/.
            foreach (var file in MarkdownFiles(Path.Combine(root, "plugins")))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                var isReadme = string.Equals(stem, "README", StringComparison.OrdinalIgnoreCase);
                list.Add(new DocEntry(
                    TakeId("plugin-doc-" + Slug(stem)), file,
                    isReadme ? "Bundled Plugins" : DeriveTitle(file),
                    "Plugins", Cat("Plugins"), isReadme ? 0 : 1));
            }
        }

        return list
            .OrderBy(d => d.CatOrder)
            .ThenBy(d => d.ItemOrder)
            .ThenBy(d => d.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Rewrite local image refs → /api/manual/asset and local .md links → doc:&lt;id&gt;.</summary>
    private static string RewriteLocalRefs(string markdown, string docDir, string root, IReadOnlyList<DocEntry> catalog)
    {
        var rootFull = Path.GetFullPath(root);

        // Images: ![alt](src) — resolve src to a file within the docs root.
        markdown = Regex.Replace(markdown, @"!\[([^\]]*)\]\(\s*([^)\s]+)\s*\)", m =>
        {
            var alt = m.Groups[1].Value;
            var rel = ResolveAssetPath(m.Groups[2].Value, docDir, rootFull);
            return rel is null ? m.Value : $"![{alt}](/api/manual/asset?path={Uri.EscapeDataString(rel)})";
        });

        // Doc-to-doc links: [text](path/to/other.md[#anchor]) — map to doc:<id>.
        markdown = Regex.Replace(markdown, @"(?<!\!)\[([^\]]+)\]\(\s*([^)\s#]+\.md)(?:#[^)\s]*)?\s*\)", m =>
        {
            var text = m.Groups[1].Value;
            var id = ResolveDocId(m.Groups[2].Value, docDir, rootFull, catalog);
            return id is null ? m.Value : $"[{text}](doc:{id})";
        });

        return markdown;
    }

    /// <summary>Resolve a markdown image src to a docs-root-relative path, or null if it escapes/ is remote.</summary>
    private static string? ResolveAssetPath(string src, string docDir, string rootFull)
    {
        if (string.IsNullOrWhiteSpace(src) || Regex.IsMatch(src, @"^(https?:|mailto:|data:|#|/)", RegexOptions.IgnoreCase))
        {
            return null;
        }

        foreach (var candidate in AssetCandidates(src, docDir, rootFull))
        {
            string full;
            try
            {
                full = Path.GetFullPath(candidate);
            }
            catch
            {
                continue;
            }

            var within = full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal);
            if (within && ImageExts.Contains(Path.GetExtension(full).ToLowerInvariant()) && File.Exists(full))
            {
                return Path.GetRelativePath(rootFull, full).Replace(Path.DirectorySeparatorChar, '/');
            }
        }

        return null;
    }

    /// <summary>Resolve a markdown .md link to the id of the catalogued doc it points at, or null.</summary>
    private static string? ResolveDocId(string href, string docDir, string rootFull, IReadOnlyList<DocEntry> catalog)
    {
        if (string.IsNullOrWhiteSpace(href) || Regex.IsMatch(href, @"^(https?:|mailto:|#|/)", RegexOptions.IgnoreCase))
        {
            return null;
        }

        foreach (var candidate in AssetCandidates(href, docDir, rootFull))
        {
            string full;
            try
            {
                full = Path.GetFullPath(candidate);
            }
            catch
            {
                continue;
            }

            var match = catalog.FirstOrDefault(d =>
                string.Equals(Path.GetFullPath(d.Path), full, StringComparison.Ordinal));
            if (match is not null)
            {
                return match.Id;
            }
        }

        return null;
    }

    // Candidate absolute paths for a relative ref: relative to the doc's own
    // folder, relative to the docs root, and — for the flattened root guides whose
    // refs start with "docs/" — relative to the root with that prefix stripped.
    private static IEnumerable<string> AssetCandidates(string rel, string docDir, string rootFull)
    {
        yield return Path.Combine(docDir, rel);
        yield return Path.Combine(rootFull, rel);
        if (rel.StartsWith("docs/", StringComparison.OrdinalIgnoreCase))
        {
            yield return Path.Combine(rootFull, rel[5..]);
        }
    }

    private static IEnumerable<string> MarkdownFiles(string? dir)
    {
        if (dir is null || !Directory.Exists(dir))
        {
            return [];
        }

        return Directory.GetFiles(dir, "*.md").OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>First line of the form "# Title", else a prettified filename.</summary>
    private static string DeriveTitle(string file)
    {
        try
        {
            foreach (var line in File.ReadLines(file).Take(40))
            {
                var m = Regex.Match(line, @"^#\s+(.+?)\s*$");
                if (m.Success)
                {
                    return m.Groups[1].Value.Trim();
                }
            }
        }
        catch
        {
            // fall through to the filename
        }

        var stem = Path.GetFileNameWithoutExtension(file).Replace('-', ' ').Replace('_', ' ');
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(stem.ToLowerInvariant());
    }

    private static string Slug(string s) =>
        Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');

    private static string MimeFor(string ext) => ext switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => "application/octet-stream",
    };

    /// <summary>Find a doc file across the container layout and local-dev layout.</summary>
    private static string? Resolve(string file)
    {
        foreach (var dir in CandidateDirs())
        {
            var path = Path.Combine(dir, file);
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    /// <summary>The docs root directory (the folder that holds admin/ and the guides).</summary>
    private static string? FindDocsRoot()
    {
        foreach (var dir in CandidateDirs())
        {
            if (string.Equals(Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar)), "docs", StringComparison.OrdinalIgnoreCase)
                && Directory.Exists(dir))
            {
                return dir;
            }
        }

        return null;
    }

    private static IEnumerable<string> CandidateDirs()
    {
        // Container: docs are copied to /app/docs next to the entry assembly.
        yield return Path.Combine(AppContext.BaseDirectory, "docs");

        // Local dev (dotnet run from the repo): walk up for a docs/ folder.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var docs = Path.Combine(dir.FullName, "docs");
            if (Directory.Exists(docs))
            {
                yield return docs;
                yield return dir.FullName; // root guides (README/DESIGN/FEATURES)
            }
        }
    }

    private static async Task<bool> IsAdminAsync(HttpContext ctx, IAdminStore<AuthToken> tokens, CancellationToken ct)
    {
        if (ctx.Items["AuthToken"] is AuthToken stashed)
        {
            return string.Equals(stashed.Role, "administrator", StringComparison.OrdinalIgnoreCase);
        }

        var bearer = AuthMiddleware.ExtractBearer(ctx);
        var token = bearer is null ? null : await tokens.GetAsync(bearer, ct);
        return string.Equals(token?.Role, "administrator", StringComparison.OrdinalIgnoreCase);
    }
}
