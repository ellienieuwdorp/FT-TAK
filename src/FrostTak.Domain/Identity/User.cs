using System.Text.Json.Serialization;

namespace FrostTak.Domain.Identity;

/// <summary>
/// A user account. Credential storage + real authentication arrive with the
/// Identity context (ASP.NET Core Identity); this is the account record admins
/// manage and that the setup wizard seeds its first administrator into.
/// </summary>
public sealed class User
{
    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    public string? DisplayName { get; set; }

    /// <summary>RBAC role: <c>administrator</c> | <c>operator</c> | <c>viewer</c>.</summary>
    public string Role { get; set; } = "operator";

    public bool Enabled { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; }

    public string? Email { get; set; }

    /// <summary>OTS-visible integer id; 0 = unassigned (backfilled lazily).</summary>
    public int IntId { get; set; }

    // Flask-Security "trackable" columns, surfaced by the OTS user serializers.
    public DateTimeOffset? LastLoginAt { get; set; }
    public string? LastLoginIp { get; set; }
    public DateTimeOffset? CurrentLoginAt { get; set; }
    public string? CurrentLoginIp { get; set; }
    public int LoginCount { get; set; }

    /// <summary>PBKDF2 credential; never serialized to clients.</summary>
    [JsonIgnore]
    public string? PasswordHash { get; set; }
}
