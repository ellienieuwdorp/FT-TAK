using System.Security.Cryptography;
using FrostTak.Application.Admin;
using FrostTak.Domain.Settings;

namespace FrostTak.Api.Security;

/// <summary>
/// The tile-access token: a server-wide secret that locks the otherwise-public
/// Map Studio tile + descriptor routes to devices that carry it (embedded in the
/// ATAK import link as <c>?key=…</c>). Empty = tiles are open (no gating).
///
/// The gate in <see cref="AuthMiddleware"/> runs on EVERY tile request, so the
/// current value is held in memory (a volatile field) and the database
/// (<see cref="ServerSetting"/> row <c>tile_token</c>) is only the persistence
/// store, loaded once at startup and written on change — never read per request.
/// </summary>
public sealed class TileTokenService(IAdminStore<ServerSetting> store)
{
    private const string Key = "tile_token";
    private volatile string _current = "";

    /// <summary>The live token, or "" when tiles are open. Hot-path safe.</summary>
    public string Current => _current;

    public bool Enabled => _current.Length > 0;

    /// <summary>Load the persisted token into memory. Called once at startup.</summary>
    public async Task InitAsync(CancellationToken ct = default)
    {
        var row = await store.GetAsync(Key, ct);
        _current = row?.Value ?? "";
    }

    /// <summary>Mint a fresh token (128-bit, hex so it's URL-safe), persist + cache it.</summary>
    public async Task<string> RegenerateAsync(CancellationToken ct = default)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        await UpsertAsync(token, ct);
        _current = token;
        return token;
    }

    /// <summary>Clear the token — tiles become open again.</summary>
    public async Task ClearAsync(CancellationToken ct = default)
    {
        await store.DeleteAsync(Key, ct);
        _current = "";
    }

    private async Task UpsertAsync(string value, CancellationToken ct)
    {
        if (await store.GetAsync(Key, ct) is { } existing)
        {
            existing.Value = value;
            await store.UpdateAsync(existing, ct);
        }
        else
        {
            await store.AddAsync(new ServerSetting { Id = Key, Value = value }, ct);
        }
    }
}
