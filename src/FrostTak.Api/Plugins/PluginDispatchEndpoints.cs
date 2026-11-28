using FrostTak.Domain.Identity;
using FrostTak.Plugins.Sdk;

namespace FrostTak.Api.Plugins;

/// <summary>
/// The single static route that fronts every plugin-registered endpoint:
/// <c>/api/plugins/{pluginId}/x/{**route}</c>. It resolves the handler from
/// <see cref="PluginEndpointRegistry"/> at request time, enforces auth (the
/// <c>/api/</c> prefix already requires a valid token via the auth middleware;
/// admin-only endpoints are checked here), adapts the live request into the
/// host-neutral <see cref="PluginHttpRequest"/>, and writes the plugin's
/// <see cref="PluginHttpResponse"/> back.
/// </summary>
public static class PluginDispatchEndpoints
{
    private static readonly string[] Verbs = ["GET", "POST", "PUT", "DELETE", "PATCH"];

    public static void MapPluginDispatchEndpoints(this WebApplication app)
    {
        app.MapMethods("/api/plugins/{pluginId}/x/{**route}", Verbs, async (
            string pluginId, string? route, HttpContext ctx, PluginEndpointRegistry registry, CancellationToken ct) =>
        {
            var method = ctx.Request.Method.ToUpperInvariant();
            route ??= "";

            if (!registry.TryResolve(pluginId, method, route, out var reg))
            {
                return Results.NotFound(new { error = $"no plugin endpoint {method} /{route} on '{pluginId}'" });
            }

            // The auth middleware stashes the resolved principal for /api/ paths.
            var token = ctx.Items["AuthToken"] as AuthToken;
            if (reg.Spec.RequireAdmin && token?.Role != "administrator")
            {
                return Results.Json(new { error = "administrator role required" }, statusCode: 403);
            }

            using var reader = new StreamReader(ctx.Request.Body);
            var body = await reader.ReadToEndAsync(ct);

            var request = new PluginHttpRequest(
                method,
                route,
                ctx.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString()),
                ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
                body,
                token?.Username,
                token?.Role);

            try
            {
                var response = await reg.Handler(request, ct);
                return Results.Content(response.Body ?? "", response.ContentType, statusCode: response.Status);
            }
            catch (Exception ex)
            {
                app.Logger.LogError(ex, "Plugin {Plugin} endpoint {Method} /{Route} threw", pluginId, method, route);
                return Results.Json(new { error = "plugin endpoint failed" }, statusCode: 500);
            }
        });
    }
}
