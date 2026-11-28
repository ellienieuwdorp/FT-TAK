using FrostTak.Api.Events;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Management REST for API keys (camelCase JSON). Any authenticated principal
/// manages their own keys; administrators manage everyone's and can mint keys
/// for another user. The plaintext key appears exactly once, in the create
/// response — only the SHA-256 hash is stored.
/// </summary>
public static class ApiKeyEndpoints
{
    public static void MapApiKeyEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/apikeys");

        api.MapGet("", async (HttpContext ctx, IAdminStore<ApiKey> store, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            if (caller is null)
            {
                return Results.Unauthorized();
            }

            var all = await store.ListAsync(ct);
            IReadOnlyList<ApiKey> visible = IsAdmin(caller)
                ? all
                : all.Where(k => k.UserId == caller.UserId).ToList();
            return Results.Ok(visible.OrderByDescending(k => k.CreatedAt).Select(Dto));
        });

        api.MapPost("", async (
            CreateApiKeyRequest req, HttpContext ctx, IAdminStore<ApiKey> store, IAdminStore<User> users,
            ISystemClock clock, AuditLog audit, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            if (caller is null)
            {
                return Results.Unauthorized();
            }

            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "name is required" });
            }

            // Default owner is the caller; minting for someone else is admin-only.
            var owner = await users.GetAsync(caller.UserId, ct);
            if (!string.IsNullOrWhiteSpace(req.Username)
                && !string.Equals(req.Username.Trim(), caller.Username, StringComparison.OrdinalIgnoreCase))
            {
                if (!IsAdmin(caller))
                {
                    return Results.Json(new { error = "only administrators can create keys for other users" }, statusCode: 403);
                }

                owner = (await users.ListAsync(ct)).FirstOrDefault(u =>
                    string.Equals(u.Username, req.Username.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            if (owner is null)
            {
                return Results.BadRequest(new { error = "no such user" });
            }

            if (req.ExpiresAt is { } expires && expires <= clock.UtcNow)
            {
                return Results.BadRequest(new { error = "expiration must be in the future" });
            }

            var key = ApiKeyAuth.GenerateKey();
            var record = new ApiKey
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = req.Name.Trim(),
                Prefix = key[..ApiKeyAuth.DisplayPrefixLength],
                KeyHash = ApiKeyAuth.Hash(key),
                UserId = owner.Id,
                Username = owner.Username,
                CreatedAt = clock.UtcNow,
                ExpiresAt = req.ExpiresAt,
            };
            await store.AddAsync(record, ct);

            audit.Record(caller.Username, "apikey.create", record.Name,
                $"key {record.Prefix}… for {owner.Username}");

            return Results.Ok(new
            {
                key,
                record.Id,
                record.Name,
                record.Prefix,
                record.Username,
                record.CreatedAt,
                record.ExpiresAt,
                record.LastUsedAt,
                record.Disabled,
            });
        });

        api.MapPatch("/{id}", async (
            string id, UpdateApiKeyRequest req, HttpContext ctx, IAdminStore<ApiKey> store, AuditLog audit,
            CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            var record = await store.GetAsync(id, ct);
            if (caller is null || record is null || (!IsAdmin(caller) && record.UserId != caller.UserId))
            {
                return Results.NotFound();
            }

            if (!string.IsNullOrWhiteSpace(req.Name))
            {
                record.Name = req.Name.Trim();
            }

            if (req.Disabled is { } disabled)
            {
                record.Disabled = disabled;
            }

            await store.UpdateAsync(record, ct);
            audit.Record(caller.Username, record.Disabled ? "apikey.disable" : "apikey.update",
                record.Name, $"key {record.Prefix}…");
            return Results.Ok(Dto(record));
        });

        api.MapDelete("/{id}", async (
            string id, HttpContext ctx, IAdminStore<ApiKey> store, AuditLog audit, CancellationToken ct) =>
        {
            var caller = Caller(ctx);
            var record = await store.GetAsync(id, ct);
            if (caller is null || record is null || (!IsAdmin(caller) && record.UserId != caller.UserId))
            {
                return Results.NotFound();
            }

            await store.DeleteAsync(id, ct);
            audit.Record(caller.Username, "apikey.delete", record.Name, $"key {record.Prefix}…");
            return Results.NoContent();
        });
    }

    /// <summary>The principal the auth middleware resolved (session token or API key).</summary>
    private static AuthToken? Caller(HttpContext ctx) => ctx.Items["AuthToken"] as AuthToken;

    private static bool IsAdmin(AuthToken token) => token.Role == "administrator";

    private static object Dto(ApiKey k) => new
    {
        k.Id,
        k.Name,
        k.Prefix,
        k.Username,
        k.CreatedAt,
        k.ExpiresAt,
        k.LastUsedAt,
        k.Disabled,
    };
}

public sealed record CreateApiKeyRequest(string Name, string? Username, DateTimeOffset? ExpiresAt);

public sealed record UpdateApiKeyRequest(string? Name, bool? Disabled);
