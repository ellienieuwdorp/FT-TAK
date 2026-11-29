using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using Microsoft.Extensions.DependencyInjection;

namespace FrostTak.Api.Tests;

/// <summary>
/// Web self-service channel tuning: GET /api/channels/mine lists the caller's
/// effective grants (direct ∪ group, same assembly as the Marti device
/// selector) with the WEB pseudo-device's own mute overlay, PUT
/// /api/channels/mine/{channel} flips that overlay — reachable by NON-admin
/// signed-in users, 404 on a channel the caller holds no grant in (no
/// membership probing). Web and device tuning are ISOLATED per device: a web
/// tune-out never silences the user's EUDs, and an ATAK deselect never dims
/// the web map.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class ChannelTuningTests(OtsParityFixture fx)
{
    [Fact]
    public async Task Mine_lists_seeded_grant_and_put_sets_the_receive_mute()
    {
        await SeedChannelAndUserAsync("TuneChanA", "tune_user", "TuneUserPass12");
        var token = await fx.LoginAsync("tune_user", "TuneUserPass12");

        // The seeded grant (direction OUT = receive = CanIn) appears, untuned.
        var before = FindChannel(await GetMineAsync(token), "TuneChanA");
        Assert.True(before.GetProperty("canIn").GetBoolean());
        Assert.False(before.GetProperty("canOut").GetBoolean());
        Assert.False(before.GetProperty("mutedIn").GetBoolean());
        Assert.Equal("direct", before.GetProperty("source").GetString());

        // Tune out of receiving — a NON-admin caller toggling their own row.
        var put = await PutMineAsync(token, "TuneChanA", "{\"in\":false}");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var after = FindChannel(await GetMineAsync(token), "TuneChanA");
        Assert.True(after.GetProperty("canIn").GetBoolean());
        Assert.True(after.GetProperty("mutedIn").GetBoolean());
        Assert.False(after.GetProperty("mutedOut").GetBoolean());

        // The web tune-out lives on the "web" overlay only: the user's DEVICE
        // still reads the channel active on the Marti surface.
        var deviceRows = await GroupsAllAsync("tune_user", "TuneUserPass12", "TUNE-EUD-1");
        Assert.Contains(deviceRows, r =>
            r.GetProperty("name").GetString() == "TuneChanA"
            && r.GetProperty("direction").GetString() == "OUT"
            && r.GetProperty("active").GetBoolean());

        // Tune back in — the list reflects it again.
        var restore = await PutMineAsync(token, "TuneChanA", "{\"in\":true}");
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        var restored = FindChannel(await GetMineAsync(token), "TuneChanA");
        Assert.False(restored.GetProperty("mutedIn").GetBoolean());
    }

    [Fact]
    public async Task Web_tune_out_hides_tagged_frames_from_recent_and_restores_on_tune_in()
    {
        await SeedChannelAndUserAsync("TuneChanFeed", "tune_feed_user", "TuneFeedPass12");
        var token = await fx.LoginAsync("tune_feed_user", "TuneFeedPass12");

        var tagged = await IngestAsync("TUNE-FEED-TAGGED", new[] { "TuneChanFeed" });
        Assert.Contains(tagged, await RecentUidsAsync(token));

        var put = await PutMineAsync(token, "TuneChanFeed", "{\"in\":false}");
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.DoesNotContain(tagged, await RecentUidsAsync(token));

        var restore = await PutMineAsync(token, "TuneChanFeed", "{\"in\":true}");
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        Assert.Contains(tagged, await RecentUidsAsync(token));
    }

    [Fact]
    public async Task Device_toggle_leaves_the_web_tuning_untouched()
    {
        await SeedChannelAndUserAsync("TuneChanDev", "tune_dev_user", "TuneDevPass123");
        var token = await fx.LoginAsync("tune_dev_user", "TuneDevPass123");

        // The DEVICE deselects the channel (receive = Marti direction OUT).
        using var req = new HttpRequestMessage(HttpMethod.Put,
            "/Marti/api/groups/active?clientUid=TUNE-EUD-2")
        {
            Content = new StringContent(
                "[{\"name\":\"TuneChanDev\",\"direction\":\"OUT\",\"active\":false}]",
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("tune_dev_user:TuneDevPass123")));
        var resp = await fx.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        // The web view is a different device: /channels/mine stays unmuted and
        // the tagged feed keeps flowing to the browser.
        var mine = FindChannel(await GetMineAsync(token), "TuneChanDev");
        Assert.False(mine.GetProperty("mutedIn").GetBoolean());
        var tagged = await IngestAsync("TUNE-DEV-TAGGED", new[] { "TuneChanDev" });
        Assert.Contains(tagged, await RecentUidsAsync(token));
    }

    [Fact]
    public async Task Put_on_an_unheld_channel_is_404()
    {
        await SeedChannelAndUserAsync("TuneChanB", "tune_user_b", "TuneUserPass13");
        var token = await fx.LoginAsync("tune_user_b", "TuneUserPass13");

        var resp = await PutMineAsync(token, "TuneChanSomeoneElses", "{\"in\":false}");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Mine_requires_authentication()
    {
        var resp = await fx.Client.GetAsync("/api/channels/mine");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    // --- plumbing (seed pattern mirrors WebChannelScopeTests) ---

    private async Task<JsonDocument> GetMineAsync(string token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/channels/mine");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var resp = await fx.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
    }

    private async Task<HttpResponseMessage> PutMineAsync(string token, string channel, string json)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/channels/mine/{Uri.EscapeDataString(channel)}")
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return await fx.Client.SendAsync(req);
    }

    private async Task<List<JsonElement>> GroupsAllAsync(string username, string password, string clientUid)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"/Marti/api/groups/all?clientUid={Uri.EscapeDataString(clientUid)}");
        req.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
        var resp = await fx.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("data").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private async Task<string> IngestAsync(string uid, string[]? channels)
    {
        var now = DateTimeOffset.UtcNow;
        var xml = $"<event version=\"2.0\" uid=\"{uid}\" type=\"a-f-G\" how=\"m-g\" " +
                  $"time=\"{now:yyyy-MM-ddTHH:mm:ss.fffZ}\" start=\"{now:yyyy-MM-ddTHH:mm:ss.fffZ}\" " +
                  $"stale=\"{now.AddMinutes(10):yyyy-MM-ddTHH:mm:ss.fffZ}\">" +
                  "<point lat=\"51.0\" lon=\"5.0\" hae=\"0\" ce=\"10\" le=\"10\"/>" +
                  $"<detail><contact callsign=\"{uid}\"/></detail></event>";
        var ingest = fx.Factory.Services
            .GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
        var result = await ingest.HandleAsync(new IngestCotCommand(xml, "test:tuning", channels), CancellationToken.None);
        Assert.True(result.Accepted, $"ingest {uid}: {result.Reason}");
        return uid;
    }

    private async Task<HashSet<string>> RecentUidsAsync(string token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/cot/recent?limit=500");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var resp = await fx.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("uid").GetString()!)
            .ToHashSet();
    }

    private static JsonElement FindChannel(JsonDocument mine, string name)
    {
        using (mine)
        {
            foreach (var c in mine.RootElement.GetProperty("channels").EnumerateArray())
            {
                if (c.GetProperty("channel").GetString() == name)
                {
                    return c.Clone();
                }
            }

            Assert.Fail($"channel {name} not in /api/channels/mine: {mine.RootElement.GetRawText()}");
            throw new InvalidOperationException(); // unreachable
        }
    }

    private async Task SeedChannelAndUserAsync(string channel, string username, string password)
    {
        var create = await fx.Client.PostAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { name = channel }));
        Assert.True(create.StatusCode == HttpStatusCode.OK,
            $"create group {channel}: {(int)create.StatusCode} {await create.Content.ReadAsStringAsync()}");

        var add = await fx.Client.PostAsync(OtsHttp.WithToken("/api/user/add", fx.AdminToken),
            OtsHttp.JsonBody(new { username, password, confirm_password = password, roles = new[] { "user" } }));
        Assert.True(add.StatusCode == HttpStatusCode.OK,
            $"/api/user/add {username}: {(int)add.StatusCode} {await add.Content.ReadAsStringAsync()}");

        // OTS membership append, direction OUT = receive (CanIn).
        var sub = await fx.Client.PutAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { users = new[] { username }, group_name = channel, direction = "OUT" }));
        Assert.True(sub.StatusCode == HttpStatusCode.OK,
            $"subscribe {username} to {channel}: {(int)sub.StatusCode} {await sub.Content.ReadAsStringAsync()}");
    }
}
