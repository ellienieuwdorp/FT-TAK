using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Domain.Access;
using FrostTak.Domain.Identity;
using FrostTak.Infrastructure.Identity;

namespace FrostTak.Api.Ots;

/// <summary>
/// OTS user-management surface (/api/users, /api/user/*). Every route here is
/// roles_accepted("administrator") in OTS — anonymous and non-admin callers
/// both get the 403 envelope, never a 401. Deliberate divergences (per
/// PORTAL_API_CONTRACT.md): passwords are stored unmodified (no bleach
/// mutation) and listed users carry random, never-valid tokens instead of the
/// real ones OTS leaks.
/// </summary>
public static class OtsUserEndpoints
{
    // OTS paginate() accepts any User column as sort_by; these are the ones the
    // FT-TAK user row actually carries. Strings sort case-insensitively
    // (paginate wraps string columns in lower()).
    private static readonly Dictionary<string, Func<User, object?>> SortColumns = new(StringComparer.Ordinal)
    {
        ["id"] = u => u.IntId,
        ["username"] = u => u.Username,
        ["email"] = u => u.Email,
        ["active"] = u => u.Enabled,
        ["last_login_at"] = u => u.LastLoginAt,
        ["last_login_ip"] = u => u.LastLoginIp,
        ["current_login_at"] = u => u.CurrentLoginAt,
        ["current_login_ip"] = u => u.CurrentLoginIp,
        ["login_count"] = u => u.LoginCount,
    };

    public static void MapOtsUserEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/users", async (
            HttpContext ctx, IAdminStore<User> users, IAdminStore<Role> roles,
            IAdminStore<Group> groups, IAdminStore<OtsGroupMember> members,
            IDbContextFactory<FrostTak.Infrastructure.Persistence.TakDbContext> eudDb,
            ISystemClock clock, CancellationToken ct) =>
        {
            if (!OtsAuth.IsAdmin(OtsAuth.Token(ctx)))
            {
                return OtsJson.Forbidden();
            }

            // paginate() parses page/per_page before validating sort_by, so a
            // bad page wins over a bad sort column; OtsJson.Paginate re-parses
            // the same values identically at the end.
            var pageRaw = ctx.Request.Query["page"].ToString();
            var perPageRaw = ctx.Request.Query["per_page"].ToString();
            if ((pageRaw.Length != 0 && !int.TryParse(pageRaw, out _))
                || (perPageRaw.Length != 0 && !int.TryParse(perPageRaw, out _)))
            {
                return OtsJson.SuccessError(400, "Invalid page or per_page number");
            }

            var all = (await users.ListAsync(ct)).ToList();

            // Lazily backfill OTS integer ids for users created by the native API.
            var nextId = OtsAuth.NextIntId(all.Select(u => u.IntId));
            foreach (var user in all.Where(u => u.IntId == 0))
            {
                user.IntId = nextId++;
                await users.UpdateAsync(user, ct);
            }

            IEnumerable<User> query = all.OrderBy(u => u.IntId);
            query = Filter(ctx, query, "username", u => u.Username);
            query = Filter(ctx, query, "email", u => u.Email);

            var sortBy = ctx.Request.Query["sort_by"].ToString();
            if (sortBy.Length != 0)
            {
                if (!SortColumns.TryGetValue(sortBy, out var sortKey))
                {
                    return OtsJson.SuccessError(400, $"Invalid sort column: {sortBy}");
                }

                query = ctx.Request.Query["sort_direction"].ToString() == "desc"
                    ? query.OrderByDescending(sortKey, SortValueComparer.Instance)
                    : query.OrderBy(sortKey, SortValueComparer.Instance);
            }

            var allRoles = await roles.ListAsync(ct);
            var allGroups = await groups.ListAsync(ct);
            var allMembers = await members.ListAsync(ct);
            List<FrostTak.Infrastructure.Persistence.StoredEud> allEuds;
            await using (var db = await eudDb.CreateDbContextAsync(ct))
            {
                allEuds = await db.Euds.AsNoTracking().ToListAsync(ct);
            }

            var onlineSince = clock.UtcNow.AddMinutes(-5);
            var rows = query
                .Select(u => OtsShapes.UserToJson(
                    u, allRoles, allGroups,
                    allMembers.Where(m => m.Username == u.Username).ToList(),
                    FakeToken(),
                    OtsEudEndpoints.SerializeBoundEuds(allEuds, u.Username, u.IntId, onlineSince)))
                .ToList();

            return OtsJson.Paginate(ctx, rows);
        });

        api.MapPost("/user/add", async (
            HttpContext ctx, IAdminStore<User> users, IAdminStore<Role> roles, ISystemClock clock, CancellationToken ct) =>
        {
            if (!OtsAuth.IsAdmin(OtsAuth.Token(ctx)))
            {
                return OtsJson.Forbidden();
            }

            var (body, bodyError) = await ReadJsonObjectAsync(ctx);
            if (bodyError is not null)
            {
                return bodyError;
            }

            // OTS bleaches all three without a default: an absent, null or
            // non-string value is a TypeError → Werkzeug 500 page.
            if (!TryGetRequiredString(body!.Value, "username", out var rawUsername)
                || !TryGetRequiredString(body.Value, "password", out var password)
                || !TryGetRequiredString(body.Value, "confirm_password", out var confirmPassword))
            {
                return InternalServerErrorHtml();
            }

            var username = Bleach(rawUsername);
            if (ValidateUsername(username) is { } usernameError)
            {
                return OtsJson.SuccessError(400, usernameError);
            }

            if (password != confirmPassword)
            {
                return OtsJson.SuccessError(400, "Passwords do not match");
            }

            var roleNames = new List<string>();
            if (body.Value.TryGetProperty("roles", out var rolesProp))
            {
                switch (rolesProp.ValueKind)
                {
                    case JsonValueKind.Array:
                        foreach (var item in rolesProp.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.String)
                            {
                                return InternalServerErrorHtml(); // bleach.clean(non-str) TypeError
                            }

                            roleNames.Add(item.GetString()!);
                        }

                        break;
                    case JsonValueKind.String:
                        // OTS iterates a string roles value character by character.
                        roleNames.AddRange(rolesProp.GetString()!.Select(c => c.ToString()));
                        break;
                    case JsonValueKind.Null:
                    case JsonValueKind.False:
                        break;
                    default:
                        return InternalServerErrorHtml(); // `for role in <non-iterable>` TypeError
                }
            }

            if (roleNames.Count == 0)
            {
                roleNames.Add("user");
            }

            var allRoles = await roles.ListAsync(ct);
            var cleanedRoles = new List<string>();
            foreach (var name in roleNames)
            {
                var cleaned = Bleach(name);
                if (allRoles.All(r => r.Name != cleaned))
                {
                    return OtsJson.SuccessError(400, $"Role {cleaned} does not exist");
                }

                if (!cleanedRoles.Contains(cleaned))
                {
                    cleanedRoles.Add(cleaned);
                }
            }

            var existing = await users.ListAsync(ct);
            if (existing.Any(u => u.Username == username))
            {
                return OtsJson.SuccessError(400, $"User {username} already exists");
            }

            await users.AddAsync(new User
            {
                Id = Guid.NewGuid().ToString("N")[..12],
                Username = username,
                Role = cleanedRoles.Contains("administrator") ? "administrator" : cleanedRoles[0],
                Enabled = true,
                CreatedAt = clock.UtcNow,
                // Deliberate divergence: the typed password, not OTS's bleached one.
                PasswordHash = PasswordHasher.Hash(password),
                IntId = OtsAuth.NextIntId(existing.Select(u => u.IntId)),
            }, ct);

            return OtsJson.SuccessTrue();
        });

        api.MapPost("/user/delete", async (
            HttpContext ctx, IAdminStore<User> users, IAdminStore<AuthToken> tokens,
            IAdminStore<OtsGroupMember> members, CancellationToken ct) =>
        {
            var token = OtsAuth.Token(ctx);
            if (!OtsAuth.IsAdmin(token))
            {
                return OtsJson.Forbidden();
            }

            var (body, bodyError) = await ReadJsonObjectAsync(ctx);
            if (bodyError is not null)
            {
                return bodyError;
            }

            if (!TryGetRequiredString(body!.Value, "username", out var rawUsername))
            {
                return InternalServerErrorHtml();
            }

            var username = Bleach(rawUsername);
            if (username == token!.Username)
            {
                return OtsJson.SuccessError(400, "You can't delete your own account");
            }

            var user = (await users.ListAsync(ct)).FirstOrDefault(u => u.Username == username);
            if (user is null)
            {
                // OTS NPEs on the missing row and serializes the exception verbatim.
                return OtsJson.SuccessError(400, "Failed to delete user: 'NoneType' object has no attribute 'id'");
            }

            foreach (var m in (await members.ListAsync(ct)).Where(m => m.Username == user.Username).ToList())
            {
                await members.DeleteAsync(m.Id, ct);
            }

            await DeleteUserTokensAsync(tokens, user.Id, ct);
            await users.DeleteAsync(user.Id, ct);
            return OtsJson.SuccessTrue();
        });

        api.MapPost("/user/password/reset", async (
            HttpContext ctx, IAdminStore<User> users, IAdminStore<AuthToken> tokens, CancellationToken ct) =>
        {
            if (!OtsAuth.IsAdmin(OtsAuth.Token(ctx)))
            {
                return OtsJson.Forbidden();
            }

            var (body, bodyError) = await ReadJsonObjectAsync(ctx);
            if (bodyError is not null)
            {
                return bodyError;
            }

            if (!TryGetRequiredString(body!.Value, "username", out var rawUsername)
                || !TryGetRequiredString(body.Value, "new_password", out var newPassword))
            {
                return InternalServerErrorHtml();
            }

            var username = Bleach(rawUsername);
            if (username.Length == 0 || newPassword.Length == 0)
            {
                return OtsJson.SuccessError(400, "Please specify a username and new password");
            }

            // Length is measured on the typed password (OTS measures the
            // bleach-escaped one — same no-bleach divergence as /api/user/add).
            if (newPassword.Length < 8)
            {
                return OtsJson.SuccessError(400, "Your password must be at least 8 characters long");
            }

            if (newPassword.Contains('@') || newPassword.Contains(':'))
            {
                return OtsJson.SuccessError(400, "Passwords should not include @ or : characters");
            }

            var user = (await users.ListAsync(ct)).FirstOrDefault(u => u.Username == username);
            if (user is null)
            {
                return OtsJson.SuccessError(400, $"Could not find user {username}");
            }

            user.PasswordHash = PasswordHasher.Hash(newPassword);
            await users.UpdateAsync(user, ct);
            // OTS rotates fs_uniquifier here, invalidating every outstanding
            // token and session for the user.
            await DeleteUserTokensAsync(tokens, user.Id, ct);
            return OtsJson.SuccessTrue();
        });

        api.MapPost("/user/activate", (HttpContext ctx, IAdminStore<User> users, CancellationToken ct) =>
            SetActiveAsync(ctx, users, activate: true, ct));
        api.MapPost("/user/deactivate", (HttpContext ctx, IAdminStore<User> users, CancellationToken ct) =>
            SetActiveAsync(ctx, users, activate: false, ct));
    }

    private static async Task<IResult> SetActiveAsync(HttpContext ctx, IAdminStore<User> users, bool activate, CancellationToken ct)
    {
        if (!OtsAuth.IsAdmin(OtsAuth.Token(ctx)))
        {
            return OtsJson.Forbidden();
        }

        var (body, bodyError) = await ReadJsonObjectAsync(ctx);
        if (bodyError is not null)
        {
            return bodyError;
        }

        // OTS reads username with a '' default, so a missing key is a clean 400
        // here (unlike add/delete/reset); a present null/non-string still crashes.
        if (!TryGetStringOrDefault(body!.Value, "username", out var rawUsername))
        {
            return InternalServerErrorHtml();
        }

        var verb = activate ? "activate" : "deactivate";
        var username = Bleach(rawUsername);
        if (username.Length == 0)
        {
            return OtsJson.SuccessError(400, $"Please specify the username to {verb}");
        }

        var user = (await users.ListAsync(ct)).FirstOrDefault(u => u.Username == username);
        if (user is null)
        {
            return OtsJson.SuccessError(400, $"User {username} does not exist");
        }

        if (user.Enabled == activate)
        {
            // OTS returns this body with the implicit 200 — success:false at 200.
            return OtsJson.SuccessError(200, $"{username} is already {verb}d");
        }

        user.Enabled = activate;
        await users.UpdateAsync(user, ct);
        // Deactivation leaves tokens in place: OTS gates on user.active at auth
        // time, and the same tokens resume working after re-activation.
        return OtsJson.SuccessTrue();
    }

    // -- helpers --------------------------------------------------------------

    /// <summary>
    /// bleach.clean()'s escaping of the characters OTS cares about; the
    /// allowlisted-tag passthrough (&lt;b&gt; survives, &lt;script&gt; doesn't)
    /// is deliberately not replicated.
    /// </summary>
    private static string Bleach(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>
    /// A token-shaped random value for GET /api/users rows. OTS leaks a real,
    /// fully valid login token per listed user; ours is never persisted and
    /// never authenticates.
    /// </summary>
    private static string FakeToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// FST UsernameUtil.validate with the OTS overrides, applied to the
    /// already-escaped username: empty passes outright; the bleach round-trip
    /// check rejects whitespace padding and any &amp;/&lt;/&gt; the first
    /// escape introduced; then the character-class and NFKD length rules.
    /// </summary>
    private static string? ValidateUsername(string username)
    {
        if (username.Length == 0)
        {
            return null; // an empty-string username is creatable in OTS
        }

        if (username != username.Trim() || username.AsSpan().IndexOfAny('&', '<', '>') >= 0)
        {
            return "Username contains illegal characters";
        }

        foreach (var rune in username.EnumerateRunes())
        {
            if (!Rune.IsLetter(rune) && !Rune.IsNumber(rune) && rune.Value != '_' && rune.Value != '.')
            {
                return "Username can contain only letters, numbers, underscores, and periods";
            }
        }

        if (username.Normalize(NormalizationForm.FormKD).Length is < 1 or > 32)
        {
            return "Username must be at least 1 characters and less than 32 characters";
        }

        return null;
    }

    /// <summary>
    /// Flask's request.json semantics: no JSON Content-Type → Werkzeug 415
    /// page, malformed JSON → Werkzeug 400 page, a JSON body that is not an
    /// object → 500 (OTS calls .get on it).
    /// </summary>
    private static async Task<(JsonElement? Body, IResult? Error)> ReadJsonObjectAsync(HttpContext ctx)
    {
        if (!ctx.Request.HasJsonContentType())
        {
            return (null, WerkzeugHtml(415, "Unsupported Media Type",
                "Did not attempt to load JSON data because the request Content-Type was not 'application/json'."));
        }

        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ctx.RequestAborted);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? (doc.RootElement.Clone(), null)
                : (null, InternalServerErrorHtml());
        }
        catch (JsonException)
        {
            return (null, WerkzeugHtml(400, "Bad Request",
                "The browser (or proxy) sent a request that this server could not understand."));
        }
    }

    /// <summary>request.json.get(key) + bleach: false (OTS 500) unless a string value is present.</summary>
    private static bool TryGetRequiredString(JsonElement body, string key, out string value)
    {
        if (body.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString()!;
            return true;
        }

        value = "";
        return false;
    }

    /// <summary>request.json.get(key, ""): absent falls back to ""; present null/non-string is still OTS's 500.</summary>
    private static bool TryGetStringOrDefault(JsonElement body, string key, out string value)
    {
        if (!body.TryGetProperty(key, out var prop))
        {
            value = "";
            return true;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            value = prop.GetString()!;
            return true;
        }

        value = "";
        return false;
    }

    private static IEnumerable<User> Filter(HttpContext ctx, IEnumerable<User> query, string field, Func<User, string?> get)
    {
        var arg = ctx.Request.Query[field].ToString();
        if (arg.Length == 0)
        {
            return query;
        }

        // search() HTML-escapes the FILTER VALUE only, then matches exactly.
        var cleaned = Bleach(arg);
        return query.Where(u => get(u) == cleaned);
    }

    private static async Task DeleteUserTokensAsync(IAdminStore<AuthToken> tokens, string userId, CancellationToken ct)
    {
        foreach (var token in (await tokens.ListAsync(ct)).Where(t => t.UserId == userId).ToList())
        {
            await tokens.DeleteAsync(token.Id, ct);
        }
    }

    private static IResult InternalServerErrorHtml() =>
        WerkzeugHtml(500, "Internal Server Error",
            "The server encountered an internal error and was unable to complete your request. "
            + "Either the server is overloaded or there is an error in the application.");

    private static IResult WerkzeugHtml(int status, string title, string message) =>
        Results.Content(
            $"<!doctype html>\n<html lang=en>\n<title>{status} {title}</title>\n<h1>{title}</h1>\n<p>{message}</p>\n",
            "text/html; charset=utf-8",
            statusCode: status);

    /// <summary>Boxed-value comparer for sort_by: strings per lower(), nulls first, the rest natively.</summary>
    private sealed class SortValueComparer : IComparer<object?>
    {
        public static readonly SortValueComparer Instance = new();

        public int Compare(object? x, object? y)
        {
            if (x is null || y is null)
            {
                return x is null ? (y is null ? 0 : -1) : 1;
            }

            if (x is string a && y is string b)
            {
                return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            }

            return Comparer<object>.Default.Compare(x, y);
        }
    }
}
