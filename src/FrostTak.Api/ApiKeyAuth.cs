using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Abstractions;
using FrostTak.Domain.Identity;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api;

/// <summary>
/// API-key credential support. A key is <c>ftk_</c> + 32 random bytes
/// (base64url) and can be presented in the <c>X-API-Key</c> header, as an
/// <c>ftk_</c>-prefixed bearer, or in the OTS <c>Authentication-Token</c>
/// header. Resolution returns a synthetic <see cref="AuthToken"/> so every
/// existing gate (native role checks, OTS <c>Items["OtsAuthToken"]</c>) works
/// unchanged; the role comes from the owning user at request time.
/// </summary>
public static class ApiKeyAuth
{
    public const string KeyPrefix = "ftk_";

    /// <summary>Visible prefix length kept on the record for identification.</summary>
    public const int DisplayPrefixLength = 12;

    // Skip the last-used write unless it is at least this stale.
    private static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(1);

    public static string GenerateKey() =>
        KeyPrefix + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    public static string Hash(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

    public static string? Extract(HttpContext ctx)
    {
        var header = ctx.Request.Headers["X-API-Key"].ToString().Trim();
        if (header.StartsWith(KeyPrefix, StringComparison.Ordinal))
        {
            return header;
        }

        var bearer = AuthMiddleware.ExtractBearer(ctx);
        if (bearer is not null && bearer.StartsWith(KeyPrefix, StringComparison.Ordinal))
        {
            return bearer;
        }

        var otsToken = ctx.Request.Headers["Authentication-Token"].ToString().Trim();
        return otsToken.StartsWith(KeyPrefix, StringComparison.Ordinal) ? otsToken : null;
    }

    /// <summary>
    /// Validates a key and returns a synthetic session token for its user, or
    /// null when the key is unknown, disabled, expired, or the user is gone.
    /// </summary>
    public static async Task<AuthToken?> ResolveAsync(IServiceProvider services, string key, CancellationToken ct)
    {
        var factory = services.GetRequiredService<IDbContextFactory<TakDbContext>>();
        var clock = services.GetRequiredService<ISystemClock>();

        await using var db = await factory.CreateDbContextAsync(ct);
        var hash = Hash(key);
        var apiKey = await db.ApiKeys.FirstOrDefaultAsync(k => k.KeyHash == hash, ct);
        if (apiKey is null || apiKey.Disabled)
        {
            return null;
        }

        if (apiKey.ExpiresAt is { } expires && expires <= clock.UtcNow)
        {
            return null;
        }

        var user = await db.Users.FindAsync([apiKey.UserId], ct);
        if (user is not { Enabled: true })
        {
            return null;
        }

        if (apiKey.LastUsedAt is null || clock.UtcNow - apiKey.LastUsedAt.Value >= LastUsedResolution)
        {
            apiKey.LastUsedAt = clock.UtcNow;
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // last-used is advisory; a concurrent write must not fail auth
            }
        }

        return new AuthToken
        {
            Id = "apikey:" + apiKey.Id,
            UserId = user.Id,
            Username = user.Username,
            Role = user.Role,
            CreatedAt = apiKey.CreatedAt,
            ExpiresAt = apiKey.ExpiresAt ?? DateTimeOffset.MaxValue,
        };
    }
}
