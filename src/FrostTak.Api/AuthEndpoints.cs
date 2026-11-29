using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Domain.Identity;
using FrostTak.Infrastructure.Identity;

namespace FrostTak.Api;

/// <summary>
/// Username/password login that mints opaque bearer tokens, the current-user
/// probe (<c>/api/me</c>, token-based), and logout. Credentials are verified
/// against the PBKDF2 hash stored on the user.
/// </summary>
public static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapPost("/auth/login", async (
            LoginRequest req, HttpContext ctx, IAdminStore<User> users, IAdminStore<AuthToken> tokens, ISystemClock clock,
            Events.AuditLog audit, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrEmpty(req.Password))
            {
                return Results.BadRequest(new { error = "username and password are required" });
            }

            var all = await users.ListAsync(ct);
            var user = all.FirstOrDefault(u =>
                string.Equals(u.Username, req.Username.Trim(), StringComparison.OrdinalIgnoreCase));

            var ip = Security.ClientIp.From(ctx);
            if (user is null || !user.Enabled || string.IsNullOrEmpty(user.PasswordHash)
                || !PasswordHasher.Verify(req.Password, user.PasswordHash))
            {
                audit.Record(req.Username.Trim(), "auth.login.failed", "web login", "invalid credentials", ip, "web");
                return Results.Json(new { error = "invalid username or password" }, statusCode: 401);
            }

            audit.Record(user.Username, "auth.login", "web login", $"role {user.Role}", ip, "web");

            // Flask-Security "trackable" parity with the OTS login path, so the
            // Security Map's login-IP columns work however the user signs in.
            user.LastLoginAt = user.CurrentLoginAt ?? clock.UtcNow;
            user.LastLoginIp = user.CurrentLoginIp;
            user.CurrentLoginAt = clock.UtcNow;
            user.CurrentLoginIp = ip;
            user.LoginCount++;
            await users.UpdateAsync(user, ct);

            var token = new AuthToken
            {
                Id = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                UserId = user.Id,
                Username = user.Username,
                Role = user.Role,
                CreatedAt = clock.UtcNow,
                ExpiresAt = clock.UtcNow.AddHours(12),
            };
            await tokens.AddAsync(token, ct);

            return Results.Ok(new
            {
                token = token.Id,
                user = new { user.Username, user.DisplayName, user.Role },
            });
        });

        api.MapPost("/auth/logout", async (HttpContext ctx, IAdminStore<AuthToken> tokens, Events.AuditLog audit, CancellationToken ct) =>
        {
            var token = AuthMiddleware.ExtractBearer(ctx);
            if (token is not null)
            {
                if (ctx.Items["username"] is string who && who.Length > 0)
                {
                    audit.Record(who, "auth.logout", "web login", null, Security.ClientIp.From(ctx), "web");
                }

                await tokens.DeleteAsync(token, ct);
            }

            return Results.NoContent();
        });

        // OAuth2 password grant — what TAK clients (iTAK/ATAK username+password,
        // esp. non-TLS) call to obtain a bearer token before streaming. Form-encoded
        // body: grant_type=password&username=&password=. Served on all listeners.
        app.MapPost("/oauth/token", async (
            HttpRequest request, IAdminStore<User> users, IAdminStore<AuthToken> tokens, ISystemClock clock,
            Events.AuditLog audit, CancellationToken ct) =>
        {
            var form = await request.ReadFormAsync(ct);
            var username = form["username"].ToString();
            var password = form["password"].ToString();

            var user = (await users.ListAsync(ct))
                .FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
            var ip = Security.ClientIp.From(request.HttpContext);
            if (user is null || !user.Enabled || string.IsNullOrEmpty(user.PasswordHash)
                || !PasswordHasher.Verify(password, user.PasswordHash))
            {
                audit.Record(string.IsNullOrWhiteSpace(username) ? "(unknown)" : username,
                    "auth.login.failed", "oauth token", "bad credentials", ip, "tak-client");
                return Results.Json(new { error = "invalid_grant", error_description = "Bad credentials" }, statusCode: 400);
            }

            audit.Record(user.Username, "auth.login", "oauth token", $"role {user.Role}", ip, "tak-client");

            var token = new AuthToken
            {
                Id = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                UserId = user.Id,
                Username = user.Username,
                Role = user.Role,
                CreatedAt = clock.UtcNow,
                ExpiresAt = clock.UtcNow.AddHours(24),
            };
            await tokens.AddAsync(token, ct);

            return Results.Json(new
            {
                access_token = token.Id,
                token_type = "Bearer",
                expires_in = 86400,
                scope = user.Role,
            });
        }).DisableAntiforgery();
    }
}

internal sealed record LoginRequest(string Username, string Password);
