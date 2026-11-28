using FrostTak.Application.Admin;
using FrostTak.Domain.Identity;

namespace FrostTak.Api.Ots;

/// <summary>
/// Identity helpers for OTS endpoints. The auth middleware stashes a valid
/// token in <c>HttpContext.Items["OtsAuthToken"]</c> without short-circuiting,
/// so each route enforces its own gate (401 via <see cref="OtsJson.Unauthenticated"/>,
/// 403 via <see cref="OtsJson.Forbidden"/> — role-gated routes answer anonymous
/// callers with 403, matching Flask-Security).
/// </summary>
public static class OtsAuth
{
    public static AuthToken? Token(HttpContext ctx) => ctx.Items["OtsAuthToken"] as AuthToken;

    public static async Task<User?> UserAsync(HttpContext ctx, IAdminStore<User> users, CancellationToken ct)
    {
        var token = Token(ctx);
        return token is null ? null : await users.GetAsync(token.UserId, ct);
    }

    public static bool IsAdmin(AuthToken? token) => token?.Role == "administrator";

    /// <summary>
    /// Next OTS integer id: max existing + 1 (min 1). Callers assign on create
    /// and lazily backfill rows still holding the unassigned 0.
    /// </summary>
    public static int NextIntId(IEnumerable<int> existing)
    {
        var max = 0;
        foreach (var id in existing)
        {
            if (id > max)
            {
                max = id;
            }
        }

        return max + 1;
    }
}
