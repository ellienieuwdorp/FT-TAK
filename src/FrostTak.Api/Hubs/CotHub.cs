using Microsoft.AspNetCore.SignalR;
using FrostTak.Api.Realtime;
using FrostTak.Api.Security;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Domain.Identity;

namespace FrostTak.Api.Hubs;

/// <summary>
/// Realtime channel to the web TAK client. The server pushes <c>cot</c> frames
/// (new events), <c>event</c> records (operational feed, authenticated users)
/// and <c>audit</c> records (admin actions, administrators only); the map
/// subscribes on load. Mirrors the FT-ESS <c>EnergyHub</c> at <c>/hub/energy</c>.
///
/// Connections authenticate with the same opaque bearer the REST API uses —
/// SignalR delivers it as the <c>access_token</c> query parameter (websockets)
/// or the Authorization header (negotiate/long-poll). The resolved identity
/// fixes the connection's channel visibility in <see cref="WebCotSubscribers"/>
/// (RBAC-scoped <c>cot</c> frames); an unauthenticated connection is anonymous:
/// __ANON__-lane frames only, no event/audit feeds.
/// </summary>
public sealed class CotHub(
    WebCotSubscribers subscribers,
    IChannelRouting routing,
    IAdminStore<AuthToken> tokens,
    IAdminStore<User> users,
    ISystemClock clock) : Hub
{
    /// <summary>SignalR group for any connection with a valid signed-in user.</summary>
    public const string AuthenticatedGroup = "authenticated";

    /// <summary>SignalR group for connections whose user holds the administrator role.</summary>
    public const string AdminsGroup = "admins";

    public override async Task OnConnectedAsync()
    {
        var (username, isAdmin) = await ResolveCallerAsync();
        subscribers.Set(Context.ConnectionId,
            new WebCotSubscriber(username, isAdmin, WebChannelScope.VisibleChannels(routing, username)));

        if (username is not null)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, AuthenticatedGroup);
            if (isAdmin)
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, AdminsGroup);
            }
        }

        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        subscribers.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    // Same validation the REST middleware applies: token exists, unexpired, and
    // the account is still enabled with its CURRENT role (a deactivated user's
    // live map session gains nothing from a stale token).
    private async Task<(string? Username, bool IsAdmin)> ResolveCallerAsync()
    {
        var http = Context.GetHttpContext();
        if (http is null)
        {
            return (null, false);
        }

        var raw = http.Request.Query["access_token"].ToString();
        if (raw.Length == 0)
        {
            raw = AuthMiddleware.ExtractBearer(http) ?? http.Request.Headers["Authentication-Token"].ToString();
        }

        if (string.IsNullOrEmpty(raw))
        {
            return (null, false);
        }

        var token = await tokens.GetAsync(raw, Context.ConnectionAborted);
        if (token is null || token.ExpiresAt <= clock.UtcNow)
        {
            return (null, false);
        }

        var user = await users.GetAsync(token.UserId, Context.ConnectionAborted);
        if (user is not { Enabled: true })
        {
            return (null, false);
        }

        return (token.Username, string.Equals(user.Role, "administrator", StringComparison.OrdinalIgnoreCase));
    }
}
