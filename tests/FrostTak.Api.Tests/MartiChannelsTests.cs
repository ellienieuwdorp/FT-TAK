using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FrostTak.Api.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FrostTak.Api.Tests;

/// <summary>
/// The device-facing Marti channel surface: GET /Marti/api/groups/all must be
/// scoped to the caller's RBAC memberships (admins included — an admin DEVICE
/// sees only its own subscriptions), fall back to __ANON__ for identity-less or
/// membership-less callers, and PUT /Marti/api/groups/active (the ATAK channel
/// toggles) must persist mutes that live CoT routing honours — on THE SENDING
/// DEVICE's overlay only (keyed by clientUid; uid-less callers share the
/// "device:default" lane): the user's other devices and the base grant set
/// stay untouched.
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
        Assert.Contains("MartiMuteAis", routing.Resolve("marti_mute_user", null).In);
        Assert.Contains("MartiMuteAdsb", routing.Resolve("marti_mute_user", null).In);

        // The device deselects MartiMuteAis (receive side = direction OUT).
        // No clientUid → write AND read ride the "device:default" lane, so a
        // uid-less legacy client still sees its own toggles round-trip.
        var mute = await PutActiveAsync("marti_mute_user", "MartiMutePw12",
            new[] { new { name = "MartiMuteAis", direction = "OUT", active = false } });
        Assert.Equal(HttpStatusCode.OK, mute.StatusCode);

        var set = routing.Resolve("marti_mute_user", null).In;
        Assert.DoesNotContain("MartiMuteAis", set);
        Assert.Contains("MartiMuteAdsb", set);

        // The grant itself is untouched: the base set and every OTHER device
        // keep the channel — only the toggling device's lane went quiet.
        Assert.Contains("MartiMuteAis", routing.Resolve("marti_mute_user").In);
        Assert.Contains("MartiMuteAis", routing.Resolve("marti_mute_user", "SOME-OTHER-EUD").In);

        // The membership itself is kept, listed as inactive on this lane.
        var rows = await GroupsAllAsync("marti_mute_user", "MartiMutePw12");
        Assert.Contains(rows, r => r.Name == "MartiMuteAis" && r.Direction == "OUT" && !r.Active);
        Assert.Contains(rows, r => r.Name == "MartiMuteAdsb" && r.Direction == "OUT" && r.Active);

        // Toggle back on — no admin re-grant needed.
        var unmute = await PutActiveAsync("marti_mute_user", "MartiMutePw12",
            new[] { new { name = "MartiMuteAis", direction = "OUT", active = true } });
        Assert.Equal(HttpStatusCode.OK, unmute.StatusCode);
        Assert.Contains("MartiMuteAis", routing.Resolve("marti_mute_user", null).In);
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

        // All assigned receive channels muted → empty IN set FOR THIS DEVICE,
        // not an __ANON__ fallback: deselecting everything must not re-open
        // the broadcast feed.
        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        Assert.Empty(routing.Resolve("marti_silent_user", null).In);
        Assert.False(routing.Reaches(new[] { Anon }, "marti_silent_user", null));
    }

    [Fact]
    public async Task Put_activebits_is_the_complete_active_set_and_mutes_the_rest()
    {
        await CreateGroupsAsync("MartiBitsAis", "MartiBitsAdsb");
        await AddUserAsync("marti_bits_user", "MartiBitsPw12");
        await SubscribeAsync("marti_bits_user", "MartiBitsAis", "OUT");
        await SubscribeAsync("marti_bits_user", "MartiBitsAdsb", "OUT");

        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        Assert.Contains("MartiBitsAis", routing.Resolve("marti_bits_user", "TEST-EUD-BITS").In);

        // The device deselects MartiBitsAis: the vector it sends back is every
        // OTHER advertised bitpos (ATAK's channel selector semantics — absent
        // bit = channel off).
        var rows = await GroupsAllAsync("marti_bits_user", "MartiBitsPw12", "TEST-EUD-BITS");
        var keepBits = rows.Where(r => r.Name != "MartiBitsAis").Select(r => r.Bitpos).Distinct().ToArray();

        var resp = await PutActiveBitsAsync("marti_bits_user", "MartiBitsPw12", keepBits);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        // THE core per-device assertion: the sending uid's lane went quiet…
        var set = routing.Resolve("marti_bits_user", "TEST-EUD-BITS").In;
        Assert.DoesNotContain("MartiBitsAis", set);
        Assert.Contains("MartiBitsAdsb", set);
        var after = await GroupsAllAsync("marti_bits_user", "MartiBitsPw12", "TEST-EUD-BITS");
        Assert.Contains(after, r => r.Name == "MartiBitsAis" && r.Direction == "OUT" && !r.Active);

        // …while another uid and the uid-less lane still read it active.
        var other = await GroupsAllAsync("marti_bits_user", "MartiBitsPw12", "TEST-EUD-OTHER");
        Assert.Contains(other, r => r.Name == "MartiBitsAis" && r.Direction == "OUT" && r.Active);
        var uidless = await GroupsAllAsync("marti_bits_user", "MartiBitsPw12");
        Assert.Contains(uidless, r => r.Name == "MartiBitsAis" && r.Direction == "OUT" && r.Active);
        Assert.Contains("MartiBitsAis", routing.Resolve("marti_bits_user").In);

        // The audit trail names the device and keeps the raw client uid.
        var audit = fx.Factory.Services.GetRequiredService<FrostTak.Api.Events.AuditLog>();
        Assert.Contains(audit.Recent(), a =>
            a.Actor == "marti_bits_user" && a.Action == "channel.toggle"
            && a.Detail != null && a.Detail.StartsWith("device=TEST-EUD-BITS")
            && a.Client == "TEST-EUD-BITS");

        // Reselecting: the full vector turns everything back on.
        var allBits = after.Select(r => r.Bitpos).Distinct().ToArray();
        var reset = await PutActiveBitsAsync("marti_bits_user", "MartiBitsPw12", allBits);
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.Contains("MartiBitsAis", routing.Resolve("marti_bits_user", "TEST-EUD-BITS").In);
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
        Assert.Contains("MartiTeamChan", routing.Resolve("marti_team_user", null).In);

        // The device deselects the group-inherited channel (receive = OUT).
        var mute = await PutActiveAsync("marti_team_user", "MartiTeamPw12",
            new[] { new { name = "MartiTeamChan", direction = "OUT", active = false } });
        Assert.Equal(HttpStatusCode.OK, mute.StatusCode);

        // The feed stops ON THIS DEVICE's lane: not routed, and NOT a
        // fall-through to __ANON__ — the only assigned receive channel is
        // muted, so the set is empty. The group's other members and the
        // user's other devices are untouched.
        Assert.DoesNotContain("MartiTeamChan", routing.Resolve("marti_team_user", null).In);
        Assert.False(routing.Reaches(new[] { "MartiTeamChan" }, "marti_team_user", null));
        Assert.False(routing.Reaches(new[] { Anon }, "marti_team_user", null));
        Assert.Contains("MartiTeamChan", routing.Resolve("marti_team_user", "TEAM-EUD-B").In);

        // Still listed (inactive) so the device can toggle it back on.
        var rows = await GroupsAllAsync("marti_team_user", "MartiTeamPw12");
        Assert.Contains(rows, r => r.Name == "MartiTeamChan" && r.Direction == "OUT" && !r.Active);

        // Re-select on the device restores the feed — no admin involved.
        var unmute = await PutActiveAsync("marti_team_user", "MartiTeamPw12",
            new[] { new { name = "MartiTeamChan", direction = "OUT", active = true } });
        Assert.Equal(HttpStatusCode.OK, unmute.StatusCode);
        Assert.Contains("MartiTeamChan", routing.Resolve("marti_team_user", null).In);
    }

    [Fact]
    public async Task Group_mute_overlay_is_not_a_grant_once_the_group_grant_is_gone()
    {
        await CreateGroupsAsync("MartiTeamGone");
        await AddUserAsync("marti_team_loser", "MartiTeamPw34");
        await GrantViaTeamAsync("marti-team-b", "marti_team_loser", "MartiTeamGone");

        // Device mutes it → an overlay row exists; user_channels stays empty
        // (toggles never materialise grants or mirrors anymore).
        var mute = await PutActiveAsync("marti_team_loser", "MartiTeamPw34",
            new[] { new { name = "MartiTeamGone", direction = "OUT", active = false } });
        Assert.Equal(HttpStatusCode.OK, mute.StatusCode);
        var subs = fx.Factory.Services.GetRequiredService<
            FrostTak.Application.Admin.IAdminStore<FrostTak.Domain.Access.UserChannel>>();
        Assert.DoesNotContain(await subs.ListAsync(CancellationToken.None),
            s => s.Username == "marti_team_loser");

        // Admin removes the team's channel grant; the overlay must not keep
        // the channel alive in any direction or listing.
        var channels = fx.Factory.Services.GetRequiredService<
            FrostTak.Application.Admin.IAdminStore<FrostTak.Domain.Access.GroupChannel>>();
        foreach (var gc in (await channels.ListAsync(CancellationToken.None))
                     .Where(c => c.GroupName == "marti-team-b"))
        {
            await channels.DeleteAsync(gc.Id, CancellationToken.None);
        }

        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        await routing.RefreshAsync();

        // No assignment left → plain __ANON__ fallback, channel gone entirely
        // (the stale overlay row is inert — it mutes a channel the fallback
        // never contains).
        Assert.Equal(new[] { Anon }, routing.Resolve("marti_team_loser", null).In.ToArray());
        var rows = await GroupsAllAsync("marti_team_loser", "MartiTeamPw34");
        Assert.DoesNotContain(rows, r => r.Name == "MartiTeamGone");

        // And the overlay doesn't authorize toggles anymore either.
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

    [Fact]
    public async Task Anon_fallback_toggle_rides_the_device_overlay_without_a_grant_row()
    {
        await AddUserAsync("marti_anon_tuner", "MartiAnonPw123");

        // Membership-less device deselects the __ANON__ receive fallback.
        var mute = await PutActiveAsync("marti_anon_tuner", "MartiAnonPw123",
            new[] { new { name = Anon, direction = "OUT", active = false } }, "ANON-EUD-A");
        Assert.Equal(HttpStatusCode.OK, mute.StatusCode);

        // Round-trips per device: muted on A, untouched on B.
        var a = await GroupsAllAsync("marti_anon_tuner", "MartiAnonPw123", "ANON-EUD-A");
        Assert.Contains(a, r => r.Name == Anon && r.Direction == "OUT" && !r.Active);
        var b = await GroupsAllAsync("marti_anon_tuner", "MartiAnonPw123", "ANON-EUD-B");
        Assert.Contains(b, r => r.Name == Anon && r.Direction == "OUT" && r.Active);

        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        Assert.Empty(routing.Resolve("marti_anon_tuner", "ANON-EUD-A").In);
        Assert.Contains(Anon, routing.Resolve("marti_anon_tuner", "ANON-EUD-B").In);

        // No user_channels materialisation: the toggle is overlay-only.
        using var subsReq = new HttpRequestMessage(
            HttpMethod.Get, "/api/users/marti_anon_tuner/channels");
        subsReq.Headers.Authorization =
            new AuthenticationHeaderValue("Bearer", fx.AdminToken);
        var subsJson = await (await fx.Client.SendAsync(subsReq)).Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(subsJson);
        Assert.Equal(0, doc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Admin_direct_grant_clears_the_channels_overlays_on_every_device()
    {
        await CreateGroupsAsync("MartiRegrant");
        await AddUserAsync("marti_regrant_user", "MartiRegrantPw1");
        await SubscribeAsync("marti_regrant_user", "MartiRegrant", "OUT");

        foreach (var uid in new[] { "REGRANT-EUD-A", "REGRANT-EUD-B" })
        {
            var mute = await PutActiveAsync("marti_regrant_user", "MartiRegrantPw1",
                new[] { new { name = "MartiRegrant", direction = "OUT", active = false } }, uid);
            Assert.Equal(HttpStatusCode.OK, mute.StatusCode);
        }

        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        Assert.DoesNotContain("MartiRegrant", routing.Resolve("marti_regrant_user", "REGRANT-EUD-A").In);

        // The admin re-grants the channel directly: a fresh grant must deliver
        // on every device, so both overlays die.
        var put = new HttpRequestMessage(HttpMethod.Put,
            "/api/users/marti_regrant_user/channels/MartiRegrant")
        {
            Content = OtsHttp.JsonBody(new { canIn = true, canOut = true }),
        };
        put.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fx.AdminToken);
        var grant = await fx.Client.SendAsync(put);
        Assert.Equal(HttpStatusCode.OK, grant.StatusCode);

        Assert.Contains("MartiRegrant", routing.Resolve("marti_regrant_user", "REGRANT-EUD-A").In);
        Assert.Contains("MartiRegrant", routing.Resolve("marti_regrant_user", "REGRANT-EUD-B").In);
        var mutes = fx.Factory.Services.GetRequiredService<
            FrostTak.Application.Admin.IAdminStore<FrostTak.Domain.Access.DeviceChannelMute>>();
        Assert.DoesNotContain(await mutes.ListAsync(CancellationToken.None),
            m => m.Username == "marti_regrant_user" && m.Channel == "MartiRegrant");
    }

    [Fact]
    public async Task Channel_delete_removes_its_device_overlays()
    {
        await CreateGroupsAsync("MartiDoomedChan");
        await AddUserAsync("marti_doomed_user", "MartiDoomedPw12");
        await SubscribeAsync("marti_doomed_user", "MartiDoomedChan", "OUT");

        var mute = await PutActiveAsync("marti_doomed_user", "MartiDoomedPw12",
            new[] { new { name = "MartiDoomedChan", direction = "OUT", active = false } }, "DOOMED-EUD");
        Assert.Equal(HttpStatusCode.OK, mute.StatusCode);

        var del = new HttpRequestMessage(HttpMethod.Delete, "/api/channels/MartiDoomedChan");
        del.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fx.AdminToken);
        var resp = await fx.Client.SendAsync(del);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var mutes = fx.Factory.Services.GetRequiredService<
            FrostTak.Application.Admin.IAdminStore<FrostTak.Domain.Access.DeviceChannelMute>>();
        Assert.DoesNotContain(await mutes.ListAsync(CancellationToken.None),
            m => m.Channel == "MartiDoomedChan");
    }

    [Fact]
    public async Task Startup_sweep_clears_legacy_user_channel_mutes_and_mirror_rows()
    {
        // Simulate a pre-overlay database: re-add the dropped Muted columns,
        // insert a muted grant and a mute-mirror row (CanIn/CanOut both false),
        // then re-run the bootstrap. The sweep must zero the legacy flags and
        // delete the mirror while the real grant survives (audible — routing no
        // longer reads the legacy columns at all).
        var dbf = fx.Factory.Services.GetRequiredService<
            Microsoft.EntityFrameworkCore.IDbContextFactory<FrostTak.Infrastructure.Persistence.TakDbContext>>();
        await using (var db = await dbf.CreateDbContextAsync())
        {
            foreach (var col in new[] { "MutedIn", "MutedOut" })
            {
                try
                {
                    await db.Database.ExecuteSqlRawAsync(
                        $"ALTER TABLE user_channels ADD COLUMN \"{col}\" INTEGER NOT NULL DEFAULT 0");
                }
                catch
                {
                    // already added by an earlier run of this fact
                }
            }

            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO user_channels (\"Id\", \"Username\", \"Channel\", \"CanIn\", \"CanOut\", \"MutedIn\", \"MutedOut\") " +
                "VALUES ('legacy-grant-row', 'legacy_mute_user', 'LegacyChan', 1, 0, 1, 0), " +
                "('legacy-mirror-row', 'legacy_mute_user', 'LegacyTeamChan', 0, 0, 1, 0)");
        }

        await FrostTak.Infrastructure.Persistence.TakDbContext.EnsureCreatedAsync(dbf);

        await using (var db = await dbf.CreateDbContextAsync())
        {
            Assert.Null(await db.UserChannels.FirstOrDefaultAsync(u => u.Id == "legacy-mirror-row"));
            Assert.NotNull(await db.UserChannels.FirstOrDefaultAsync(u => u.Id == "legacy-grant-row"));
        }

        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        await routing.RefreshAsync();
        Assert.Contains("LegacyChan", routing.Resolve("legacy_mute_user", null).In);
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

    private async Task<List<Row>> GroupsAllAsync(string username, string password, string? clientUid = null)
    {
        var url = clientUid is null
            ? "/Marti/api/groups/all"
            : $"/Marti/api/groups/all?clientUid={Uri.EscapeDataString(clientUid)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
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

    private async Task<HttpResponseMessage> PutActiveAsync(
        string username, string password, object body, string? clientUid = null)
    {
        var url = clientUid is null
            ? "/Marti/api/groups/active"
            : $"/Marti/api/groups/active?clientUid={Uri.EscapeDataString(clientUid)}";
        using var req = new HttpRequestMessage(HttpMethod.Put, url);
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
