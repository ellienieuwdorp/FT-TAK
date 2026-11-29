using System.Net;
using System.Text.Json;

namespace FrostTak.Api.Tests;

/// <summary>
/// Web self-service channel tuning: GET /api/channels/mine lists the caller's
/// effective grants (direct ∪ group, same assembly as the Marti device
/// selector), PUT /api/channels/mine/{channel} flips the caller's own per-user
/// mute flags — reachable by NON-admin signed-in users, 404 on a channel the
/// caller holds no grant in (no membership probing).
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

        // Tune back in — the list reflects it again.
        var restore = await PutMineAsync(token, "TuneChanA", "{\"in\":true}");
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        var restored = FindChannel(await GetMineAsync(token), "TuneChanA");
        Assert.False(restored.GetProperty("mutedIn").GetBoolean());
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
