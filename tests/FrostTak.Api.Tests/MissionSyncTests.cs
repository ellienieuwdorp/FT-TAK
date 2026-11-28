using System.Net;
using System.Text;
using System.Text.Json;

namespace FrostTak.Api.Tests;

/// <summary>
/// The two legs ATAK needs to materialize a mission map item: the mission
/// JSON's populated <c>uids</c> entries (download/sync) and the per-uid
/// <c>/Marti/api/cot/xml/{uid}</c> resolution route (the "searching for X on
/// server…" path). An empty uids array or a 404 here leaves the client with a
/// change-feed entry it can never turn into a map item.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class MissionSyncTests(OtsParityFixture fx)
{
    private const string Uid = "mission-sync-test-marker";
    private const string MissionName = "MISSION-SYNC-TEST";

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, HttpContent? content = null)
    {
        var req = new HttpRequestMessage(method, url) { Content = content };
        req.Headers.TryAddWithoutValidation("authorization", $"Bearer {fx.AdminToken}");
        req.Headers.TryAddWithoutValidation("authentication-token", fx.AdminToken);
        return await fx.Client.SendAsync(req);
    }

    private async Task SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var xml =
            $"<event version=\"2.0\" uid=\"{Uid}\" type=\"a-h-G\" how=\"h-g-i-g-o\" " +
            $"time=\"{now:yyyy-MM-ddTHH:mm:ssZ}\" start=\"{now:yyyy-MM-ddTHH:mm:ssZ}\" stale=\"{now.AddMinutes(10):yyyy-MM-ddTHH:mm:ssZ}\">" +
            "<point lat=\"50.95\" lon=\"-1.45\" hae=\"0\" ce=\"10\" le=\"10\"/>" +
            "<detail><contact callsign=\"SYNCTEST\"/></detail></event>";
        var ingest = await SendAsync(HttpMethod.Post, "/api/cot",
            new StringContent(xml, Encoding.UTF8, "application/xml"));
        Assert.Equal(HttpStatusCode.OK, ingest.StatusCode);

        // Idempotent: PUT create returns 200 for an existing mission.
        var create = await SendAsync(HttpMethod.Put, $"/Marti/api/missions/{MissionName}?creatorUid=test-eud");
        Assert.True(create.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created);

        var assoc = await SendAsync(HttpMethod.Put, $"/Marti/api/missions/{MissionName}/contents?creatorUid=test-eud",
            new StringContent($"{{\"uids\":[\"{Uid}\"]}}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, assoc.StatusCode);
    }

    [Fact]
    public async Task Mission_json_lists_associated_uids_with_details()
    {
        await SeedAsync();

        var resp = await SendAsync(HttpMethod.Get, $"/Marti/api/missions/{MissionName}");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var mission = doc.RootElement.GetProperty("data")[0];
        var uids = mission.GetProperty("uids");
        Assert.True(uids.GetArrayLength() >= 1, "mission uids array must not be empty");

        var entry = uids.EnumerateArray().First(u => u.GetProperty("data").GetString() == Uid);
        var details = entry.GetProperty("details");
        Assert.Equal("a-h-G", details.GetProperty("type").GetString());
        Assert.Equal("SYNCTEST", details.GetProperty("callsign").GetString());
        Assert.Equal(50.95, details.GetProperty("location").GetProperty("lat").GetDouble(), 3);
    }

    [Fact]
    public async Task Cot_xml_resolves_a_stored_uid()
    {
        await SeedAsync();

        var resp = await SendAsync(HttpMethod.Get, $"/Marti/api/cot/xml/{Uid}");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("application/xml", resp.Content.Headers.ContentType?.MediaType);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains($"uid=\"{Uid}\"", body);
        Assert.Contains("SYNCTEST", body);
    }

    [Fact]
    public async Task Cot_xml_is_404_for_unknown_uid()
    {
        var resp = await SendAsync(HttpMethod.Get, "/Marti/api/cot/xml/no-such-uid-anywhere");
        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }

    [Fact]
    public async Task Cot_xml_all_returns_history_events()
    {
        await SeedAsync();

        var resp = await SendAsync(HttpMethod.Get, $"/Marti/api/cot/xml/{Uid}/all");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = await resp.Content.ReadAsStringAsync();
        Assert.StartsWith("<?xml", body);
        Assert.Contains("<events>", body);
        Assert.Contains($"uid=\"{Uid}\"", body);
    }
}
