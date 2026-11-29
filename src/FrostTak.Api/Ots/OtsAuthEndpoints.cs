using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Presence;
using FrostTak.Domain.Access;
using FrostTak.Domain.Identity;
using FrostTak.Infrastructure.Identity;

namespace FrostTak.Api.Ots;

/// <summary>
/// OTS login-session surface (/api/login GET+POST) plus the authenticated
/// probes /api/me and /api/status. All bodies are exact-key dictionaries in
/// the Flask-Security envelope / OTS shapes. /api/login is on the middleware's
/// public allowlist, so these handlers resolve the caller's token themselves;
/// /api/me and /api/status read the token the middleware stashed.
/// </summary>
public static class OtsAuthEndpoints
{
    private const string GenericAuthFailed = "Authentication failed - identity or password/passcode invalid";
    private const string UserDoesNotExist = "Specified user does not exist";

    public static void MapOtsAuthEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapPost("/login", async (
            HttpContext ctx, IAdminStore<User> users, IAdminStore<AuthToken> tokens, ISystemClock clock,
            FrostTak.Api.Events.AuditLog audit, CancellationToken ct) =>
        {
            OtsLoginFields fields;
            try
            {
                fields = await ReadLoginFieldsAsync(ctx.Request, ct);
            }
            catch (JsonException)
            {
                // Flask surfaces werkzeug's HTML 400 for malformed JSON; we
                // stay in the JSON envelope with the generic failure.
                return LoginFailure(GenericAuthFailed);
            }

            // Flask-Login resolves credentials even on the login view: a caller
            // already holding a valid token is rejected before validation.
            if (await ResolveCallerTokenAsync(ctx, fields.AuthToken, tokens, clock, ct) is not null)
            {
                return OtsJson.Envelope(400, new Dictionary<string, object?>
                {
                    ["errors"] = new List<object?> { "You can only access this endpoint when not logged in." },
                });
            }

            var username = fields.Username?.Trim();
            var email = fields.Email?.Trim();
            if (string.IsNullOrEmpty(fields.Password))
            {
                return LoginFailure(GenericAuthFailed);
            }

            // Password present but no identity field at all — the one login
            // error Flask-Security does NOT squash into the generic message.
            if (string.IsNullOrEmpty(username) && string.IsNullOrEmpty(email))
            {
                return LoginFailure(UserDoesNotExist);
            }

            // Email takes precedence over username; both lookups case-insensitive.
            var all = await users.ListAsync(ct);
            var user = !string.IsNullOrEmpty(email)
                ? all.FirstOrDefault(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase))
                : all.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));

            var ip = Security.ClientIp.From(ctx);
            if (user is null || !user.Enabled || string.IsNullOrEmpty(user.PasswordHash)
                || !PasswordHasher.Verify(fields.Password, user.PasswordHash))
            {
                audit.Record(username ?? email ?? "(unknown)", "auth.login.failed", "ots login", "invalid credentials", ip, "web");
                return LoginFailure(GenericAuthFailed);
            }

            audit.Record(user.Username, "auth.login", "ots login", $"role {user.Role}", ip, "web");

            var now = clock.UtcNow;
            var token = new AuthToken
            {
                Id = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                UserId = user.Id,
                Username = user.Username,
                Role = user.Role,
                CreatedAt = now,
                ExpiresAt = now.AddDays(36500), // OTS tokens never expire.
            };
            await tokens.AddAsync(token, ct);

            // Flask-Security "trackable" bookkeeping.
            user.LastLoginAt = user.CurrentLoginAt ?? now;
            user.LastLoginIp = user.CurrentLoginIp;
            user.CurrentLoginAt = now;
            // XFF-resolved: the raw socket is nginx's address behind the proxy chain.
            user.CurrentLoginIp = ip;
            user.LoginCount++;
            await users.UpdateAsync(user, ct);

            // user payload is {} unless the include_auth_token query KEY is
            // present (any value, including empty).
            var userPayload = new Dictionary<string, object?>();
            if (ctx.Request.Query.ContainsKey("include_auth_token"))
            {
                userPayload["authentication_token"] = token.Id;
            }

            return OtsJson.Envelope(200, new Dictionary<string, object?>
            {
                ["csrf_token"] = NewCsrfToken(),
                ["tf_required"] = false,
                ["user"] = userPayload,
            });
        }).DisableAntiforgery();

        // The portal's dormant get_csrf_token parses response.csrf_token here.
        // Authenticated callers additionally get the empty user object.
        api.MapGet("/login", async (
            HttpContext ctx, IAdminStore<AuthToken> tokens, ISystemClock clock, CancellationToken ct) =>
        {
            var payload = new Dictionary<string, object?>();
            if (await ResolveCallerTokenAsync(ctx, null, tokens, clock, ct) is not null)
            {
                payload["user"] = new Dictionary<string, object?>();
            }

            payload["csrf_token"] = NewCsrfToken();
            payload["identity_attributes"] = new List<object?> { "email", "username" };
            return OtsJson.Envelope(200, payload);
        });

        // Bare User.to_json(), no envelope. Deliberate divergence: OTS mints a
        // fresh signed token every call; we return the caller's current opaque one.
        api.MapGet("/me", async (
            HttpContext ctx, IAdminStore<User> users, IAdminStore<Role> roles,
            IAdminStore<Group> groups, IAdminStore<OtsGroupMember> members,
            IDbContextFactory<FrostTak.Infrastructure.Persistence.TakDbContext> euds,
            ISystemClock clock, CancellationToken ct) =>
        {
            var token = OtsAuth.Token(ctx);
            if (token is null)
            {
                return OtsJson.Unauthenticated();
            }

            var user = await users.GetAsync(token.UserId, ct);
            if (user is null)
            {
                return OtsJson.Unauthenticated();
            }

            if (user.IntId == 0)
            {
                user.IntId = OtsAuth.NextIntId((await users.ListAsync(ct)).Select(u => u.IntId));
                await users.UpdateAsync(user, ct);
            }

            var memberships = (await members.ListAsync(ct))
                .Where(m => string.Equals(m.Username, user.Username, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var allGroups = await groups.ListAsync(ct);
            var memberGroups = allGroups
                .Where(g => memberships.Any(m => string.Equals(m.GroupName, g.Name, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            foreach (var g in memberGroups.Where(g => g.IntId == 0))
            {
                g.IntId = OtsAuth.NextIntId(allGroups.Select(x => x.IntId));
                await groups.UpdateAsync(g, ct);
            }

            return Results.Json(OtsShapes.UserToJson(
                user, await roles.ListAsync(ct), memberGroups, memberships, token.Id,
                await OtsEudEndpoints.BoundEudRowsAsync(euds, clock, user.Username, user.IntId, ct)));
        });

        api.MapGet("/status", async (
            HttpContext ctx,
            IQueryHandler<GetOnlineEudsQuery, IReadOnlyList<Domain.Presence.Eud>> onlineEuds,
            CancellationToken ct) =>
        {
            if (OtsAuth.Token(ctx) is null)
            {
                return OtsJson.Unauthenticated();
            }

            var proc = Process.GetCurrentProcess();
            var nowUtc = DateTime.UtcNow;
            var systemUptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
            var startUtc = proc.StartTime.ToUniversalTime();

            var gcInfo = GC.GetGCMemoryInfo();
            var memTotal = gcInfo.TotalAvailableMemoryBytes;
            var memUsed = Environment.WorkingSet;
            var memFree = Math.Max(0, memTotal - memUsed);
            var memPercent = memTotal > 0 ? Math.Round(memUsed * 100.0 / memTotal, 1) : 0.0;

            long diskTotal = 0, diskUsed = 0, diskFree = 0;
            var diskPercent = 0.0;
            try
            {
                var drive = new DriveInfo(Path.GetPathRoot(AppContext.BaseDirectory) ?? "/");
                diskTotal = drive.TotalSize;
                diskFree = drive.AvailableFreeSpace;
                diskUsed = diskTotal - drive.TotalFreeSpace;
                diskPercent = diskTotal > 0 ? Math.Round(diskUsed * 100.0 / diskTotal, 1) : 0.0;
            }
            catch (Exception)
            {
                // Unreadable drive — keep the type-correct zeros.
            }

            return Results.Json(new Dictionary<string, object?>
            {
                ["online_euds"] = (await onlineEuds.HandleAsync(new GetOnlineEudsQuery(), ct)).Count,
                ["system_boot_time"] = StatusDate(nowUtc - systemUptime),
                ["system_uptime"] = systemUptime.TotalSeconds,
                ["ots_start_time"] = StatusDate(startUtc),
                ["ots_uptime"] = (nowUtc - startUtc).TotalSeconds,
                ["cpu_time"] = new Dictionary<string, object?>
                {
                    ["user"] = proc.UserProcessorTime.TotalSeconds,
                    ["system"] = proc.PrivilegedProcessorTime.TotalSeconds,
                    ["idle"] = 0.0,
                },
                ["cpu_percent"] = 0.0, // OTS's first sample is 0.0 too.
                ["load_avg"] = new List<object?> { 0.0, 0.0, 0.0 },
                ["memory"] = new Dictionary<string, object?>
                {
                    ["total"] = memTotal,
                    ["available"] = memFree,
                    ["used"] = memUsed,
                    ["free"] = memFree,
                    ["percent"] = memPercent,
                },
                ["disk_usage"] = new Dictionary<string, object?>
                {
                    ["total"] = diskTotal,
                    ["used"] = diskUsed,
                    ["free"] = diskFree,
                    ["percent"] = diskPercent,
                },
                ["ots_version"] = "1.8.3",
                ["uname"] = new Dictionary<string, object?>
                {
                    ["system"] = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "Darwin" : "Linux",
                    ["node"] = Environment.MachineName,
                    ["release"] = Environment.OSVersion.Version.ToString(),
                    ["version"] = RuntimeInformation.OSDescription,
                    ["machine"] = RuntimeInformation.OSArchitecture switch
                    {
                        Architecture.X64 => "x86_64",
                        Architecture.X86 => "i686",
                        Architecture.Arm64 => "aarch64",
                        Architecture.Arm => "armv7l",
                        var a => a.ToString().ToLowerInvariant(),
                    },
                },
                // OTS's documented non-Linux / parse-failure fallback.
                ["os_release"] = new Dictionary<string, object?>
                {
                    ["NAME"] = null,
                    ["PRETTY_NAME"] = null,
                    ["VERSION"] = null,
                    ["VERSION_CODENAME"] = null,
                },
                ["python_version"] = "3.12.3",
            });
        });
    }

    /// <summary>JSON body when Content-Type is JSON and non-empty, else form fields.</summary>
    private static async Task<OtsLoginFields> ReadLoginFieldsAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.HasJsonContentType() && (request.ContentLength ?? 1) > 0)
        {
            using var doc = await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new OtsLoginFields(null, null, null, null);
            }

            return new OtsLoginFields(
                ReadString(doc.RootElement, "username"),
                ReadString(doc.RootElement, "email"),
                ReadString(doc.RootElement, "password"),
                ReadString(doc.RootElement, "auth_token"));
        }

        if (request.HasFormContentType)
        {
            var form = await request.ReadFormAsync(ct);
            return new OtsLoginFields(
                form["username"].ToString(),
                form["email"].ToString(),
                form["password"].ToString(),
                null);
        }

        return new OtsLoginFields(null, null, null, null);
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    /// <summary>
    /// The caller's live token, honouring OTS precedence: JSON-body
    /// <c>auth_token</c>, then query param / header via the middleware helper.
    /// </summary>
    private static async Task<AuthToken?> ResolveCallerTokenAsync(
        HttpContext ctx, string? bodyToken, IAdminStore<AuthToken> tokens, ISystemClock clock, CancellationToken ct)
    {
        var presented = string.IsNullOrEmpty(bodyToken) ? AuthMiddleware.ExtractOtsToken(ctx) : bodyToken;
        if (presented is null)
        {
            return null;
        }

        var found = await tokens.GetAsync(presented, ct);
        return found is not null && found.ExpiresAt > clock.UtcNow ? found : null;
    }

    private static IResult LoginFailure(string message) =>
        OtsJson.Envelope(400, new Dictionary<string, object?>
        {
            ["field_errors"] = new Dictionary<string, object?> { [""] = new List<object?> { message } },
            ["errors"] = new List<object?> { message },
        });

    /// <summary>Opaque 64-hex string; never validated (OTS runs with CSRF disabled).</summary>
    private static string NewCsrfToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    private static string StatusDate(DateTime utc) =>
        utc.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

internal sealed record OtsLoginFields(string? Username, string? Email, string? Password, string? AuthToken);
