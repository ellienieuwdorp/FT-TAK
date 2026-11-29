using FrostTak.Api.Security;
using FrostTak.Application.Abstractions;
using FrostTak.Application.Admin;
using FrostTak.Domain.Access;

namespace FrostTak.Api;

/// <summary>
/// Channel (group) management + per-user IN/OUT subscriptions — the admin side
/// of the TAK channels model. Channels reuse the existing <see cref="Group"/>
/// store; subscriptions are <see cref="UserChannel"/> rows. Changing a
/// subscription refreshes the in-memory routing so fan-out reflects it live.
/// </summary>
public static class ChannelEndpoints
{
    public static void MapChannelEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // Channels the caller actually routes on — the operator map's filter
        // list. ALWAYS scoped to the caller's own subscriptions (IN ∪ OUT plus
        // the shared __ANON__ lane), administrators included: the admin ROLE
        // manages channels but grants an admin's own session no extra feed
        // visibility. The full catalogue for management UIs is /channels/all.
        api.MapGet("/channels", async (
            HttpContext ctx, IAdminStore<Group> groups, IChannelRouting routing, CancellationToken ct) =>
        {
            var all = (await groups.ListAsync(ct))
                .Select(g => new { id = g.Id, name = g.Name, description = g.Description, type = g.Type });

            // Native /api routes stash the validated token under "AuthToken".
            var token = ctx.Items["AuthToken"] as Domain.Identity.AuthToken;
            var set = routing.Resolve(token?.Username);
            var mine = set.In.Concat(set.Out).ToHashSet(StringComparer.OrdinalIgnoreCase);
            mine.Add(ChannelRoutingService.Anon);
            return Results.Ok(all.Where(c => mine.Contains(c.name)));
        });

        // Full channel catalogue for MANAGEMENT surfaces (Access Control,
        // geofence alert wiring) — administrator only; this is the one place
        // the role legitimately sees channels it holds no grants on.
        api.MapGet("/channels/all", async (
            HttpContext ctx, IAdminStore<Group> groups, CancellationToken ct) =>
        {
            if ((ctx.Items["AuthToken"] as Domain.Identity.AuthToken)?.Role != "administrator")
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            return Results.Ok((await groups.ListAsync(ct))
                .Select(g => new { id = g.Id, name = g.Name, description = g.Description, type = g.Type }));
        });

        api.MapPost("/channels", async (ChannelRequest req, IAdminStore<Group> groups, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "name is required" });
            }

            var name = req.Name.Trim();
            if ((await groups.ListAsync(ct)).Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                return Results.Conflict(new { error = "channel already exists" });
            }

            var group = new Group { Id = name, Name = name, Description = req.Description, Type = "channel" };
            await groups.AddAsync(group, ct);
            return Results.Ok(group);
        });

        api.MapDelete("/channels/{name}", async (
            string name, IAdminStore<Group> groups, IAdminStore<UserChannel> subs,
            IAdminStore<GroupChannel> groupChannels, IAdminStore<DeviceChannelMute> deviceMutes,
            IChannelRouting routing, CancellationToken ct) =>
        {
            if (string.Equals(name, ChannelRoutingService.Anon, StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { error = "the default channel cannot be deleted" });
            }

            await groups.DeleteAsync(name, ct);
            foreach (var s in (await subs.ListAsync(ct)).Where(s => string.Equals(s.Channel, name, StringComparison.OrdinalIgnoreCase)))
            {
                await subs.DeleteAsync(s.Id, ct);
            }

            // Group (team) grants referencing the channel must go too — otherwise
            // routing keeps delivering it to the group's members via a dangling
            // GroupChannel row that outlives the deleted channel.
            foreach (var gc in (await groupChannels.ListAsync(ct)).Where(g => string.Equals(g.Channel, name, StringComparison.OrdinalIgnoreCase)))
            {
                await groupChannels.DeleteAsync(gc.Id, ct);
            }

            // Device tuning overlays on the channel die with it on every device.
            foreach (var m in (await deviceMutes.ListAsync(ct)).Where(m => string.Equals(m.Channel, name, StringComparison.OrdinalIgnoreCase)))
            {
                await deviceMutes.DeleteAsync(m.Id, ct);
            }

            await routing.RefreshAsync(ct);
            return Results.Ok(new { deleted = name });
        });

        // The CALLER's effective channel set — direct user_channels grants
        // UNION group-derived grants, assembled by the exact same helper the
        // Marti groups handlers use (MartiEndpoints.LoadChannelGrantsAsync),
        // so the web tuner and the device channel selector can never disagree
        // about what the user holds. Any signed-in user; admins see their OWN
        // grants like everyone else (the role adds no feed visibility).
        api.MapGet("/channels/mine", async (
            HttpContext ctx,
            IAdminStore<UserChannel> subs,
            IAdminStore<DeviceChannelMute> deviceMutes,
            IAdminStore<Domain.Access.GroupMember> groupMembers,
            IAdminStore<Domain.Access.GroupChannel> groupChannels,
            CancellationToken ct) =>
        {
            if (ctx.Items["username"] is not string username || username.Length == 0)
            {
                return Results.StatusCode(401);
            }

            // mutedIn/mutedOut reflect the "web" pseudo-device's overlay — one
            // tuning shared by all of this user's browser sessions, separate
            // from every EUD's own overlay.
            var (publish, receive, overlay) = await MartiEndpoints.LoadChannelGrantsAsync(
                username, DeviceChannelMute.WebDevice, subs, deviceMutes, groupMembers, groupChannels, ct);

            // Per-direction __ANON__ fallback, same rule as Marti groups/all
            // and the routing table: a direction with NO assigned channels
            // rides the unscoped broadcast lane instead. Overlay-derived
            // Active like groups/all, so a muted fallback reads back muted.
            var anonFallback = publish.Count == 0 || receive.Count == 0;
            overlay.TryGetValue(ChannelRoutingService.Anon, out var anonOv);
            if (publish.Count == 0)
            {
                publish[ChannelRoutingService.Anon] = new MartiEndpoints.ChannelGrant(!anonOv.Out, null);
            }

            if (receive.Count == 0)
            {
                receive[ChannelRoutingService.Anon] = new MartiEndpoints.ChannelGrant(!anonOv.In, null);
            }

            var channels = publish.Keys.Union(receive.Keys, StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .Select(n =>
                {
                    publish.TryGetValue(n, out var p);
                    receive.TryGetValue(n, out var r);
                    var row = r?.Row ?? p?.Row;
                    // A backing row is a direct subscription; a group-inherited
                    // grant has none. The __ANON__ fallback (no row either) is
                    // the user's own unscoped lane, not a group inheritance.
                    var direct = string.Equals(n, ChannelRoutingService.Anon, StringComparison.OrdinalIgnoreCase)
                                 || row is not null;
                    return new
                    {
                        channel = n,
                        canIn = r is not null,
                        canOut = p is not null,
                        mutedIn = r is not null && !r.Active,
                        mutedOut = p is not null && !p.Active,
                        source = direct ? "direct" : "group",
                    };
                })
                .ToList();

            return Results.Ok(new { anonFallback, channels });
        });

        // Self-service tuning: flip the caller's own "web" pseudo-device mute
        // overlay on a channel they hold (directly or via a group). Web and
        // device state are intentionally SEPARATE per-device overlays: tuning
        // out here silences only the web view (every browser session of this
        // user), never the user's devices — and a device-side deselect leaves
        // the web map live. Toggles go through the exact ApplyToggleAsync the
        // Marti device selector uses, just keyed to the "web" device. Web "in"
        // = receiving = Marti direction OUT (MutedIn); web "out" = sending =
        // Marti direction IN (MutedOut). NOT admin-gated (AuthMiddleware
        // exempts /channels/mine from the channel admin-write prefix): it only
        // ever edits the caller's own overlay.
        api.MapPut("/channels/mine/{channel}", async (
            string channel, TuneRequest? req, HttpContext ctx,
            IAdminStore<UserChannel> subs,
            IAdminStore<DeviceChannelMute> deviceMutes,
            IAdminStore<Domain.Access.GroupMember> groupMembers,
            IAdminStore<Domain.Access.GroupChannel> groupChannels,
            IChannelRouting routing, Events.AuditLog audit, CancellationToken ct) =>
        {
            if (ctx.Items["username"] is not string username || username.Length == 0)
            {
                return Results.StatusCode(401);
            }

            if (req is null || (req.In is null && req.Out is null))
            {
                return Results.BadRequest(new { error = "at least one of in/out is required" });
            }

            var (publish, receive, _) = await MartiEndpoints.LoadChannelGrantsAsync(
                username, DeviceChannelMute.WebDevice, subs, deviceMutes, groupMembers, groupChannels, ct);

            // Membership gate, same rule as the Marti selector: a channel the
            // caller holds in NEITHER direction is rejected outright (no
            // probing), a held channel's unheld direction is skipped. __ANON__
            // counts as held per direction only while that direction has no
            // assigned channels (the fallback it would actually route on).
            bool Holds(Dictionary<string, MartiEndpoints.ChannelGrant> side) =>
                side.ContainsKey(channel)
                || (string.Equals(channel, ChannelRoutingService.Anon, StringComparison.OrdinalIgnoreCase)
                    && side.Count == 0);

            var holdsReceive = Holds(receive);
            var holdsPublish = Holds(publish);
            if (!holdsReceive && !holdsPublish)
            {
                return Results.Json(new { error = $"no grant in channel {channel}" }, statusCode: 404);
            }

            var applied = new List<string>();
            var changed = false;
            if (req.In is bool tuneIn && holdsReceive)
            {
                changed |= await MartiEndpoints.ApplyToggleAsync(
                    deviceMutes, username, DeviceChannelMute.WebDevice, channel, "OUT", tuneIn, publish, receive, ct);
                applied.Add($"{channel}/IN={(tuneIn ? "on" : "off")}");
            }

            if (req.Out is bool tuneOut && holdsPublish)
            {
                changed |= await MartiEndpoints.ApplyToggleAsync(
                    deviceMutes, username, DeviceChannelMute.WebDevice, channel, "IN", tuneOut, publish, receive, ct);
                applied.Add($"{channel}/OUT={(tuneOut ? "on" : "off")}");
            }

            if (changed)
            {
                // Routing refresh re-resolves the live web map feed
                // (WebChannelScope recomputes on RefreshAsync); only the "web"
                // overlay moved, devices keep their own tuning.
                await routing.RefreshAsync(ct);
                audit.Record(username, "channel.toggle", DeviceChannelMute.WebDevice,
                    "device=web: " + string.Join(", ", applied),
                    Security.ClientIp.From(ctx), "web");
            }

            return Results.Ok(new { channel, applied, changed });
        });

        // Dispatch: an admin forcing ONE DEVICE's tuning on a channel its owner
        // holds — the same per-device overlay ATAK's own channel selector and
        // the web tuner write (ApplyToggleAsync), just admin-initiated instead
        // of self-service. Lets an operator exclude a single EUD from a channel
        // without touching the user's account-level grant (every other device
        // and the web view keep routing it) — e.g. silence a device that
        // shouldn't currently be on a channel even though its user is
        // authorised. The device can still re-select the channel from its own
        // ATAK list; that re-selection is a normal "channel.toggle" audit entry
        // (device=<uid>) so Dispatch's activity feed shows it happening live.
        api.MapPut("/devices/{deviceUid}/channels/{channel}", async (
            string deviceUid, string channel, DeviceTuneRequest? req, HttpContext ctx,
            IAdminStore<UserChannel> subs,
            IAdminStore<DeviceChannelMute> deviceMutes,
            IAdminStore<Domain.Access.GroupMember> groupMembers,
            IAdminStore<Domain.Access.GroupChannel> groupChannels,
            IChannelRouting routing, Events.AuditLog audit, CancellationToken ct) =>
        {
            if ((ctx.Items["AuthToken"] as Domain.Identity.AuthToken)?.Role != "administrator")
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            if (string.IsNullOrWhiteSpace(req?.Username))
            {
                return Results.BadRequest(new { error = "username is required" });
            }

            if (req.In is null && req.Out is null)
            {
                return Results.BadRequest(new { error = "at least one of in/out is required" });
            }

            var username = req.Username.Trim();
            var (publish, receive, _) = await MartiEndpoints.LoadChannelGrantsAsync(
                username, deviceUid, subs, deviceMutes, groupMembers, groupChannels, ct);

            // Same membership gate as /channels/mine: a channel the owner holds
            // in neither direction is rejected outright.
            bool Holds(Dictionary<string, MartiEndpoints.ChannelGrant> side) =>
                side.ContainsKey(channel)
                || (string.Equals(channel, ChannelRoutingService.Anon, StringComparison.OrdinalIgnoreCase)
                    && side.Count == 0);

            var holdsReceive = Holds(receive);
            var holdsPublish = Holds(publish);
            if (!holdsReceive && !holdsPublish)
            {
                return Results.Json(new { error = $"{username} holds no grant in channel {channel}" }, statusCode: 404);
            }

            var applied = new List<string>();
            var changed = false;
            if (req.In is bool tuneIn && holdsReceive)
            {
                changed |= await MartiEndpoints.ApplyToggleAsync(
                    deviceMutes, username, deviceUid, channel, "OUT", tuneIn, publish, receive, ct);
                applied.Add($"{channel}/IN={(tuneIn ? "on" : "off")}");
            }

            if (req.Out is bool tuneOut && holdsPublish)
            {
                changed |= await MartiEndpoints.ApplyToggleAsync(
                    deviceMutes, username, deviceUid, channel, "IN", tuneOut, publish, receive, ct);
                applied.Add($"{channel}/OUT={(tuneOut ? "on" : "off")}");
            }

            if (changed)
            {
                await routing.RefreshAsync(ct);
                audit.Record(ctx.Items["username"] as string ?? "system", "channel.dispatch", deviceUid,
                    $"user={username}: " + string.Join(", ", applied),
                    Security.ClientIp.From(ctx), "web");
            }

            return Results.Ok(new { deviceUid, channel, applied, changed });
        });

        // A user's channel subscriptions (what they receive-from / send-to).
        api.MapGet("/users/{username}/channels", async (
            string username, IAdminStore<UserChannel> subs, CancellationToken ct) =>
            Results.Ok((await subs.ListAsync(ct))
                .Where(s => string.Equals(s.Username, username, StringComparison.OrdinalIgnoreCase))
                .Select(s => new { channel = s.Channel, canIn = s.CanIn, canOut = s.CanOut })));

        // Assign / update a subscription. canIn/canOut both false removes it.
        api.MapPut("/users/{username}/channels/{channel}", async (
            string username, string channel, ChannelSubRequest req, HttpContext ctx,
            IAdminStore<UserChannel> subs, IAdminStore<DeviceChannelMute> deviceMutes,
            IChannelRouting routing, Events.AuditLog audit, CancellationToken ct) =>
        {
            var all = await subs.ListAsync(ct);
            var existing = all.FirstOrDefault(s =>
                string.Equals(s.Username, username, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.Channel, channel, StringComparison.OrdinalIgnoreCase));

            var canIn = req.CanIn ?? true;
            var canOut = req.CanOut ?? true;

            if (!canIn && !canOut)
            {
                if (existing is not null)
                {
                    await subs.DeleteAsync(existing.Id, ct);
                }
            }
            else if (existing is null)
            {
                await subs.AddAsync(new UserChannel
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Username = username,
                    Channel = channel,
                    CanIn = canIn,
                    CanOut = canOut,
                }, ct);
            }
            else
            {
                existing.CanIn = canIn;
                existing.CanOut = canOut;
                await subs.UpdateAsync(existing, ct);
            }

            // An explicit admin write re-arms (or retires) delivery: drop the
            // user's tuning overlays for this channel on EVERY device — a stale
            // mute must not deaden a fresh grant. The devices can re-deselect.
            await ClearDeviceMutesAsync(deviceMutes, username, channel, ct);

            await routing.RefreshAsync(ct);
            audit.Record(ctx.Items["username"] as string ?? "system", "channel.assign", $"{username}:{channel}",
                !canIn && !canOut ? "grant removed" : $"in={canIn} out={canOut} (device mutes cleared)",
                Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { username, channel, canIn, canOut });
        });

        api.MapDelete("/users/{username}/channels/{channel}", async (
            string username, string channel, HttpContext ctx,
            IAdminStore<UserChannel> subs, IAdminStore<DeviceChannelMute> deviceMutes,
            IChannelRouting routing, Events.AuditLog audit, CancellationToken ct) =>
        {
            foreach (var s in (await subs.ListAsync(ct)).Where(s =>
                         string.Equals(s.Username, username, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(s.Channel, channel, StringComparison.OrdinalIgnoreCase)))
            {
                await subs.DeleteAsync(s.Id, ct);
            }

            // Grant gone → the per-device overlays on it are meaningless.
            await ClearDeviceMutesAsync(deviceMutes, username, channel, ct);

            await routing.RefreshAsync(ct);
            audit.Record(ctx.Items["username"] as string ?? "system", "channel.assign", $"{username}:{channel}",
                "grant removed", Security.ClientIp.From(ctx), "web");
            return Results.Ok(new { removed = channel });
        });

        // Full matrix for the admin UI: every direct grant plus every device
        // tuning overlay, so Access Control can show what a specific device
        // muted. Admin-gated — the matrix enumerates every channel and user
        // grant, exactly what the scoped /channels list keeps from non-admins.
        api.MapGet("/channels/subscriptions", async (
            HttpContext ctx, IAdminStore<UserChannel> subs,
            IAdminStore<DeviceChannelMute> deviceMutes, CancellationToken ct) =>
        {
            if ((ctx.Items["AuthToken"] as Domain.Identity.AuthToken)?.Role != "administrator")
            {
                return Results.Json(new { error = "administrator required" }, statusCode: 403);
            }

            return Results.Ok(new
            {
                subscriptions = (await subs.ListAsync(ct))
                    .Select(s => new { username = s.Username, channel = s.Channel, canIn = s.CanIn, canOut = s.CanOut }),
                deviceMutes = (await deviceMutes.ListAsync(ct))
                    .Select(m => new
                    {
                        username = m.Username, deviceUid = m.DeviceUid, channel = m.Channel,
                        mutedIn = m.MutedIn, mutedOut = m.MutedOut,
                    }),
            });
        });

        MapGroupEndpoints(api);
    }

    /// <summary>Drop a user's tuning overlays for one channel on every device.</summary>
    private static async Task ClearDeviceMutesAsync(
        IAdminStore<DeviceChannelMute> deviceMutes, string username, string channel, CancellationToken ct)
    {
        foreach (var m in (await deviceMutes.ListAsync(ct)).Where(m =>
                     string.Equals(m.Username, username, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(m.Channel, channel, StringComparison.OrdinalIgnoreCase)))
        {
            await deviceMutes.DeleteAsync(m.Id, ct);
        }
    }

    // Groups (teams): named sets of users that subscribe to channels; members
    // inherit the group's channel subscriptions.
    private static void MapGroupEndpoints(RouteGroupBuilder api)
    {
        // Operator surfaces (elevation/package team pickers) need team NAMES;
        // the member roster and channel-grant matrix are management data, so
        // non-admins get the slim rows only — the full matrix would leak every
        // channel name the scoped /channels list withholds.
        api.MapGet("/teams", async (
            HttpContext ctx, IAdminStore<UserGroup> groups, IAdminStore<GroupMember> members,
            IAdminStore<GroupChannel> channels, CancellationToken ct) =>
        {
            var isAdmin = (ctx.Items["AuthToken"] as Domain.Identity.AuthToken)?.Role == "administrator";
            if (!isAdmin)
            {
                return Results.Ok((await groups.ListAsync(ct)).Select(g => new
                {
                    id = g.Id,
                    name = g.Name,
                    description = g.Description,
                    members = new List<string>(),
                    channels = new List<object>(),
                }));
            }

            var mem = (await members.ListAsync(ct)).ToLookup(m => m.GroupName, m => m.Username, StringComparer.OrdinalIgnoreCase);
            var chan = (await channels.ListAsync(ct)).ToLookup(c => c.GroupName, StringComparer.OrdinalIgnoreCase);
            return Results.Ok((await groups.ListAsync(ct)).Select(g => new
            {
                id = g.Id,
                name = g.Name,
                description = g.Description,
                members = mem[g.Name].ToList(),
                channels = chan[g.Name].Select(c => new { channel = c.Channel, canIn = c.CanIn, canOut = c.CanOut }).Cast<object>().ToList(),
            }));
        });

        api.MapPost("/teams", async (ChannelRequest req, IAdminStore<UserGroup> groups, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
            {
                return Results.BadRequest(new { error = "name is required" });
            }

            var name = req.Name.Trim();
            if ((await groups.ListAsync(ct)).Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                return Results.Conflict(new { error = "group already exists" });
            }

            var group = new UserGroup { Id = name, Name = name, Description = req.Description };
            await groups.AddAsync(group, ct);
            return Results.Ok(group);
        });

        api.MapDelete("/teams/{name}", async (
            string name, IAdminStore<UserGroup> groups, IAdminStore<GroupMember> members,
            IAdminStore<GroupChannel> channels, IChannelRouting routing, CancellationToken ct) =>
        {
            await groups.DeleteAsync(name, ct);
            foreach (var m in (await members.ListAsync(ct)).Where(m => string.Equals(m.GroupName, name, StringComparison.OrdinalIgnoreCase)))
            {
                await members.DeleteAsync(m.Id, ct);
            }

            foreach (var c in (await channels.ListAsync(ct)).Where(c => string.Equals(c.GroupName, name, StringComparison.OrdinalIgnoreCase)))
            {
                await channels.DeleteAsync(c.Id, ct);
            }

            await routing.RefreshAsync(ct);
            return Results.Ok(new { deleted = name });
        });

        // Members.
        api.MapPut("/teams/{name}/members/{username}", async (
            string name, string username, IAdminStore<GroupMember> members, IChannelRouting routing, CancellationToken ct) =>
        {
            var exists = (await members.ListAsync(ct)).Any(m =>
                string.Equals(m.GroupName, name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(m.Username, username, StringComparison.OrdinalIgnoreCase));
            if (!exists)
            {
                await members.AddAsync(new GroupMember { Id = Guid.NewGuid().ToString("N"), GroupName = name, Username = username }, ct);
                await routing.RefreshAsync(ct);
            }

            return Results.Ok(new { group = name, username });
        });

        api.MapDelete("/teams/{name}/members/{username}", async (
            string name, string username, IAdminStore<GroupMember> members, IChannelRouting routing, CancellationToken ct) =>
        {
            foreach (var m in (await members.ListAsync(ct)).Where(m =>
                         string.Equals(m.GroupName, name, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(m.Username, username, StringComparison.OrdinalIgnoreCase)))
            {
                await members.DeleteAsync(m.Id, ct);
            }

            await routing.RefreshAsync(ct);
            return Results.Ok(new { removed = username });
        });

        // A group's channel subscription (inherited by members).
        api.MapPut("/teams/{name}/channels/{channel}", async (
            string name, string channel, ChannelSubRequest req,
            IAdminStore<GroupChannel> channels, IChannelRouting routing, CancellationToken ct) =>
        {
            var all = await channels.ListAsync(ct);
            var existing = all.FirstOrDefault(c =>
                string.Equals(c.GroupName, name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.Channel, channel, StringComparison.OrdinalIgnoreCase));
            var canIn = req.CanIn ?? true;
            var canOut = req.CanOut ?? true;

            if (!canIn && !canOut)
            {
                if (existing is not null)
                {
                    await channels.DeleteAsync(existing.Id, ct);
                }
            }
            else if (existing is null)
            {
                await channels.AddAsync(new GroupChannel
                {
                    Id = Guid.NewGuid().ToString("N"), GroupName = name, Channel = channel, CanIn = canIn, CanOut = canOut,
                }, ct);
            }
            else
            {
                existing.CanIn = canIn;
                existing.CanOut = canOut;
                await channels.UpdateAsync(existing, ct);
            }

            await routing.RefreshAsync(ct);
            return Results.Ok(new { group = name, channel, canIn, canOut });
        });
    }
}

internal sealed record ChannelRequest(string? Name, string? Description);

internal sealed record ChannelSubRequest(bool? CanIn, bool? CanOut);

/// <summary>Body of PUT /api/channels/mine/{channel}: web-facing directions —
/// "in" = receiving (MutedIn), "out" = sending (MutedOut); null = leave as is.</summary>
internal sealed record TuneRequest(bool? In, bool? Out);

/// <summary>Body of PUT /api/devices/{deviceUid}/channels/{channel} (Dispatch):
/// same In/Out directions as <see cref="TuneRequest"/>, plus the device's
/// owning username (the overlay key — devices carry no identity of their
/// own beyond presence).</summary>
internal sealed record DeviceTuneRequest(string? Username, bool? In, bool? Out);
