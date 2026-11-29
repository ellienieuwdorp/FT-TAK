using System.Text.Json;
using System.Text.Json.Nodes;
using FrostTak.Api.Events;
using FrostTak.Api.Plugins;
using FrostTak.Application.Admin;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Plugin management REST: list (built-in defaults + uploaded bundles), .zip
/// upload and download, enable/disable, remove/re-add, per-plugin settings
/// (schema-driven; password fields are write-only) and live status. Mutating
/// routes and the bundle download require the administrator role — an uploaded
/// bundle is arbitrary server-side code.
/// </summary>
public static class PluginsEndpoints
{
    private const string SecretMask = "********";

    public static void MapPluginsEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/plugins", async (PluginHost host, CancellationToken ct) =>
            Results.Ok(await host.ListAsync(ct)));

        api.MapPost("/plugins/upload", async (
            IFormFile file, HttpContext ctx, PluginHost host, IAdminStore<AuthToken> tokens, CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            if (file.Length == 0 || file.Length > 64 * 1024 * 1024)
            {
                return Results.BadRequest(new { error = "upload a plugin .zip up to 64 MB" });
            }

            try
            {
                await using var stream = file.OpenReadStream();
                using var buffered = new MemoryStream();
                await stream.CopyToAsync(buffered, ct);
                buffered.Position = 0;
                var manifest = await host.UploadAsync(buffered, ct);
                return Results.Ok(new { installed = manifest.Id, name = manifest.Name, version = manifest.Version });
            }
            catch (InvalidDataException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).DisableAntiforgery();

        api.MapPost("/plugins/{id}/toggle", async (
            string id, HttpContext ctx, PluginHost host, IAdminStore<AuthToken> tokens, CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            // Project a DTO — the raw row carries SettingsJson (plaintext secrets).
            return await host.ToggleAsync(id, ct) is { } row
                ? Results.Ok(new { id = row.Id, enabled = row.Enabled, removed = row.Removed })
                : Results.NotFound();
        });

        api.MapPost("/plugins/{id}/restart", async (
            string id, HttpContext ctx, PluginHost host, IAdminStore<AuthToken> tokens, AuditLog audit, CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            var restarted = await host.RestartAsync(id, ct);
            if (restarted is null)
            {
                return Results.NotFound();
            }

            var (row, running, lastError) = restarted.Value;
            if (!row.Enabled || row.Removed)
            {
                return Results.Json(new { error = row.Removed ? "plugin is removed — re-add it instead" : "plugin is disabled — enable it instead" }, statusCode: 409);
            }

            audit.Record(ctx.Items["username"] as string ?? "system", "plugin.restart", id,
                running ? null : $"start failed: {lastError}");
            // Start failures land in LastError rather than throwing — surface
            // them so the UI can show FAILED instead of claiming success.
            return Results.Ok(new { id = row.Id, enabled = row.Enabled, removed = row.Removed, running, lastError });
        });

        api.MapDelete("/plugins/{id}", async (
            string id, HttpContext ctx, PluginHost host, IAdminStore<AuthToken> tokens, CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            return await host.RemoveAsync(id, ct) ? Results.Ok(new { removed = id }) : Results.NotFound();
        });

        api.MapGet("/plugins/{id}/download", async (
            string id, HttpContext ctx, PluginHost host, IAdminStore<AuthToken> tokens, CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            return await host.GetBundleAsync(id, ct) is { } bundle
                ? Results.File(bundle.Bytes, "application/zip", bundle.FileName)
                : Results.NotFound(new { error = "only uploaded plugins have a downloadable bundle" });
        });

        api.MapPost("/plugins/{id}/install", async (
            string id, HttpContext ctx, PluginHost host, IAdminStore<AuthToken> tokens, CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            return await host.InstallBuiltInAsync(id, ct) ? Results.Ok(new { installed = id }) : Results.NotFound();
        });

        api.MapGet("/plugins/{id}/settings", (string id, PluginHost host) =>
        {
            if (!host.TryGet(id, out var plugin, out _, out _))
            {
                return Results.NotFound();
            }

            var values = Parse(host.GetSettingsJson(id));
            // Secrets are write-only: mask stored password values on the way out.
            foreach (var field in plugin.Manifest.Settings.Where(f => f.Type == "password"))
            {
                if (values[field.Key] is JsonValue v && !string.IsNullOrEmpty(v.GetValue<string?>()))
                {
                    values[field.Key] = SecretMask;
                }
            }

            return Results.Ok(new { schema = plugin.Manifest.Settings, values });
        });

        api.MapPut("/plugins/{id}/settings", async (
            string id, JsonObject body, HttpContext ctx, PluginHost host, IAdminStore<AuthToken> tokens, CancellationToken ct) =>
        {
            if (!await IsAdminAsync(ctx, tokens, ct))
            {
                return Results.StatusCode(403); // not Forbid(): no auth scheme is registered, so Forbid() 500s
            }

            if (!host.TryGet(id, out var plugin, out _, out _))
            {
                return Results.NotFound();
            }

            // Merge over the stored values inside the host gate; an unchanged
            // password mask keeps the stored secret. Only schema keys are accepted.
            var saved = await host.UpdateSettingsAsync(id, stored =>
            {
                foreach (var field in plugin.Manifest.Settings)
                {
                    if (!body.TryGetPropertyValue(field.Key, out var incoming) || incoming is null)
                    {
                        continue;
                    }

                    if (field.Type == "password"
                        && incoming is JsonValue v && v.GetValue<string?>() == SecretMask)
                    {
                        continue; // untouched secret
                    }

                    stored[field.Key] = incoming.DeepClone();
                }
            }, ct);

            return saved ? Results.Ok(new { saved = id }) : Results.NotFound();
        });

        api.MapGet("/plugins/{id}/status", (string id, PluginHost host) =>
        {
            if (!host.TryGet(id, out var plugin, out var running, out var lastError))
            {
                return Results.NotFound();
            }

            object? status = null;
            try { status = plugin.GetStatus(); }
            catch (Exception ex) { lastError = ex.Message; }

            return Results.Ok(new { running, lastError, status });
        });
    }

    private static JsonObject Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static async Task<bool> IsAdminAsync(HttpContext ctx, IAdminStore<AuthToken> tokens, CancellationToken ct)
    {
        // The auth middleware stashes the resolved principal (session token or
        // API key) — prefer it so API keys pass role gates too.
        if (ctx.Items["AuthToken"] is AuthToken stashed)
        {
            return stashed.Role == "administrator";
        }

        var bearer = AuthMiddleware.ExtractBearer(ctx);
        var token = bearer is null ? null : await tokens.GetAsync(bearer, ct);
        return token?.Role == "administrator";
    }
}
