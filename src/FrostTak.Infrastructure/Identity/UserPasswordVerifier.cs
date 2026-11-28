using FrostTak.Application.Admin;
using FrostTak.Application.Ports;
using FrostTak.Domain.Identity;

namespace FrostTak.Infrastructure.Identity;

/// <summary>
/// <see cref="IAuthVerifier"/> over the users table: the account must exist, be
/// enabled, and have a PBKDF2 credential that matches. Mirrors the web login in
/// <c>AuthEndpoints</c> so TAK-socket <c>&lt;auth&gt;</c> and the web UI accept
/// exactly the same credentials.
/// </summary>
public sealed class UserPasswordVerifier(IAdminStore<User> users) : IAuthVerifier
{
    public async Task<bool> VerifyAsync(string username, string password, CancellationToken ct)
    {
        var all = await users.ListAsync(ct);
        var user = all.FirstOrDefault(u =>
            string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
        return user is { Enabled: true, PasswordHash: not null }
               && PasswordHasher.Verify(password, user.PasswordHash);
    }
}
