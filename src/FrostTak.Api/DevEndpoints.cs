using FrostTak.Api.Plugins;
using FrostTak.Application.Admin;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Jobs;

namespace FrostTak.Api;

/// <summary>
/// Read-only introspection for the admin Development page: the SDK version, the
/// capability catalogue, and what plugins have registered at runtime (HTTP
/// endpoints + scheduled jobs). Admin-only — it reveals the server's plugin
/// surface. No mutations.
/// </summary>
public static class DevEndpoints
{
    /// <summary>Bump when the plugin SDK's public surface changes.</summary>
    public const string SdkVersion = "1.2.0";

    public static void MapDevEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/dev/info", async (
            HttpContext ctx,
            PluginEndpointRegistry endpoints,
            IAdminStore<ScheduledJob> jobs,
            IAdminStore<AuthToken> tokens,
            CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            var pluginEndpoints = endpoints.List()
                .Select(r => new
                {
                    plugin = r.PluginId,
                    method = r.Spec.Method.ToUpperInvariant(),
                    path = $"/api/plugins/{r.PluginId}/x/{r.Spec.Route.Trim('/')}",
                    requireAdmin = r.Spec.RequireAdmin,
                    description = r.Spec.Description,
                })
                .OrderBy(e => e.plugin).ThenBy(e => e.path)
                .ToList();

            // Scheduled jobs a plugin seeded carry a "plugin:{id}:{job}" kind.
            var pluginJobs = (await jobs.ListAsync(ct))
                .Where(j => j.Kind.StartsWith("plugin:", StringComparison.Ordinal))
                .Select(j => new
                {
                    id = j.Id,
                    name = j.Name,
                    kind = j.Kind,
                    enabled = j.Enabled,
                    intervalMinutes = j.IntervalMinutes,
                    lastRunAt = j.LastRunAt,
                    lastResult = j.LastResult,
                })
                .OrderBy(j => j.name)
                .ToList();

            return Results.Ok(new
            {
                sdkVersion = SdkVersion,
                capabilities = Capabilities,
                pluginEndpoints,
                pluginJobs,
            });
        });
    }

    /// <summary>
    /// The capability catalogue rendered on the Development page. Each entry names
    /// a thing a plugin can do and the host service / SDK member that powers it.
    /// </summary>
    private static readonly object[] Capabilities =
    [
        new { key = "endpoints", title = "Register HTTP endpoints", via = "context.MapEndpoint(spec, handler)",
            summary = "Expose REST under /api/plugins/{id}/x/… — webhooks, status, control. Auth-gated; set RequireAdmin for admin-only." },
        new { key = "jobs", title = "Scheduled jobs", via = "context.RegisterScheduledJobAsync(spec, runner, ct)",
            summary = "Put a recurring job on the admin Schedules page; the host runs it on interval or on ‘Run now’." },
        new { key = "map", title = "Update the map (CoT)", via = "ICommandHandler<IngestCotCommand> + CotFactory",
            summary = "Inject markers, shapes, circles, deletes and tracks. Persisted and fanned out like device CoT." },
        new { key = "comms", title = "Send & receive comms", via = "ICotBroker.Subscribe() + CotFactory.BuildGeoChat",
            summary = "Read the live CoT stream (filter b-t-f for GeoChat), send broadcasts or direct messages." },
        new { key = "users", title = "User / group / role management", via = "IAdminStore<User|Group|GroupMember|UserChannel>",
            summary = "Full CRUD on accounts, teams, channel subscriptions; call context.RefreshChannelRoutingAsync after." },
        new { key = "missions", title = "Missions & data sync", via = "IAdminStore<Mission> + context.AssociateMissionItemAsync",
            summary = "Create missions and attach/detach map items with the full journal + subscriber broadcast." },
        new { key = "roster", title = "EUD roster & ownership", via = "IQueryHandler<GetOnlineEudsQuery> + context.ResolveEudOwnerAsync",
            summary = "List online devices and map a device uid to its owning username for role checks." },
        new { key = "settings", title = "Settings & server config", via = "context.GetSettings<T>() + FtTakOptions",
            summary = "Schema-driven per-plugin settings page (no frontend code) and read-access to server options." },
        new { key = "state", title = "Persist plugin state", via = "context.DataDir + IDbContextFactory<TakDbContext>",
            summary = "A per-plugin writable directory for files, or the shared EF database for structured state." },
    ];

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
