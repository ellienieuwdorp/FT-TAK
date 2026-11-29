using FrostTak.Application.Admin;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Serves the project's Markdown documentation to the admin Docs page. The docs
/// ship inside the API image (see <c>docker/api.Dockerfile</c>, which copies
/// <c>docs/</c> + the root guides into <c>/app/docs</c>). A fixed catalogue maps
/// stable ids to filenames — the id is never turned into a path, so there is no
/// traversal surface. Admin-only. Read-only.
/// </summary>
public static class DocsEndpoints
{
    // id → (file, title, category). Only entries whose file exists are listed.
    private static readonly (string Id, string File, string Title, string Category)[] Catalog =
    [
        ("plugin-development", "PLUGIN-DEVELOPMENT.md", "Plugin Development", "Developer"),
        ("plugins", "PLUGINS.md", "Plugins Overview", "Developer"),
        ("deployment-nginx", "DEPLOYMENT-NGINX.md", "Deployment & nginx", "Operations"),
        ("portal-api", "PORTAL_API_CONTRACT.md", "Portal API Contract", "Integration"),
        ("data-sync", "DATA-SYNC-PLAN.md", "Data Sync Plan", "Architecture"),
        ("feature-plan", "FEATURE-PLAN.md", "Feature Plan", "Architecture"),
        ("design", "DESIGN.md", "Design & Architecture", "Architecture"),
        ("features", "FEATURES.md", "Feature List", "Reference"),
        ("readme", "README.md", "README", "Reference"),
    ];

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

            var docs = Catalog
                .Where(d => Resolve(d.File) is not null)
                .Select(d => new { id = d.Id, title = d.Title, category = d.Category })
                .ToList();
            return Results.Ok(new { docs });
        });

        // Raw Markdown for one doc (the frontend renders it).
        api.MapGet("/manual/content", async (
            string? doc, HttpContext ctx, IAdminStore<AuthToken> tokens, CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            var entry = Catalog.FirstOrDefault(d => d.Id == doc);
            if (entry.Id is null)
            {
                return Results.NotFound(new { error = "unknown doc" });
            }

            var path = Resolve(entry.File);
            if (path is null)
            {
                return Results.NotFound(new { error = "doc not shipped in this build" });
            }

            var markdown = await File.ReadAllTextAsync(path, ct);
            return Results.Ok(new { id = entry.Id, title = entry.Title, markdown });
        });
    }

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
