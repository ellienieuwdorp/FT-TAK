using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Admin;
using FrostTak.Domain.Access;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api.Security;

/// <summary>
/// Resolves the GROUP (team) memberships of a calling TAK device — shared by the
/// device-profile and data-package sync endpoints so both scope by the same
/// identity rules. Groups are people-groups from Access Control, NOT routing
/// channels. Identity precedence: mTLS client-cert CN (CN == username by the
/// enrollment invariant) → HTTP Basic username → the EUD's recorded owner via
/// <c>clientUid</c>. An unknown caller belongs to no group.
/// </summary>
public static class CallerGroups
{
    /// <summary>
    /// The calling device's username by the identity precedence above (cert CN
    /// → Basic username → EUD owner), or null for an unknown caller.
    /// </summary>
    public static async Task<string?> ResolveUsernameAsync(
        HttpContext ctx, IDbContextFactory<TakDbContext> dbf, string? clientUid, CancellationToken ct)
    {
        var user = ctx.Connection.ClientCertificate?.GetNameInfo(X509NameType.SimpleName, false);

        if (string.IsNullOrEmpty(user))
        {
            user = BasicUsername(ctx);
        }

        if (string.IsNullOrEmpty(user) && !string.IsNullOrEmpty(clientUid))
        {
            await using var db = await dbf.CreateDbContextAsync(ct);
            user = (await db.Euds.FirstOrDefaultAsync(e => e.Uid == clientUid, ct))?.Username;
        }

        return string.IsNullOrEmpty(user) ? null : user;
    }

    /// <summary>The HTTP Basic username, or null (no/invalid header). Unverified.</summary>
    public static string? BasicUsername(HttpContext ctx) => BasicCredentials(ctx)?.Username;

    /// <summary>
    /// The HTTP Basic credential pair, or null. NOT verified here — read-only
    /// identity scoping trusts the username as-is (the data it gates is also
    /// reachable per-user), but any mutating route must verify the password.
    /// </summary>
    public static (string Username, string Password)? BasicCredentials(HttpContext ctx)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header["Basic ".Length..].Trim()));
            var sep = decoded.IndexOf(':');
            return sep > 0 ? (decoded[..sep], decoded[(sep + 1)..]) : null;
        }
        catch (FormatException)
        {
            return null; // malformed header — anonymous
        }
    }

    public static async Task<HashSet<string>> ResolveAsync(
        HttpContext ctx, IAdminStore<GroupMember> groupMembers,
        IDbContextFactory<TakDbContext> dbf, string? clientUid, CancellationToken ct)
    {
        var user = await ResolveUsernameAsync(ctx, dbf, clientUid, ct);

        if (string.IsNullOrEmpty(user))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return (await groupMembers.ListAsync(ct))
            .Where(m => string.Equals(m.Username, user, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.GroupName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True when an item scoped to <paramref name="assignedGroups"/> is visible
    /// to a caller in <paramref name="callerGroups"/>: an empty scope is public;
    /// otherwise the caller must share at least one group.
    /// </summary>
    public static bool CanSee(IReadOnlyCollection<string> assignedGroups, IReadOnlySet<string> callerGroups) =>
        assignedGroups.Count == 0 || assignedGroups.Any(callerGroups.Contains);
}
