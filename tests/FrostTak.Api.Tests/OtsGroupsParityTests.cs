using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;

namespace FrostTak.Api.Tests;

/// <summary>
/// /api/groups* parity (contract group "groups-channels"): Group.to_json()
/// with binary-string bitpos vs Group.serialize() with int bitpos in /api/me,
/// membership rows, the literal "%(group_name)s" gettext bug on
/// DELETE /api/groups/members, and roles_required 403s for anonymous callers.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class OtsGroupsParityTests(OtsParityFixture fx)
{
    // RFC-1123 http_date with the literal GMT suffix: "Thu, 27 Nov 2025 10:15:32 GMT".
    private static readonly Regex HttpDateRegex =
        new(@"^[A-Z][a-z]{2}, \d{2} [A-Z][a-z]{2} \d{4} \d{2}:\d{2}:\d{2} GMT$");

    [Fact]
    public async Task Group_round_trip_create_list_membership_members_and_me()
    {
        const string groupName = "Blue Team";

        // POST /api/groups → exactly {"success": true}.
        var create = await fx.Client.PostAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { name = groupName, description = "x" }));
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        using (var doc = await create.ReadJsonAsync())
        {
            JsonAssert.SuccessTrue(doc.RootElement);
        }

        // GET /api/groups → paginate wrapper of Group.to_json() rows.
        var list = await fx.Client.GetAsync(
            OtsHttp.WithToken($"/api/groups?name={Uri.EscapeDataString(groupName)}", fx.AdminToken));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using (var doc = await list.ReadJsonAsync())
        {
            var root = doc.RootElement;
            JsonAssert.ExactKeys(root, OtsKeys.Pagination);
            var results = root.GetProperty("results");
            Assert.Equal(1, results.GetArrayLength());

            var group = results[0];
            JsonAssert.ExactKeys(group, OtsKeys.GroupToJson, "groups results[0]");
            Assert.Equal(groupName, group.GetProperty("name").GetString());
            Assert.Equal("x", group.GetProperty("description").GetString());
            Assert.Equal("SYSTEM", group.GetProperty("type").GetString());
            Assert.Equal(JsonValueKind.Number, group.GetProperty("id").ValueKind);

            // bitpos is a STRING of binary digits in to_json ("11", "100", ...).
            var bitpos = group.GetProperty("bitpos");
            Assert.Equal(JsonValueKind.String, bitpos.ValueKind);
            Assert.Matches("^[01]+$", bitpos.GetString());

            // created is an RFC-1123 http-date string.
            var created = group.GetProperty("created").GetString();
            Assert.True(created is not null && HttpDateRegex.IsMatch(created),
                $"created should be an RFC-1123 http date, got \"{created}\"");
        }

        // PUT /api/groups adds membership rows (append-only, one per direction).
        foreach (var direction in new[] { "IN", "OUT" })
        {
            var put = await fx.Client.PutAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
                OtsHttp.JsonBody(new { users = new[] { fx.AdminUsername }, group_name = groupName, direction }));
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var doc = await put.ReadJsonAsync();
            JsonAssert.SuccessTrue(doc.RootElement, $"PUT {direction}");
        }

        // GET /api/groups/members → bare array; rows have NO group_name key.
        var members = await fx.Client.GetAsync(
            OtsHttp.WithToken($"/api/groups/members?name={Uri.EscapeDataString(groupName)}", fx.AdminToken));
        Assert.Equal(HttpStatusCode.OK, members.StatusCode);
        using (var doc = await members.ReadJsonAsync())
        {
            var rows = doc.RootElement;
            Assert.Equal(JsonValueKind.Array, rows.ValueKind);
            Assert.Equal(2, rows.GetArrayLength());

            var directions = new List<string?>();
            foreach (var row in rows.EnumerateArray())
            {
                JsonAssert.ExactKeys(row, OtsKeys.GroupMemberRow, "members row");
                Assert.Equal(fx.AdminUsername, row.GetProperty("username").GetString());
                Assert.True(row.GetProperty("active").GetBoolean());
                directions.Add(row.GetProperty("direction").GetString());
            }

            Assert.Contains("IN", directions);
            Assert.Contains("OUT", directions);
        }

        // /api/me: "groups" holds Group.serialize() ONCE PER MEMBERSHIP ROW
        // (int bitpos, no id); "group_memberships" holds GroupUser.to_json().
        var me = await fx.Client.GetAsync(OtsHttp.WithToken("/api/me", fx.AdminToken));
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        using (var doc = await me.ReadJsonAsync())
        {
            var root = doc.RootElement;

            var membershipRows = root.GetProperty("group_memberships").EnumerateArray()
                .Where(m => m.GetProperty("group_name").GetString() == groupName).ToList();
            Assert.Equal(2, membershipRows.Count);
            foreach (var row in membershipRows)
            {
                JsonAssert.ExactKeys(row, OtsKeys.GroupMembership, "group_memberships row");
                Assert.Equal(fx.AdminUsername, row.GetProperty("username").GetString());
                Assert.True(row.GetProperty("active").GetBoolean());
            }

            var groupEntries = root.GetProperty("groups").EnumerateArray()
                .Where(g => g.GetProperty("name").GetString() == groupName).ToList();
            Assert.Equal(membershipRows.Count, groupEntries.Count);
            foreach (var entry in groupEntries)
            {
                JsonAssert.ExactKeys(entry, OtsKeys.GroupSerialize, "/api/me groups entry");
                Assert.Equal(JsonValueKind.Number, entry.GetProperty("bitpos").ValueKind);
            }
        }
    }

    [Fact]
    public async Task Create_duplicate_group_returns_already_exists_400()
    {
        var first = await fx.Client.PostAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { name = "Dup Group" }));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var second = await fx.Client.PostAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { name = "Dup Group" }));
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);
        using var doc = await second.ReadJsonAsync();
        JsonAssert.SuccessError(doc.RootElement, "Dup Group group already exists");
    }

    [Fact]
    public async Task Put_membership_for_unknown_user_returns_400()
    {
        var create = await fx.Client.PostAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { name = "Ghost Crew" }));
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var put = await fx.Client.PutAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { users = new[] { "ghost_user_404" }, group_name = "Ghost Crew", direction = "IN" }));

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        using var doc = await put.ReadJsonAsync();
        JsonAssert.SuccessError(doc.RootElement, "User ghost_user_404 does not exist");
    }

    [Fact]
    public async Task Delete_unknown_group_returns_no_such_group_404()
    {
        var resp = await fx.Client.DeleteAsync(OtsHttp.WithToken("/api/groups?group_name=Nope", fx.AdminToken));

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.SuccessError(doc.RootElement, "No such group: Nope");
    }

    [Fact]
    public async Task Delete_member_of_unknown_group_returns_literal_placeholder_quirk()
    {
        // group_api.py:217 calls gettext without kwargs — the %(group_name)s
        // placeholder goes out LITERALLY. Byte-exact quirk body.
        var resp = await fx.Client.DeleteAsync(OtsHttp.WithToken(
            $"/api/groups/members?username={Uri.EscapeDataString(fx.AdminUsername)}&group_name=Nope&direction=IN",
            fx.AdminToken));

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.SuccessError(doc.RootElement, "Group %(group_name)s not found");
    }

    [Fact]
    public async Task Groups_all_returns_bare_array_of_group_to_json()
    {
        var resp = await fx.Client.GetAsync(OtsHttp.WithToken("/api/groups/all", fx.AdminToken));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Array, root.ValueKind);
        Assert.True(root.GetArrayLength() >= 1, "expected at least the seeded groups");
        JsonAssert.ExactKeys(root[0], OtsKeys.GroupToJson, "groups/all[0]");
    }

    [Fact]
    public async Task Groups_all_anonymous_returns_401_envelope()
    {
        // /api/groups/all is the one auth_required route in this group.
        var resp = await fx.Client.GetAsync("/api/groups/all");

        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.ErrorEnvelope(doc.RootElement, 401, "You must sign in to view this resource.");
    }

    [Fact]
    public async Task Put_membership_direction_clears_only_that_directions_device_mutes()
    {
        var create = await fx.Client.PostAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { name = "Overlay Crew" }));
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        // Two devices tuned the channel out in BOTH directions.
        var mutes = fx.Factory.Services.GetRequiredService<
            FrostTak.Application.Admin.IAdminStore<FrostTak.Domain.Access.DeviceChannelMute>>();
        foreach (var uid in new[] { "OTS-OVERLAY-A", "OTS-OVERLAY-B" })
        {
            await mutes.AddAsync(new FrostTak.Domain.Access.DeviceChannelMute
            {
                Id = Guid.NewGuid().ToString("N"),
                Username = fx.AdminUsername,
                DeviceUid = uid,
                Channel = "Overlay Crew",
                MutedIn = true,
                MutedOut = true,
            }, CancellationToken.None);
        }

        // OTS direction OUT = receive (CanIn): the grant re-arms MutedIn on
        // every device but leaves each device's publish tuning (MutedOut) be.
        var put = await fx.Client.PutAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new
            {
                users = new[] { fx.AdminUsername }, group_name = "Overlay Crew", direction = "OUT",
            }));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var rows = (await mutes.ListAsync(CancellationToken.None))
            .Where(m => m.Channel == "Overlay Crew" && m.Username == fx.AdminUsername)
            .ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, m =>
        {
            Assert.False(m.MutedIn);
            Assert.True(m.MutedOut);
        });
    }

    [Fact]
    public async Task Anonymous_calls_to_admin_group_routes_return_403()
    {
        var requests = new (string Label, Func<Task<HttpResponseMessage>> Send)[]
        {
            ("GET /api/groups", () => fx.Client.GetAsync("/api/groups")),
            ("POST /api/groups", () => fx.Client.PostAsync("/api/groups", OtsHttp.JsonBody(new { name = "X" }))),
            ("PUT /api/groups", () => fx.Client.PutAsync("/api/groups",
                OtsHttp.JsonBody(new { users = new[] { "a" }, group_name = "X", direction = "IN" }))),
            ("DELETE /api/groups", () => fx.Client.DeleteAsync("/api/groups?group_name=X")),
            ("GET /api/groups/members", () => fx.Client.GetAsync("/api/groups/members?name=X")),
            ("DELETE /api/groups/members", () => fx.Client.DeleteAsync(
                "/api/groups/members?username=a&group_name=X&direction=IN")),
        };

        foreach (var (label, send) in requests)
        {
            var resp = await send();
            Assert.True(resp.StatusCode == HttpStatusCode.Forbidden,
                $"{label}: expected 403 for anonymous caller, got {(int)resp.StatusCode}");
            using var doc = await resp.ReadJsonAsync();
            JsonAssert.ErrorEnvelope(doc.RootElement, 403,
                "You do not have permission to view this resource.", label);
        }
    }
}
