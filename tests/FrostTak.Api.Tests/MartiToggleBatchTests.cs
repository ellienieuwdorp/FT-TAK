using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FrostTak.Api.Security;
using Microsoft.Extensions.DependencyInjection;

namespace FrostTak.Api.Tests;

/// <summary>
/// PUT /Marti/api/groups/active with the batch shape the real ATAK device
/// sends (captured live): rows for BOTH directions of every channel — including
/// directions the caller holds no grant in — with created as epoch millis and
/// stale cached bitpos values. The unheld-direction rows must be skipped, NOT
/// fail the whole batch: the all-or-nothing 403 is what silently discarded the
/// user's real _AIS_ mute ("untick AIS → AIS comes back").
/// </summary>
[Collection(OtsParityCollection.Name)]
public class MartiToggleBatchTests(OtsParityFixture fx)
{
    [Fact]
    public async Task Atak_shaped_batch_with_synthesized_directions_applies_the_held_toggles()
    {
        await CreateGroupAsync("BatchChanA");
        await AddUserAsync("marti_batch_user", "MartiBatchPw12");
        await SubscribeAsync("marti_batch_user", "BatchChanA"); // receive only (direction OUT)

        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        Assert.Contains("BatchChanA", routing.Resolve("marti_batch_user", "ANDROID-batchtest").In);

        // Byte-shape of the captured device PUT: both directions per channel,
        // created as a NUMBER (epoch millis), stale bitpos, the __ANON__
        // publish fallback row — the user deselects only BatchChanA/OUT.
        var body = """
            [
              {"name":"BatchChanA","direction":"IN","created":1795824000000,"type":"SYSTEM","bitpos":5,"active":true},
              {"name":"BatchChanA","direction":"OUT","created":1795824000000,"type":"SYSTEM","bitpos":5,"active":false},
              {"name":"__ANON__","direction":"IN","created":1795824000000,"type":"SYSTEM","bitpos":2,"active":true}
            ]
            """;
        var resp = await PutActiveAsync("marti_batch_user", "MartiBatchPw12", body);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        // The held direction's mute applied ON THE SENDING DEVICE's lane; the
        // synthesized IN row was skipped without granting publish. The base
        // grant set keeps the channel — nothing user-wide moved.
        var set = routing.Resolve("marti_batch_user", "ANDROID-batchtest");
        Assert.DoesNotContain("BatchChanA", set.In);
        Assert.DoesNotContain("BatchChanA", set.Out);
        Assert.Contains("BatchChanA", routing.Resolve("marti_batch_user").In);

        // Re-enable through the same ATAK-shaped batch.
        var reenable = await PutActiveAsync("marti_batch_user", "MartiBatchPw12", body.Replace(
            "\"direction\":\"OUT\",\"created\":1795824000000,\"type\":\"SYSTEM\",\"bitpos\":5,\"active\":false",
            "\"direction\":\"OUT\",\"created\":1795824000000,\"type\":\"SYSTEM\",\"bitpos\":5,\"active\":true"));
        Assert.Equal(HttpStatusCode.OK, reenable.StatusCode);
        Assert.Contains("BatchChanA", routing.Resolve("marti_batch_user", "ANDROID-batchtest").In);
    }

    [Fact]
    public async Task Wholly_unheld_channels_still_reject_the_batch()
    {
        await CreateGroupAsync("BatchChanB");
        await CreateGroupAsync("BatchChanForbidden");
        await AddUserAsync("marti_batch_403", "MartiBatch403P1");
        await SubscribeAsync("marti_batch_403", "BatchChanB");

        var body = """
            [
              {"name":"BatchChanForbidden","direction":"OUT","active":false},
              {"name":"BatchChanB","direction":"OUT","active":false}
            ]
            """;
        var resp = await PutActiveAsync("marti_batch_403", "MartiBatch403P1", body);

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        // All-or-nothing: the held toggle after the rejected entry must NOT
        // have been applied (check the sending device's own lane).
        var routing = fx.Factory.Services.GetRequiredService<IChannelRouting>();
        Assert.Contains("BatchChanB", routing.Resolve("marti_batch_403", "ANDROID-batchtest").In);
    }

    private async Task<HttpResponseMessage> PutActiveAsync(string username, string password, string json)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put,
            "/Marti/api/groups/active?clientUid=ANDROID-batchtest");
        req.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
        req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return await fx.Client.SendAsync(req);
    }

    private async Task CreateGroupAsync(string name)
    {
        var resp = await fx.Client.PostAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { name }));
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK &&
                    (body.Contains("success") || body.Contains("already exists")),
            $"create group {name}: {(int)resp.StatusCode} {body}");
    }

    private async Task AddUserAsync(string username, string password)
    {
        var resp = await fx.Client.PostAsync(OtsHttp.WithToken("/api/user/add", fx.AdminToken),
            OtsHttp.JsonBody(new { username, password, confirm_password = password, roles = new[] { "user" } }));
        Assert.True(resp.StatusCode == HttpStatusCode.OK,
            $"/api/user/add {username}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
    }

    private async Task SubscribeAsync(string username, string channel)
    {
        var resp = await fx.Client.PutAsync(OtsHttp.WithToken("/api/groups", fx.AdminToken),
            OtsHttp.JsonBody(new { users = new[] { username }, group_name = channel, direction = "OUT" }));
        Assert.True(resp.StatusCode == HttpStatusCode.OK,
            $"subscribe {username} to {channel}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
    }
}
