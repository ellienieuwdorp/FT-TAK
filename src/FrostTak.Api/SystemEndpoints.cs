using FrostTak.Api.Events;
using FrostTak.Api.Security;
using FrostTak.Domain.Identity;

namespace FrostTak.Api;

/// <summary>
/// Server restart: the containers run with <c>restart: unless-stopped</c>, so a
/// clean exit IS a restart — docker brings the process straight back with the
/// new cert/port config. Admin-only, audited. The pending flag feeds the admin
/// banner ("restart required to apply…").
/// </summary>
public static class SystemEndpoints
{
    /// <summary>Set by config writers whose change only applies at boot.</summary>
    public static volatile bool RestartPending;

    public static void MapSystemEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/system/restart-pending", (HttpContext ctx, AcmeService acme) =>
            ctx.Items["AuthToken"] is not AuthToken { Role: "administrator" }
                ? Results.Json(new { error = "administrator required" }, statusCode: 403)
                : Results.Ok(new
                {
                    pending = RestartPending || acme.RestartPending,
                    // The aspnet base image sets this; under a bare `dotnet run`
                    // there is no supervisor, so "restart" would just stop us —
                    // the UI warns before pulling that trigger.
                    supervised = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true",
                }));

        api.MapPost("/system/restart", (HttpContext ctx, AuditLog audit, IHostApplicationLifetime lifetime) =>
        {
            if (ctx.Items["AuthToken"] is not AuthToken { Role: "administrator" } token)
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            audit.Record(token.Username, "system.restart", "server", "admin-initiated restart");
            // Answer the request first, then exit cleanly; docker restarts us.
            _ = Task.Run(async () =>
            {
                await Task.Delay(700);
                lifetime.StopApplication();
            });
            return Results.Ok(new { restarting = true });
        });
    }
}
