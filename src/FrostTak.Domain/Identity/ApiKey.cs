using System.Text.Json.Serialization;

namespace FrostTak.Domain.Identity;

/// <summary>
/// A long-lived programmatic credential (<c>ftk_…</c>) bound to a user. Only
/// the SHA-256 hash is stored — the plaintext key is shown once at creation.
/// The key authenticates like a session token but survives logouts, can carry
/// its own expiry, and is revocable individually. Role is never stored here:
/// it is resolved from the owning user on every request, so role edits and
/// account disables apply to live keys immediately.
/// </summary>
public sealed class ApiKey
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>First characters of the key, kept for display/identification.</summary>
    public string Prefix { get; set; } = "";

    /// <summary>Lowercase hex SHA-256 of the full key; never serialized.</summary>
    [JsonIgnore]
    public string KeyHash { get; set; } = "";

    public string UserId { get; set; } = "";
    public string Username { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }

    public bool Disabled { get; set; }
}
