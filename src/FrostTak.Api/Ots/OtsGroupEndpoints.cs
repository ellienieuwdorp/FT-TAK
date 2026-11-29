using System.Text.Json;
using FrostTak.Api.Security;
using FrostTak.Application.Admin;
using FrostTak.Domain.Access;
using FrostTak.Domain.Identity;

namespace FrostTak.Api.Ots;

/// <summary>
/// OTS group surface (/api/groups, /api/groups/all, /api/groups/members).
/// Groups ARE channels in FT-TAK: these routes operate on the same
/// <see cref="Group"/> store as the native /api/channels surface, and every
/// membership row is mirrored into a <see cref="UserChannel"/> subscription
/// (IN = publish into the group, OUT = receive from it) so live CoT routing
/// follows OTS group edits. Bodies, status codes and quirks replicate
/// opentakserver's group_api.py byte-for-byte where the portal can observe
/// them, including the error paths that surface as werkzeug HTML pages.
/// </summary>
public static class OtsGroupEndpoints
{
    // OTS evaluates the groups.created column default once at import time, so
    // every group created in one server process shares one timestamp.
    private static readonly DateTimeOffset StartTime = DateTimeOffset.UtcNow;

    public static void MapOtsGroupEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        // Admin-only group search with filters + the OTS pagination wrapper.
        api.MapGet("/groups", async (HttpContext ctx, IAdminStore<Group> groups, CancellationToken ct) =>
        {
            if (!OtsAuth.IsAdmin(OtsAuth.Token(ctx)))
            {
                return OtsJson.Forbidden();
            }

            // Group has no "active" column: OTS's search() getattr-faults on a
            // non-empty ?active= and the request dies as an unhandled 500 HTML
            // before pagination or sorting ever run.
            if (ctx.Request.Query["active"].ToString().Length != 0)
            {
                return ServerErrorHtml();
            }

            var rows = await ListGroupsWithOtsFieldsAsync(groups, ct);
            IEnumerable<Group> filtered = rows;

            var name = HtmlEscape(ctx.Request.Query["name"].ToString());
            if (name.Length != 0)
            {
                filtered = filtered.Where(g => g.Name == name);
            }

            // Every non-LDAP OTS group is stored with type "SYSTEM" (the value
            // GroupToJson hardcodes), so this filter matches all rows or none.
            var type = HtmlEscape(ctx.Request.Query["type"].ToString());
            if (type.Length != 0 && type != "SYSTEM")
            {
                filtered = [];
            }

            // SQLite affinity coerces the text arg against the INTEGER column:
            // ?bitpos=3 matches the int bitpos, non-numeric matches nothing.
            var bitpos = HtmlEscape(ctx.Request.Query["bitpos"].ToString());
            if (bitpos.Length != 0)
            {
                filtered = int.TryParse(bitpos, out var bit) ? filtered.Where(g => g.Bitpos == bit) : [];
            }

            // OTS validates page/per_page before the sort column; keep that
            // precedence ahead of SortGroups (Paginate re-parses the same way).
            var pageRaw = ctx.Request.Query["page"].ToString();
            var perPageRaw = ctx.Request.Query["per_page"].ToString();
            if ((pageRaw.Length != 0 && !int.TryParse(pageRaw, out _))
                || (perPageRaw.Length != 0 && !int.TryParse(perPageRaw, out _)))
            {
                return OtsJson.SuccessError(400, "Invalid page or per_page number");
            }

            var (sortError, sorted) = SortGroups(ctx, filtered);
            if (sortError is not null)
            {
                return sortError;
            }

            return OtsJson.Paginate(ctx, sorted.Select(OtsShapes.GroupToJson).ToList());
        });

        // Any authenticated user; bare JSON array, no pagination wrapper.
        api.MapGet("/groups/all", async (
            HttpContext ctx, IAdminStore<Group> groups, IAdminStore<OtsGroupMember> members, CancellationToken ct) =>
        {
            var token = OtsAuth.Token(ctx);
            if (token is null)
            {
                return OtsJson.Unauthenticated();
            }

            var all = await ListGroupsWithOtsFieldsAsync(groups, ct);
            if (OtsAuth.IsAdmin(token))
            {
                return Results.Json(all.Select(g => (object?)OtsShapes.GroupToJson(g)).ToList());
            }

            // Non-admin: only groups the caller holds an OUT (receive)
            // membership in, deduped by name.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var mine = new List<object?>();
            foreach (var m in (await members.ListAsync(ct))
                         .Where(m => m.Username == token.Username && m.Direction == "OUT"))
            {
                if (!seen.Add(m.GroupName))
                {
                    continue;
                }

                if (all.FirstOrDefault(g => g.Name == m.GroupName) is { } g)
                {
                    mine.Add(OtsShapes.GroupToJson(g));
                }
            }

            return Results.Json(mine);
        });

        // Create a group. Name/description are HTML-escaped BEFORE storage
        // (bleach parity — the stored values are the mutated ones).
        api.MapPost("/groups", async (
            HttpContext ctx, IAdminStore<Group> groups, IChannelRouting routing, CancellationToken ct) =>
        {
            if (!OtsAuth.IsAdmin(OtsAuth.Token(ctx)))
            {
                return OtsJson.Forbidden();
            }

            var (bodyError, body) = await ReadJsonObjectAsync(ctx, ct);
            if (bodyError is not null)
            {
                return bodyError;
            }

            if (!body.TryGetProperty("name", out var nameEl))
            {
                return OtsJson.SuccessError(400, "Missing name");
            }

            // bleach.clean(non-str) raises OUTSIDE OTS's try block: a present
            // key with a null (or any non-string) value is a plain 500 HTML,
            // not the 400 "Missing name" and not the JSON 500.
            if (nameEl.ValueKind != JsonValueKind.String)
            {
                return ServerErrorHtml();
            }

            string? description = null;
            if (body.TryGetProperty("description", out var descEl))
            {
                if (descEl.ValueKind != JsonValueKind.String)
                {
                    return ServerErrorHtml();
                }

                description = HtmlEscape(descEl.GetString()!);
            }

            var name = HtmlEscape(nameEl.GetString()!);
            var all = await ListGroupsWithOtsFieldsAsync(groups, ct);
            if (all.Any(g => g.Name == name))
            {
                return OtsJson.SuccessError(400, $"{name} group already exists");
            }

            try
            {
                await groups.AddAsync(new Group
                {
                    Id = name,
                    Name = name,
                    Description = description,
                    // Native lowercase type keeps the group a routable channel
                    // in the admin UI; GroupToJson hardcodes "SYSTEM" anyway.
                    Type = "channel",
                    IntId = OtsAuth.NextIntId(all.Select(g => g.IntId)),
                    // get_next_bitpos: max existing + 1, or 3 on an empty table
                    // (__ANON__ is always 2).
                    Bitpos = all.Count == 0 ? 3 : all.Max(g => g.Bitpos) + 1,
                    CreatedAt = StartTime,
                }, ct);
            }
            catch (Exception e)
            {
                return OtsJson.SuccessError(500, $"Failed to add {name} group: {e.Message}");
            }

            await routing.RefreshAsync(ct);
            return OtsJson.SuccessTrue();
        });

        // Append users to a group (one membership row per user+direction).
        // NOTHING on this route is HTML-escaped: a group stored with escaped
        // characters is NOT found by its raw name (OTS parity).
        api.MapPut("/groups", async (
            HttpContext ctx, IAdminStore<Group> groups, IAdminStore<User> users,
            IAdminStore<OtsGroupMember> members, IAdminStore<UserChannel> subs,
            IAdminStore<DeviceChannelMute> deviceMutes,
            IChannelRouting routing, CancellationToken ct) =>
        {
            if (!OtsAuth.IsAdmin(OtsAuth.Token(ctx)))
            {
                return OtsJson.Forbidden();
            }

            var (bodyError, body) = await ReadJsonObjectAsync(ctx, ct);
            if (bodyError is not null)
            {
                return bodyError;
            }

            // request.json.get(...) is None for absent AND for JSON null.
            var hasUsers = body.TryGetProperty("users", out var usersEl) && usersEl.ValueKind != JsonValueKind.Null;
            var hasGroup = body.TryGetProperty("group_name", out var groupEl) && groupEl.ValueKind != JsonValueKind.Null;
            var hasDirection = body.TryGetProperty("direction", out var directionEl) && directionEl.ValueKind != JsonValueKind.Null;
            if (!hasUsers || !hasGroup || !hasDirection)
            {
                return OtsJson.SuccessError(400, "Please provide a list of users, group name, and direction");
            }

            var direction = directionEl.ValueKind == JsonValueKind.String ? directionEl.GetString() ?? "" : "";
            if (direction != "IN" && direction != "OUT")
            {
                return OtsJson.SuccessError(400, "Direction must be IN or OUT");
            }

            // Python iterates whatever "users" is: lists yield items, strings
            // yield CHARACTERS ("alice" → "User a does not exist"), dicts yield
            // keys; numbers/bools TypeError into a plain 500 HTML.
            List<string>? usernames = usersEl.ValueKind switch
            {
                JsonValueKind.Array => usersEl.EnumerateArray().Select(PyStr).ToList(),
                JsonValueKind.String => usersEl.GetString()!.Select(c => c.ToString()).ToList(),
                JsonValueKind.Object => usersEl.EnumerateObject().Select(p => p.Name).ToList(),
                _ => null,
            };
            if (usernames is null)
            {
                return ServerErrorHtml();
            }

            var groupName = PyStr(groupEl);
            var allUsers = await users.ListAsync(ct);
            var allGroups = await groups.ListAsync(ct);

            // Validation runs per user INSIDE the loop: earlier users stay
            // committed when a later one 400s (append-only partial success).
            var changed = false;
            foreach (var username in usernames)
            {
                var user = allUsers.FirstOrDefault(u => u.Username == username);
                if (user is null)
                {
                    if (changed)
                    {
                        await routing.RefreshAsync(ct);
                    }

                    return OtsJson.SuccessError(400, $"User {username} does not exist");
                }

                var group = allGroups.FirstOrDefault(g => g.Name == groupName);
                if (group is null)
                {
                    if (changed)
                    {
                        await routing.RefreshAsync(ct);
                    }

                    return OtsJson.SuccessError(400, $"Group {groupName} does not exist");
                }

                var id = $"{user.Username}|{group.Name}|{direction}";
                if (await members.GetAsync(id, ct) is null)
                {
                    try
                    {
                        await members.AddAsync(new OtsGroupMember
                        {
                            Id = id,
                            Username = user.Username,
                            GroupName = group.Name,
                            Direction = direction,
                        }, ct);
                    }
                    catch (Exception)
                    {
                        // Duplicate raced in — OTS rolls the IntegrityError
                        // back and continues, still a success.
                    }
                }

                // Mirror into the native channels model so routing honours the
                // membership: IN grants publish (CanOut), OUT grants receive.
                var sub = (await subs.ListAsync(ct))
                    .FirstOrDefault(s => s.Username == user.Username && s.Channel == group.Name);
                if (sub is null)
                {
                    await subs.AddAsync(new UserChannel
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        Username = user.Username,
                        Channel = group.Name,
                        CanIn = direction == "OUT",
                        CanOut = direction == "IN",
                    }, ct);
                }
                else
                {
                    if (direction == "IN")
                    {
                        sub.CanOut = true;
                    }
                    else
                    {
                        sub.CanIn = true;
                    }

                    await subs.UpdateAsync(sub, ct);
                }

                // Granting a direction also clears its stale device mutes on
                // EVERY device of the user — an explicit grant must deliver
                // until a device mutes it again. Only this direction's flag:
                // the other direction's tuning is the device's own business.
                foreach (var m in (await deviceMutes.ListAsync(ct)).Where(m =>
                             string.Equals(m.Username, user.Username, StringComparison.OrdinalIgnoreCase) &&
                             string.Equals(m.Channel, group.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    if (direction == "IN")
                    {
                        m.MutedOut = false;
                    }
                    else
                    {
                        m.MutedIn = false;
                    }

                    if (!m.MutedIn && !m.MutedOut)
                    {
                        await deviceMutes.DeleteAsync(m.Id, ct);
                    }
                    else
                    {
                        await deviceMutes.UpdateAsync(m, ct);
                    }
                }

                changed = true;
            }

            if (changed)
            {
                await routing.RefreshAsync(ct);
            }

            return OtsJson.SuccessTrue();
        });

        // Delete a group with its membership rows and mirrored subscriptions.
        api.MapDelete("/groups", async (
            HttpContext ctx, IAdminStore<Group> groups, IAdminStore<OtsGroupMember> members,
            IAdminStore<UserChannel> subs, IAdminStore<DeviceChannelMute> deviceMutes,
            IChannelRouting routing, CancellationToken ct) =>
        {
            if (!OtsAuth.IsAdmin(OtsAuth.Token(ctx)))
            {
                return OtsJson.Forbidden();
            }

            var rawName = ctx.Request.Query["group_name"].ToString();
            if (rawName.Length == 0)
            {
                return OtsJson.SuccessError(400, "Missing group name");
            }

            var groupName = HtmlEscape(rawName);
            if (groupName == ChannelRoutingService.Anon)
            {
                return OtsJson.SuccessError(400, "The __ANON__ group cannot be deleted");
            }

            var group = (await groups.ListAsync(ct)).FirstOrDefault(g => g.Name == groupName);
            if (group is null)
            {
                // OTS substitutes the RAW query value here, not the escaped one.
                return OtsJson.SuccessError(404, $"No such group: {rawName}");
            }

            try
            {
                foreach (var m in (await members.ListAsync(ct)).Where(m => m.GroupName == group.Name))
                {
                    await members.DeleteAsync(m.Id, ct);
                }

                foreach (var s in (await subs.ListAsync(ct)).Where(s => s.Channel == group.Name))
                {
                    await subs.DeleteAsync(s.Id, ct);
                }

                // Device tuning overlays die with the channel (same cascade as
                // the native DELETE /api/channels/{name}).
                foreach (var m in (await deviceMutes.ListAsync(ct)).Where(m => m.Channel == group.Name))
                {
                    await deviceMutes.DeleteAsync(m.Id, ct);
                }

                await groups.DeleteAsync(group.Id, ct);
            }
            catch (Exception e)
            {
                return OtsJson.SuccessError(500, $"Failed to delete {rawName}: {e.Message}");
            }

            await routing.RefreshAsync(ct);
            return OtsJson.SuccessTrue();
        });

        // Group member list. Param is "name" here but "group_name" on the
        // DELETE routes, and the row shape has NO group_name key.
        api.MapGet("/groups/members", async (
            HttpContext ctx, IAdminStore<Group> groups, IAdminStore<OtsGroupMember> members, CancellationToken ct) =>
        {
            if (!OtsAuth.IsAdmin(OtsAuth.Token(ctx)))
            {
                return OtsJson.Forbidden();
            }

            var rawName = ctx.Request.Query["name"].ToString();
            if (rawName.Length == 0)
            {
                return OtsJson.SuccessError(400, "Please specify a group name");
            }

            var groupName = HtmlEscape(rawName);
            var group = (await groups.ListAsync(ct)).FirstOrDefault(g => g.Name == groupName);
            if (group is null)
            {
                return OtsJson.SuccessError(404, $"Group {groupName} not found");
            }

            var rows = (await members.ListAsync(ct))
                .Where(m => m.GroupName == group.Name)
                .Select(m => (object?)new Dictionary<string, object?>
                {
                    ["username"] = m.Username,
                    ["direction"] = m.Direction,
                    ["active"] = m.Active,
                })
                .ToList();

            return Results.Json(rows);
        });

        // Remove one (user, group, direction) membership + its mirrored flag.
        api.MapDelete("/groups/members", async (
            HttpContext ctx, IAdminStore<Group> groups, IAdminStore<User> users,
            IAdminStore<OtsGroupMember> members, IAdminStore<UserChannel> subs,
            IChannelRouting routing, CancellationToken ct) =>
        {
            if (!OtsAuth.IsAdmin(OtsAuth.Token(ctx)))
            {
                return OtsJson.Forbidden();
            }

            var username = ctx.Request.Query["username"].ToString();
            var groupName = ctx.Request.Query["group_name"].ToString();
            var direction = ctx.Request.Query["direction"].ToString();
            if (username.Length == 0 || groupName.Length == 0 || direction.Length == 0)
            {
                return OtsJson.SuccessError(400, "Please provide the username, group name, and direction");
            }

            username = HtmlEscape(username);
            groupName = HtmlEscape(groupName);
            direction = HtmlEscape(direction);

            if (direction != "IN" && direction != "OUT")
            {
                return OtsJson.SuccessError(400, $"Invalid direction: {direction}");
            }

            var user = (await users.ListAsync(ct)).FirstOrDefault(u => u.Username == username);
            if (user is null)
            {
                return OtsJson.SuccessError(404, $"User {username} not found");
            }

            var group = (await groups.ListAsync(ct)).FirstOrDefault(g => g.Name == groupName);
            if (group is null)
            {
                // OTS bug kept byte-exact: gettext is called WITHOUT kwargs, so
                // the placeholder goes out unsubstituted.
                return OtsJson.SuccessError(404, "Group %(group_name)s not found");
            }

            try
            {
                // Idempotent like OTS's zero-row delete: a membership that does
                // not exist still returns success.
                await members.DeleteAsync($"{user.Username}|{group.Name}|{direction}", ct);

                // Clear the mirrored native-channel flag; drop the row once
                // neither direction remains.
                var sub = (await subs.ListAsync(ct))
                    .FirstOrDefault(s => s.Username == user.Username && s.Channel == group.Name);
                if (sub is not null)
                {
                    if (direction == "IN")
                    {
                        sub.CanOut = false;
                    }
                    else
                    {
                        sub.CanIn = false;
                    }

                    if (!sub.CanIn && !sub.CanOut)
                    {
                        await subs.DeleteAsync(sub.Id, ct);
                    }
                    else
                    {
                        await subs.UpdateAsync(sub, ct);
                    }
                }
            }
            catch (Exception e)
            {
                return OtsJson.SuccessError(500, $"Failed to remove {username} from {groupName}: {e.Message}");
            }

            await routing.RefreshAsync(ct);
            return OtsJson.SuccessTrue();
        });
    }

    /// <summary>bleach.clean's observable mutation: &amp;, &lt; and &gt; are entity-escaped.</summary>
    private static string HtmlEscape(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>Python str() of a JSON value, for OTS error-message parity.</summary>
    private static string PyStr(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString() ?? "",
        JsonValueKind.True => "True",
        JsonValueKind.False => "False",
        JsonValueKind.Null => "None",
        _ => element.GetRawText(),
    };

    /// <summary>
    /// Loads every group, lazily backfilling the OTS columns native rows lack:
    /// IntId (max + 1), Bitpos (__ANON__ is always 2, everything else max + 1
    /// starting at 3) and the shared per-process created stamp.
    /// </summary>
    private static async Task<List<Group>> ListGroupsWithOtsFieldsAsync(IAdminStore<Group> groups, CancellationToken ct)
    {
        var all = (await groups.ListAsync(ct)).ToList();
        var nextId = OtsAuth.NextIntId(all.Select(g => g.IntId));
        var maxBitpos = all.Count == 0 ? 0 : all.Max(g => g.Bitpos);
        foreach (var g in all)
        {
            var changed = false;
            if (g.IntId == 0)
            {
                g.IntId = nextId++;
                changed = true;
            }

            if (g.Bitpos == 0)
            {
                g.Bitpos = g.Name == ChannelRoutingService.Anon ? 2 : Math.Max(maxBitpos + 1, 3);
                maxBitpos = Math.Max(maxBitpos, g.Bitpos);
                changed = true;
            }

            if (g.CreatedAt is null)
            {
                g.CreatedAt = StartTime;
                changed = true;
            }

            if (changed)
            {
                await groups.UpdateAsync(g, ct);
            }
        }

        return all;
    }

    /// <summary>
    /// paginate()'s sort pass: sort_by must be one of the OTS Group model
    /// columns (anything else is the gettext'd 400); string columns compare
    /// case-insensitively; sort_direction "desc" flips, anything else ascends.
    /// </summary>
    private static (IResult? Error, List<Group> Rows) SortGroups(HttpContext ctx, IEnumerable<Group> rows)
    {
        var sortBy = ctx.Request.Query["sort_by"].ToString();
        if (sortBy.Length == 0)
        {
            return (null, rows.ToList());
        }

        var desc = ctx.Request.Query["sort_direction"].ToString() == "desc";
        var sorted = sortBy switch
        {
            "id" => Order(rows, g => g.IntId, desc),
            "name" => Order(rows, g => g.Name.ToLowerInvariant(), desc),
            // The OTS column really is camelCase; snake_case is the 400 path.
            "distinguishedName" => Order(rows, g => g.DistinguishedName?.ToLowerInvariant(), desc),
            "created" => Order(rows, g => g.CreatedAt, desc),
            "type" => Order(rows, g => g.Type.ToLowerInvariant(), desc),
            "bitpos" => Order(rows, g => g.Bitpos, desc),
            "description" => Order(rows, g => g.Description?.ToLowerInvariant(), desc),
            _ => null,
        };

        if (sorted is null)
        {
            return (OtsJson.SuccessError(400, $"Invalid sort column: {sortBy}"), new List<Group>());
        }

        return (null, sorted);
    }

    private static List<Group> Order<TKey>(IEnumerable<Group> rows, Func<Group, TKey> key, bool desc) =>
        (desc ? rows.OrderByDescending(key) : rows.OrderBy(key)).ToList();

    /// <summary>
    /// Flask request.json parity: non-JSON Content-Type is werkzeug's 415 HTML,
    /// malformed (or empty) JSON its 400 HTML, and valid JSON that is not an
    /// object dies in the handler (AttributeError) as a plain 500 HTML.
    /// </summary>
    private static async Task<(IResult? Error, JsonElement Body)> ReadJsonObjectAsync(HttpContext ctx, CancellationToken ct)
    {
        if (!ctx.Request.HasJsonContentType())
        {
            return (WerkzeugHtml(415, "Unsupported Media Type",
                "Did not attempt to load JSON data because the request Content-Type was not 'application/json'."), default);
        }

        JsonDocument doc;
        try
        {
            doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            return (WerkzeugHtml(400, "Bad Request",
                "The browser (or proxy) sent a request that this server could not understand."), default);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (ServerErrorHtml(), default);
            }

            return (null, doc.RootElement.Clone());
        }
    }

    // Werkzeug's default error pages. The 500 belongs next to
    // OtsJson.NotFoundHtml once another OTS surface needs it.
    private static IResult ServerErrorHtml() =>
        WerkzeugHtml(500, "Internal Server Error",
            "The server encountered an internal error and was unable to complete your request. Either the server is overloaded or there is an error in the application.");

    private static IResult WerkzeugHtml(int code, string title, string description) =>
        Results.Content(
            $"<!doctype html>\n<html lang=en>\n<title>{code} {title}</title>\n<h1>{title}</h1>\n<p>{description}</p>\n",
            "text/html; charset=utf-8",
            statusCode: code);
}
