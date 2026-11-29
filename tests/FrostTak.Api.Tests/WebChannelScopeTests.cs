using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using FrostTak.Api.Security;
using FrostTak.Application.Cot;
using FrostTak.Application.Cqrs;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace FrostTak.Api.Tests;

/// <summary>
/// RBAC scoping of the WEB surface: GET /api/cot/recent and the /hub/cot
/// SignalR feed deliver only the __ANON__ lane plus the caller's member
/// channels minus the "web" pseudo-device's own tuning — administrators
/// included (no special-casing), EUD overlays never bleed in. Presence stays
/// visible through its publish channels (__ANON__ / all-channels), not via a
/// type exemption.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class WebChannelScopeTests(OtsParityFixture fx)
{
    private const string Anon = "__ANON__";

    [Fact]
    public async Task Cot_recent_is_scoped_to_the_callers_channels()
    {
        await SeedChannelAndUserAsync("WebScopeChanA", "web_member", "WebMemberPw12");
        await AddUserAsync("web_outsider", "WebOutsiderPw1");

        var tagged = await IngestAsync("WEB-SCOPE-TAGGED", new[] { "WebScopeChanA" });
        var anon = await IngestAsync("WEB-SCOPE-ANON", null);
        // Plugin-style presence: published into every channel INCLUDING __ANON__
        // — visible to everyone through its channels, no type exemption needed.
        var presence = await IngestAsync("WEB-SCOPE-PRESENCE", new[] { "WebScopeChanA", Anon }, type: "a-f-G-U-C");

        var memberToken = await fx.LoginAsync("web_member", "WebMemberPw12");
        var outsiderToken = await fx.LoginAsync("web_outsider", "WebOutsiderPw1");

        var memberUids = await RecentUidsAsync(memberToken);
        Assert.Contains(tagged, memberUids);
        Assert.Contains(anon, memberUids);
        Assert.Contains(presence, memberUids);

        var outsiderUids = await RecentUidsAsync(outsiderToken);
        Assert.DoesNotContain(tagged, outsiderUids);
        Assert.Contains(anon, outsiderUids);      // __ANON__ lane flows to everyone
        Assert.Contains(presence, outsiderUids);  // presence reaches via its __ANON__ tag

        // Admin not special-cased: the fixture admin has no WebScopeChanA
        // membership, so the tagged frame is hidden from it too.
        var adminUids = await RecentUidsAsync(fx.AdminToken);
        Assert.DoesNotContain(tagged, adminUids);
        Assert.Contains(anon, adminUids);
    }

    [Fact]
    public async Task Cot_recent_requires_authentication()
    {
        var resp = await fx.Client.GetAsync("/api/cot/recent");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Hub_feed_is_scoped_live_and_follows_membership_changes()
    {
        await SeedChannelAndUserAsync("WebScopeChanB", "web_hub_member", "WebHubMemberPw1");
        await AddUserAsync("web_hub_outsider", "WebHubOutsidPw1");

        var memberToken = await fx.LoginAsync("web_hub_member", "WebHubMemberPw1");
        var outsiderToken = await fx.LoginAsync("web_hub_outsider", "WebHubOutsidPw1");

        await using var member = await ConnectAsync(memberToken);
        await using var outsider = await ConnectAsync(outsiderToken);
        var memberSeen = Capture(member.Connection);
        var outsiderSeen = Capture(outsider.Connection);

        var tagged = await IngestAsync("WEB-HUB-TAGGED", new[] { "WebScopeChanB" });
        var anon = await IngestAsync("WEB-HUB-ANON", null);

        await WaitForAsync(() => memberSeen.ContainsKey(tagged) && memberSeen.ContainsKey(anon)
                                 && outsiderSeen.ContainsKey(anon));
        Assert.False(outsiderSeen.ContainsKey(tagged),
            "a non-member session received a channel-tagged frame over SignalR");

        // Membership change applies to the LIVE connection (routing Changed
        // hook re-resolves visible sets — no reconnect, no polling window).
        await SubscribeAsync("web_hub_outsider", "WebScopeChanB");
        var tagged2 = await IngestAsync("WEB-HUB-TAGGED-2", new[] { "WebScopeChanB" });
        await WaitForAsync(() => outsiderSeen.ContainsKey(tagged2));
    }

    [Fact]
    public async Task Hub_without_token_gets_only_the_anon_lane()
    {
        await using var anonConn = await ConnectAsync(token: null);
        var seen = Capture(anonConn.Connection);

        var tagged = await IngestAsync("WEB-HUB-ANON-TAGGED", new[] { "WebScopeChanC" });
        var anon = await IngestAsync("WEB-HUB-ANON-PLAIN", null);

        await WaitForAsync(() => seen.ContainsKey(anon));
        Assert.False(seen.ContainsKey(tagged), "an anonymous session received a channel-tagged frame");
    }

    [Fact]
    public async Task Device_overlay_mute_does_not_affect_web_visibility()
    {
        await SeedChannelAndUserAsync("WebScopeChanD", "web_dev_member", "WebDevMemberP1");
        var token = await fx.LoginAsync("web_dev_member", "WebDevMemberP1");

        // The user's EUD deselects the channel (receive = Marti direction OUT).
        using var req = new HttpRequestMessage(HttpMethod.Put,
            "/Marti/api/groups/active?clientUid=WEB-SCOPE-EUD")
        {
            Content = new StringContent(
                "[{\"name\":\"WebScopeChanD\",\"direction\":\"OUT\",\"active\":false}]",
                System.Text.Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(
                System.Text.Encoding.UTF8.GetBytes("web_dev_member:WebDevMemberP1")));
        var put = await fx.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        // The web session rides the "web" overlay, not the EUD's — the tagged
        // frame stays visible on the web surface.
        var tagged = await IngestAsync("WEB-SCOPE-DEV-TAGGED", new[] { "WebScopeChanD" });
        Assert.Contains(tagged, await RecentUidsAsync(token));
    }

    [Fact]
    public async Task Anon_lane_stays_visible_when_web_muted()
    {
        // A grants-less user CAN write a web receive-mute on the __ANON__
        // fallback, but the web rule re-adds __ANON__ unconditionally (own
        // markers and the roster must never vanish) — the mute is reported by
        // /channels/mine yet has no web-visibility effect.
        await AddUserAsync("web_anon_muter", "WebAnonMuterP1");
        var token = await fx.LoginAsync("web_anon_muter", "WebAnonMuterP1");

        using var req = new HttpRequestMessage(HttpMethod.Put, "/api/channels/mine/__ANON__")
        {
            Content = new StringContent("{\"in\":false}", System.Text.Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var put = await fx.Client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var mineReq = new HttpRequestMessage(HttpMethod.Get, "/api/channels/mine");
        mineReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var mineResp = await fx.Client.SendAsync(mineReq);
        Assert.Equal(HttpStatusCode.OK, mineResp.StatusCode);
        using var mine = JsonDocument.Parse(await mineResp.Content.ReadAsStringAsync());
        var anonRow = mine.RootElement.GetProperty("channels").EnumerateArray()
            .Single(c => c.GetProperty("channel").GetString() == Anon);
        Assert.True(anonRow.GetProperty("mutedIn").GetBoolean());

        var anon = await IngestAsync("WEB-ANON-MUTED-PLAIN", null);
        var anonTagged = await IngestAsync("WEB-ANON-MUTED-TAGGED", new[] { Anon });
        var uids = await RecentUidsAsync(token);
        Assert.Contains(anon, uids);
        Assert.Contains(anonTagged, uids);
    }

    // --- plumbing ---

    private sealed class HubHandle(HubConnection connection) : IAsyncDisposable
    {
        public HubConnection Connection => connection;

        public async ValueTask DisposeAsync() => await connection.DisposeAsync();
    }

    private async Task<HubHandle> ConnectAsync(string? token)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(fx.Factory.Server.BaseAddress, "hub/cot"), options =>
            {
                options.HttpMessageHandlerFactory = _ => fx.Factory.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling; // TestServer-safe
                if (token is not null)
                {
                    options.AccessTokenProvider = () => Task.FromResult<string?>(token);
                }
            })
            .Build();
        await connection.StartAsync();
        return new HubHandle(connection);
    }

    private static ConcurrentDictionary<string, bool> Capture(HubConnection connection)
    {
        var seen = new ConcurrentDictionary<string, bool>();
        connection.On<JsonElement>("cot", frame =>
        {
            if (frame.TryGetProperty("uid", out var uid) && uid.GetString() is { } u)
            {
                seen[u] = true;
            }
        });
        return seen;
    }

    // Generous timeout: SignalR long-polling through TestServer starves under
    // parallel-suite CPU load; only the (short) negative-assertion grace below
    // bounds how long a PASSING run takes.
    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 30_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out waiting for expected SignalR frames");
            await Task.Delay(100);
        }

        // Grace period so a frame that SHOULDN'T arrive has had time to.
        await Task.Delay(300);
    }

    private async Task<string> IngestAsync(string uid, string[]? channels, string type = "a-f-G")
    {
        var now = DateTimeOffset.UtcNow;
        var xml = $"<event version=\"2.0\" uid=\"{uid}\" type=\"{type}\" how=\"m-g\" " +
                  $"time=\"{now:yyyy-MM-ddTHH:mm:ss.fffZ}\" start=\"{now:yyyy-MM-ddTHH:mm:ss.fffZ}\" " +
                  $"stale=\"{now.AddMinutes(10):yyyy-MM-ddTHH:mm:ss.fffZ}\">" +
                  "<point lat=\"51.0\" lon=\"5.0\" hae=\"0\" ce=\"10\" le=\"10\"/>" +
                  $"<detail><contact callsign=\"{uid}\"/></detail></event>";
        var ingest = fx.Factory.Services
            .GetRequiredService<ICommandHandler<IngestCotCommand, IngestResult>>();
        var result = await ingest.HandleAsync(new IngestCotCommand(xml, "test:webscope", channels), CancellationToken.None);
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

    private async Task SeedChannelAndUserAsync(string channel, string username, string password)
    {
        var create = await fx.Client.PostAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { name = channel }));
        Assert.True(create.StatusCode == HttpStatusCode.OK,
            $"create group {channel}: {(int)create.StatusCode} {await create.Content.ReadAsStringAsync()}");
        await AddUserAsync(username, password);
        await SubscribeAsync(username, channel);
    }

    private async Task AddUserAsync(string username, string password)
    {
        var resp = await fx.Client.PostAsync(OtsHttp.WithToken("/api/user/add", fx.AdminToken),
            OtsHttp.JsonBody(new { username, password, confirm_password = password, roles = new[] { "user" } }));
        Assert.True(resp.StatusCode == HttpStatusCode.OK,
            $"/api/user/add {username}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
    }

    /// <summary>OTS membership append, direction OUT = receive (CanIn).</summary>
    private async Task SubscribeAsync(string username, string channel)
    {
        var resp = await fx.Client.PutAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { users = new[] { username }, group_name = channel, direction = "OUT" }));
        Assert.True(resp.StatusCode == HttpStatusCode.OK,
            $"subscribe {username} to {channel}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
    }
}
