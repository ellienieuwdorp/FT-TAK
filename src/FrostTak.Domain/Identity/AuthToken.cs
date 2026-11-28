namespace FrostTak.Domain.Identity;

/// <summary>
/// An opaque bearer session token issued at login. <see cref="Id"/> is the token
/// value the client presents; the server resolves it to the authenticated user
/// and role until <see cref="ExpiresAt"/>.
/// </summary>
public sealed class AuthToken
{
    public string Id { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Username { get; set; } = "";
    public string Role { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}
