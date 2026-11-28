using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FrostTak.Api.Security;
using Microsoft.Extensions.DependencyInjection;

namespace FrostTak.Api.Tests;

/// <summary>
/// The device-facing Marti channel surface: GET /Marti/api/groups/all must be
/// scoped to the caller's RBAC memberships (admins included — an admin DEVICE
/// sees only its own subscriptions), fall back to __ANON__ for identity-less or
/// membership-less callers, and PUT /Marti/api/groups/active (the ATAK channel
/// toggles) must persist mutes that live CoT routing honours.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class MartiChannelsTests(OtsParityFixture fx)
{
    private const string Anon = "__ANON__";

    [Fact]
    public async Task Groups_all_lists_only_the_callers_memberships()
    {
        await CreateGroupsAsync("MartiScopeA", "MartiScopeB", "MartiScopeOther");
        await AddUserAsync("marti_scope_user", "MartiScopePw1");
        await SubscribeAsync("marti_scope_user", "MartiScopeA", "OUT"); // receive
        await SubscribeAsync("marti_scope_user", "MartiScopeB", "OUT");

        var rows = await GroupsAllAsync("marti_scope_user", "MartiScopePw1");

        // Receive memberships appear as direction OUT; the publish side has no
        // assignments so it rides the __ANON__ fallback (direction IN).
        Assert.Contains(rows, r => r.Name == "MartiScopeA" && r.Direction == "OUT" && r.Active);
        Assert.Contains(rows, r => r.Name == "MartiScopeB" && r.Direction == "OUT" && r.Active);
        Assert.Contains(rows, r => r.Name == Anon && r.Direction == "IN" && r.Active);

        // Not a member of MartiScopeOther — absent entirely, not inactive.
        Assert.DoesNotContain(rows, r => r.Name == "MartiScopeOther");
    }

    [Fact]
    public async Task Groups_all_for_admin_device_is_scoped_to_its_memberships_too()
    {
        await CreateGroupsAsync("MartiAdminChan");
        await AddUserAsync("marti_scope_admin", "MartiAdminPw1", role: "administrator");

        var rows = await GroupsAllAsync("marti_scope_admin", "MartiAdminPw1");

        // No subscriptions → only the __ANON__ fallback rows; being an
        // administrator must not surface every channel on the device.
        Assert.All(rows, r => Assert.Equal(Anon, r.Name));
        Assert.Contains(rows, r => r.Direction == "IN");
        Assert.Contains(rows, r => r.Direction == "OUT");
        Assert.DoesNotContain(rows, r => r.Name == "MartiAdminChan");
    }

    [Fact]
    public async Task Groups_all_without_identity_is_anon_only()
    {
        await CreateGroupsAsync("MartiAnonChan");

        var resp = await fx.Client.GetAsync("/Marti/api/groups/all");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var rows = ParseRows(await resp.Content.ReadAsStringAsync());

        Assert.NotEmpty(rows);
        Assert.All(rows, r => Assert.Equal(Anon, r.Name));
    }

    [Fact]
    public async Task Put_active_mute_drops_the_channel_from_live_routing_and_unmute_restores_it()
    {
        await CreateGroupsAsync("MartiMuteAis", "MartiMuteAdsb");
        await AddUserAsync("marti_mute_user", "MartiMutePw12");
        await SubscribeAsync("marti_mute_user", "MartiMuteAis", "OUT");
        await SubscribeAsync("marti_mute_user", "MartiMuteAdsb", "OUT");

        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        Assert.Contains("MartiMuteAis", routing.Resolve("marti_mute_user").In);
        Assert.Contains("MartiMuteAdsb", routing.Resolve("marti_mute_user").In);

        // The device deselects MartiMuteAis (receive side = direction OUT).
        var mute = await PutActiveAsync("marti_mute_user", "MartiMutePw12",
            new[] { new { name = "MartiMuteAis", direction = "OUT", active = false } });
        Assert.Equal(HttpStatusCode.OK, mute.StatusCode);

        var set = routing.Resolve("marti_mute_user").In;
        Assert.DoesNotContain("MartiMuteAis", set);
        Assert.Contains("MartiMuteAdsb", set);

        // The membership itself is kept, listed as inactive.
        var rows = await GroupsAllAsync("marti_mute_user", "MartiMutePw12");
        Assert.Contains(rows, r => r.Name == "MartiMuteAis" && r.Direction == "OUT" && !r.Active);
        Assert.Contains(rows, r => r.Name == "MartiMuteAdsb" && r.Direction == "OUT" && r.Active);

        // Toggle back on — no admin re-grant needed.
        var unmute = await PutActiveAsync("marti_mute_user", "MartiMutePw12",
            new[] { new { name = "MartiMuteAis", direction = "OUT", active = true } });
        Assert.Equal(HttpStatusCode.OK, unmute.StatusCode);
        Assert.Contains("MartiMuteAis", routing.Resolve("marti_mute_user").In);
    }

    [Fact]
    public async Task Put_active_muting_every_channel_means_silence_not_broadcast()
    {
        await CreateGroupsAsync("MartiOnlyChan");
        await AddUserAsync("marti_silent_user", "MartiSilentPw1");
        await SubscribeAsync("marti_silent_user", "MartiOnlyChan", "OUT");

        var resp = await PutActiveAsync("marti_silent_user", "MartiSilentPw1",
            new[] { new { name = "MartiOnlyChan", direction = "OUT", active = false } });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        // All assigned receive channels muted → empty IN set, not an __ANON__
        // fallback: deselecting everything must not re-open the broadcast feed.
        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        Assert.Empty(routing.Resolve("marti_silent_user").In);
        Assert.False(routing.Reaches(new[] { Anon }, "marti_silent_user"));
    }

    [Fact]
    public async Task Put_activebits_is_the_complete_active_set_and_mutes_the_rest()
    {
        await CreateGroupsAsync("MartiBitsAis", "MartiBitsAdsb");
        await AddUserAsync("marti_bits_user", "MartiBitsPw12");
        await SubscribeAsync("marti_bits_user", "MartiBitsAis", "OUT");
        await SubscribeAsync("marti_bits_user", "MartiBitsAdsb", "OUT");

        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        Assert.Contains("MartiBitsAis", routing.Resolve("marti_bits_user").In);

        // The device deselects MartiBitsAis: the vector it sends back is every
        // OTHER advertised bitpos (ATAK's channel selector semantics — absent
        // bit = channel off).
        var rows = await GroupsAllAsync("marti_bits_user", "MartiBitsPw12");
        var keepBits = rows.Where(r => r.Name != "MartiBitsAis").Select(r => r.Bitpos).Distinct().ToArray();

        var resp = await PutActiveBitsAsync("marti_bits_user", "MartiBitsPw12", keepBits);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var set = routing.Resolve("marti_bits_user").In;
        Assert.DoesNotContain("MartiBitsAis", set);
        Assert.Contains("MartiBitsAdsb", set);
        var after = await GroupsAllAsync("marti_bits_user", "MartiBitsPw12");
        Assert.Contains(after, r => r.Name == "MartiBitsAis" && r.Direction == "OUT" && !r.Active);

        // Reselecting: the full vector turns everything back on.
        var allBits = after.Select(r => r.Bitpos).Distinct().ToArray();
        var reset = await PutActiveBitsAsync("marti_bits_user", "MartiBitsPw12", allBits);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Contains("MartiBitsAis", routing.Resolve("marti_bits_user").In);
    }

    [Fact]
    public async Task Put_activebits_requires_a_verified_identity()
    {
        await AddUserAsync("marti_bits_badpw", "MartiBitsBadPw1");

        var resp = await PutActiveBitsAsync("marti_bits_badpw", "wrong-password", new[] { 2 });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Put_active_rejects_channels_the_caller_is_not_a_member_of()
    {
        await CreateGroupsAsync("MartiForbiddenChan");
        await AddUserAsync("marti_403_user", "Marti403Pass1");

        var resp = await PutActiveAsync("marti_403_user", "Marti403Pass1",
            new[] { new { name = "MartiForbiddenChan", direction = "OUT", active = false } });

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        Assert.Contains("is not in the MartiForbiddenChan group", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Put_active_requires_a_verified_identity()
    {
        await AddUserAsync("marti_badpw_user", "MartiBadPwPass1");

        var resp = await PutActiveAsync("marti_badpw_user", "wrong-password",
            new[] { new { name = Anon, direction = "OUT", active = false } });

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Group_inherited_channel_deselect_sticks_until_reselected()
    {
        await CreateGroupsAsync("MartiTeamChan");
        await AddUserAsync("marti_team_user", "MartiTeamPw12");
        await GrantViaTeamAsync("marti-team-a", "marti_team_user", "MartiTeamChan");

        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        Assert.Contains("MartiTeamChan", routing.Resolve("marti_team_user").In);

        // The device deselects the group-inherited channel (receive = OUT).
        var mute = await PutActiveAsync("marti_team_user", "MartiTeamPw12",
            new[] { new { name = "MartiTeamChan", direction = "OUT", active = false } });
        Assert.Equal(HttpStatusCode.OK, mute.StatusCode);

        // The feed stops: not routed, and NOT a fall-through to __ANON__ —
        // the only assigned receive channel is muted, so the set is empty.
        Assert.DoesNotContain("MartiTeamChan", routing.Resolve("marti_team_user").In);
        Assert.False(routing.Reaches(new[] { "MartiTeamChan" }, "marti_team_user"));
        Assert.False(routing.Reaches(new[] { Anon }, "marti_team_user"));

        // Still listed (inactive) so the device can toggle it back on.
        var rows = await GroupsAllAsync("marti_team_user", "MartiTeamPw12");
        Assert.Contains(rows, r => r.Name == "MartiTeamChan" && r.Direction == "OUT" && !r.Active);

        // Re-select on the device restores the feed — no admin involved.
        var unmute = await PutActiveAsync("marti_team_user", "MartiTeamPw12",
            new[] { new { name = "MartiTeamChan", direction = "OUT", active = true } });
        Assert.Equal(HttpStatusCode.OK, unmute.StatusCode);
        Assert.Contains("MartiTeamChan", routing.Resolve("marti_team_user").In);
    }

    [Fact]
    public async Task Group_mute_mirror_is_not_a_grant_once_the_group_grant_is_gone()
    {
        await CreateGroupsAsync("MartiTeamGone");
        await AddUserAsync("marti_team_loser", "MartiTeamPw34");
        await GrantViaTeamAsync("marti-team-b", "marti_team_loser", "MartiTeamGone");

        // Device mutes it → a mute-mirror row (CanIn/CanOut false) exists.
        var mute = await PutActiveAsync("marti_team_loser", "MartiTeamPw34",
            new[] { new { name = "MartiTeamGone", direction = "OUT", active = false } });
        Assert.Equal(HttpStatusCode.OK, mute.StatusCode);

        // Admin removes the team's channel grant; the mirror must not keep the
        // channel alive in any direction or listing.
        var channels = fx.Factory.Services.GetRequiredService<
            FrostTak.Application.Admin.IAdminStore<FrostTak.Domain.Access.GroupChannel>>();
        foreach (var gc in (await channels.ListAsync(CancellationToken.None))
                     .Where(c => c.GroupName == "marti-team-b"))
        {
            await channels.DeleteAsync(gc.Id, CancellationToken.None);
        }

        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        await routing.RefreshAsync();

        // No assignment left → plain __ANON__ fallback, channel gone entirely.
        Assert.Equal(new[] { Anon }, routing.Resolve("marti_team_loser").In.ToArray());
        var rows = await GroupsAllAsync("marti_team_loser", "MartiTeamPw34");
        Assert.DoesNotContain(rows, r => r.Name == "MartiTeamGone");

        // And the mirror doesn't authorize toggles anymore either.
        var retoggle = await PutActiveAsync("marti_team_loser", "MartiTeamPw34",
            new[] { new { name = "MartiTeamGone", direction = "OUT", active = true } });
        Assert.Equal(HttpStatusCode.Forbidden, retoggle.StatusCode);
    }

    [Fact]
    public async Task Reaches_treats_empty_out_as_silence_and_null_as_the_anon_lane()
    {
        await AddUserAsync("marti_reach_user", "MartiReachPw12");

        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        await routing.RefreshAsync();

        // null = untagged source → __ANON__ lane, reaches an unassigned user.
        Assert.True(routing.Reaches(null, "marti_reach_user"));

        // EMPTY = a sender who muted every publish channel → reaches nobody,
        // not even __ANON__ receivers.
        Assert.False(routing.Reaches(Array.Empty<string>(), "marti_reach_user"));
        Assert.False(routing.Reaches(Array.Empty<string>(), null));
    }

    /// <summary>
    /// Group-inherited grant setup straight through the admin stores: a team
    /// with one member whose receive (IN) comes only from the team's channel.
    /// </summary>
    private async Task GrantViaTeamAsync(string team, string username, string channel)
    {
        var services = fx.Factory.Services;
        var members = services.GetRequiredService<
            FrostTak.Application.Admin.IAdminStore<FrostTak.Domain.Access.GroupMember>>();
        var channels = services.GetRequiredService<
            FrostTak.Application.Admin.IAdminStore<FrostTak.Domain.Access.GroupChannel>>();
        await members.AddAsync(new FrostTak.Domain.Access.GroupMember
        {
            Id = Guid.NewGuid().ToString("N"), GroupName = team, Username = username,
        }, CancellationToken.None);
        await channels.AddAsync(new FrostTak.Domain.Access.GroupChannel
        {
            Id = Guid.NewGuid().ToString("N"), GroupName = team, Channel = channel, CanIn = true, CanOut = false,
        }, CancellationToken.None);
        await services.GetRequiredService<IChannelRouting>().RefreshAsync();
    }

    private sealed record Row(string Name, string Direction, bool Active, int Bitpos);

    private async Task<List<Row>> GroupsAllAsync(string username, string password)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/Marti/api/groups/all");
        req.Headers.Authorization = BasicHeader(username, password);
        var resp = await fx.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return ParseRows(await resp.Content.ReadAsStringAsync());
    }

    private static List<Row> ParseRows(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("data").EnumerateArray()
            .Select(e => new Row(
                e.GetProperty("name").GetString()!,
                e.GetProperty("direction").GetString()!,
                e.GetProperty("active").GetBoolean(),
                e.GetProperty("bitpos").GetInt32()))
            .ToList();
    }

    private async Task<HttpResponseMessage> PutActiveAsync(string username, string password, object body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, "/Marti/api/groups/active");
        req.Headers.Authorization = BasicHeader(username, password);
        req.Content = OtsHttp.JsonBody(body);
        return await fx.Client.SendAsync(req);
    }

    private async Task<HttpResponseMessage> PutActiveBitsAsync(string username, string password, int[] bits)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, "/Marti/api/groups/activebits?clientUid=TEST-EUD-BITS");
        req.Headers.Authorization = BasicHeader(username, password);
        req.Content = OtsHttp.JsonBody(bits);
        return await fx.Client.SendAsync(req);
    }

    private static AuthenticationHeaderValue BasicHeader(string username, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));

    private async Task CreateGroupsAsync(params string[] names)
    {
        foreach (var name in names)
        {
            var resp = await fx.Client.PostAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
                OtsHttp.JsonBody(new { name }));
            var body = await resp.Content.ReadAsStringAsync();
            Assert.True(
                resp.StatusCode == HttpStatusCode.OK &&
                (body.Contains("\"success\": true") || body.Contains("\"success\":true") ||
                 body.Contains("already exists")),
                $"create group {name}: {(int)resp.StatusCode} {body}");
        }
    }

    private async Task AddUserAsync(string username, string password, string role = "user")
    {
        var resp = await fx.Client.PostAsync(OtsHttp.WithToken("/api/user/add", fx.AdminToken),
            OtsHttp.JsonBody(new
            {
                username,
                password,
                confirm_password = password,
                roles = new[] { role },
            }));
        Assert.True(resp.StatusCode == HttpStatusCode.OK,
            $"/api/user/add {username}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
    }

    /// <summary>OTS group membership append: direction OUT = receive, IN = publish.</summary>
    private async Task SubscribeAsync(string username, string groupName, string direction)
    {
        var resp = await fx.Client.PutAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { users = new[] { username }, group_name = groupName, direction }));
        Assert.True(resp.StatusCode == HttpStatusCode.OK,
            $"subscribe {username} to {groupName} {direction}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
    }
}
