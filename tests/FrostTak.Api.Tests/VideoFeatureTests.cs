using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace FrostTak.Api.Tests;

/// <summary>
/// The video-feed surface end to end: CRUD with map position, the b-i-v CoT
/// marker lifecycle (publish on position, re-issue on edit, retire on
/// deactivate/delete), /Marti/vcm (list + the cert-gated POST ingest),
/// share/send, mission attach, inbound __video CoT projection, and the
/// mission restore-to-map flow (deleted marker → snapshot restore).
/// </summary>
[Collection(OtsParityCollection.Name)]
public class VideoFeatureTests(OtsParityFixture fx)
{
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, object? body = null)
    {
        var req = new HttpRequestMessage(method, url)
        {
            Content = body is null ? null : OtsHttp.JsonBody(body),
        };
        req.Headers.TryAddWithoutValidation("authorization", $"Bearer {fx.AdminToken}");
        return await fx.Client.SendAsync(req);
    }

    private async Task<JsonDocument> JsonOf(HttpResponseMessage resp) =>
        JsonDocument.Parse(await resp.Content.ReadAsStringAsync());

    private async Task<JsonElement> CreateFeedAsync(string alias, double? lat = null, double? lon = null)
    {
        var resp = await SendAsync(HttpMethod.Post, "/api/videos", new
        {
            alias,
            address = "cam.test.lan",
            protocol = "rtsp",
            port = 8554,
            path = "stream1",
            lat,
            lon,
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await JsonOf(resp);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Positioned_feed_publishes_biv_cot_and_lists_in_vcm()
    {
        var feed = await CreateFeedAsync("VID-POS", 51.5, -0.12);
        var uid = feed.GetProperty("uid").GetString()!;
        Assert.Equal(51.5, feed.GetProperty("lat").GetDouble(), 3);

        // ATAK's video manager list.
        var vcm = await fx.Client.GetAsync("/Marti/vcm");
        var vcmXml = await vcm.Content.ReadAsStringAsync();
        Assert.Contains("<alias>VID-POS</alias>", vcmXml);
        Assert.Contains($"<uid>{uid}</uid>", vcmXml);

        // The persisted b-i-v CoT ATAK resolves the map item / feed from.
        var cot = await SendAsync(HttpMethod.Get, $"/Marti/api/cot/xml/{uid}");
        Assert.Equal(HttpStatusCode.OK, cot.StatusCode);
        var cotXml = await cot.Content.ReadAsStringAsync();
        Assert.Contains("type=\"b-i-v\"", cotXml);
        Assert.Contains("__video", cotXml);
        Assert.Contains("ConnectionEntry", cotXml);
        Assert.Contains("rtsp://cam.test.lan:8554/stream1", cotXml);
    }

    [Fact]
    public async Task Pasted_url_in_address_is_split_so_cot_connectionentry_is_well_formed()
    {
        // The blank-iTAK-fields bug: a whole URL pasted into the address box used
        // to be stored verbatim, yielding a double-scheme url and a URL-valued
        // ConnectionEntry address that iTAK can't decompose into host/port/path.
        var resp = await SendAsync(HttpMethod.Post, "/api/videos", new
        {
            alias = "VID-PASTE",
            address = "rtsp://cam.paste.lan:1935/app/stream1",
            protocol = "rtsp",
            lat = 51.5,
            lon = -0.12,
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await JsonOf(resp);
        var root = doc.RootElement;
        var uid = root.GetProperty("uid").GetString()!;

        // Stored fields are decomposed, not the raw URL.
        Assert.Equal("cam.paste.lan", root.GetProperty("address").GetString());
        Assert.Equal(1935, root.GetProperty("port").GetInt32());
        Assert.Equal("app/stream1", root.GetProperty("path").GetString());
        Assert.Equal("rtsp://cam.paste.lan:1935/app/stream1", root.GetProperty("url").GetString());

        // The persisted b-i-v carries a host address and a single-scheme url.
        var cotXml = await (await SendAsync(HttpMethod.Get, $"/Marti/api/cot/xml/{uid}")).Content.ReadAsStringAsync();
        Assert.Contains("url=\"rtsp://cam.paste.lan:1935/app/stream1\"", cotXml);
        Assert.Contains("address=\"cam.paste.lan\"", cotXml);
        Assert.Contains("port=\"1935\"", cotXml);
        Assert.Contains("path=\"/app/stream1\"", cotXml);
        Assert.DoesNotContain("rtsp://rtsp://", cotXml);
    }

    [Fact]
    public async Task Edit_reissues_cot_and_deactivate_retires_it()
    {
        var feed = await CreateFeedAsync("VID-EDIT", 52.0, 4.0);
        var id = feed.GetProperty("id").GetString()!;
        var uid = feed.GetProperty("uid").GetString()!;

        var edit = await SendAsync(HttpMethod.Put, $"/api/videos/{id}", new { alias = "VID-EDITED" });
        Assert.Equal(HttpStatusCode.OK, edit.StatusCode);

        var cotXml = await (await SendAsync(HttpMethod.Get, $"/Marti/api/cot/xml/{uid}")).Content.ReadAsStringAsync();
        Assert.Contains("VID-EDITED", cotXml);

        // Deactivating takes it off the map (store purged) and out of /Marti/vcm.
        var idle = await SendAsync(HttpMethod.Put, $"/api/videos/{id}", new { active = false });
        Assert.Equal(HttpStatusCode.OK, idle.StatusCode);
        var gone = await SendAsync(HttpMethod.Get, $"/Marti/api/cot/xml/{uid}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        var vcmXml = await (await fx.Client.GetAsync("/Marti/vcm")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("VID-EDITED", vcmXml);

        // clearPosition on an active feed also retires the marker.
        var reactivate = await SendAsync(HttpMethod.Put, $"/api/videos/{id}", new { active = true });
        Assert.Equal(HttpStatusCode.OK, reactivate.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, $"/Marti/api/cot/xml/{uid}")).StatusCode);
        var clear = await SendAsync(HttpMethod.Put, $"/api/videos/{id}", new { clearPosition = true });
        Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/Marti/api/cot/xml/{uid}")).StatusCode);
    }

    [Fact]
    public async Task Send_broadcasts_and_persists_the_feed_cot()
    {
        var feed = await CreateFeedAsync("VID-SEND"); // no position — still shareable
        var id = feed.GetProperty("id").GetString()!;
        var uid = feed.GetProperty("uid").GetString()!;

        var send = await SendAsync(HttpMethod.Post, $"/api/videos/{id}/send", new { });
        Assert.Equal(HttpStatusCode.OK, send.StatusCode);
        using var doc = await JsonOf(send);
        Assert.Equal("broadcast", doc.RootElement.GetProperty("sentTo").GetString());

        // Persisted → the generic /api/cot/{uid}/send re-broadcast works too.
        var resend = await SendAsync(HttpMethod.Post, $"/api/cot/{uid}/send", new { });
        Assert.Equal(HttpStatusCode.OK, resend.StatusCode);

        var channel = await SendAsync(HttpMethod.Post, $"/api/videos/{id}/send", new { channels = new[] { "Blue" } });
        Assert.Equal(HttpStatusCode.OK, channel.StatusCode);
        using var chDoc = await JsonOf(channel);
        Assert.Equal("Blue", chDoc.RootElement.GetProperty("sentTo").GetString());
    }

    [Fact]
    public async Task Mission_attach_persists_cot_and_lists_the_uid()
    {
        var feed = await CreateFeedAsync("VID-MISSION");
        var id = feed.GetProperty("id").GetString()!;
        var uid = feed.GetProperty("uid").GetString()!;

        var create = await SendAsync(HttpMethod.Put, "/Marti/api/missions/VIDEO-MISSION-TEST?creatorUid=test-eud");
        Assert.True(create.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created);

        var attach = await SendAsync(HttpMethod.Post, $"/api/videos/{id}/mission", new { mission = "VIDEO-MISSION-TEST" });
        Assert.Equal(HttpStatusCode.OK, attach.StatusCode);
        using var doc = await JsonOf(attach);
        Assert.True(doc.RootElement.GetProperty("added").GetBoolean());

        // ATAK's mission JSON resolves the uid with the feed's callsign.
        var mission = await SendAsync(HttpMethod.Get, "/Marti/api/missions/VIDEO-MISSION-TEST");
        using var mDoc = await JsonOf(mission);
        var uids = mDoc.RootElement.GetProperty("data")[0].GetProperty("uids");
        var entry = uids.EnumerateArray().First(u => u.GetProperty("data").GetString() == uid);
        Assert.Equal("b-i-v", entry.GetProperty("details").GetProperty("type").GetString());
        Assert.Equal("VID-MISSION", entry.GetProperty("details").GetProperty("callsign").GetString());

        // Re-attach is idempotent.
        var again = await SendAsync(HttpMethod.Post, $"/api/videos/{id}/mission", new { mission = "VIDEO-MISSION-TEST" });
        using var aDoc = await JsonOf(again);
        Assert.False(aDoc.RootElement.GetProperty("added").GetBoolean());
    }

    [Fact]
    public async Task Rover_port_clears_with_a_negative_value()
    {
        var feed = await CreateFeedAsync("VID-ROVER");
        var id = feed.GetProperty("id").GetString()!;

        var set = await SendAsync(HttpMethod.Put, $"/api/videos/{id}", new { roverPort = 9000 });
        using (var doc = await JsonOf(set))
        {
            Assert.Equal(9000, doc.RootElement.GetProperty("roverPort").GetInt32());
        }

        // null means "keep"; the UIs send -1 to unset.
        var clear = await SendAsync(HttpMethod.Put, $"/api/videos/{id}", new { roverPort = -1 });
        using var cleared = await JsonOf(clear);
        Assert.Equal(JsonValueKind.Null, cleared.RootElement.GetProperty("roverPort").ValueKind);
    }

    [Fact]
    public async Task Restore_skips_presence_reports()
    {
        const string uid = "restore-presence-eud";
        const string mission = "RESTORE-PRESENCE-TEST";
        var now = DateTimeOffset.UtcNow;
        var xml =
            $"<event version=\"2.0\" uid=\"{uid}\" type=\"a-f-G-U-C\" how=\"m-g\" " +
            $"time=\"{now:yyyy-MM-ddTHH:mm:ssZ}\" start=\"{now:yyyy-MM-ddTHH:mm:ssZ}\" stale=\"{now.AddMinutes(5):yyyy-MM-ddTHH:mm:ssZ}\">" +
            "<point lat=\"50.1\" lon=\"8.1\" hae=\"0\" ce=\"10\" le=\"10\"/>" +
            "<detail><contact callsign=\"TEAMMATE\"/></detail></event>";
        var ingest = await fx.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/cot")
        {
            Content = new StringContent(xml, Encoding.UTF8, "application/xml"),
            Headers = { { "authorization", $"Bearer {fx.AdminToken}" } },
        });
        Assert.Equal(HttpStatusCode.OK, ingest.StatusCode);

        var create = await SendAsync(HttpMethod.Put, $"/Marti/api/missions/{mission}?creatorUid=test-eud");
        Assert.True(create.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created);
        var add = await SendAsync(HttpMethod.Post, $"/api/missions/{mission}/items", new { uids = new[] { uid } });
        Assert.Equal(HttpStatusCode.OK, add.StatusCode);

        // Restoring the EUD's self-position would forge it as live-now.
        var restore = await SendAsync(HttpMethod.Post, $"/api/missions/{mission}/restore", new { uids = new[] { uid } });
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        using var doc = await JsonOf(restore);
        Assert.Equal(0, doc.RootElement.GetProperty("restored").GetInt32());
        Assert.Contains(doc.RootElement.GetProperty("skipped").EnumerateArray(),
            x => x.GetString() == uid);
    }

    [Fact]
    public async Task Vcm_post_body_is_ignored_without_a_client_certificate()
    {
        const string body =
            "<videoConnections><feed><uid>anon-feed-uid</uid><alias>ANON-FEED</alias>" +
            "<address>evil.example</address><protocol>rtsp</protocol><port>8554</port>" +
            "<path>/x</path></feed></videoConnections>";
        var resp = await fx.Client.PostAsync("/Marti/vcm",
            new StringContent(body, Encoding.UTF8, "application/xml"));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode); // still answers the list

        var list = await SendAsync(HttpMethod.Get, "/api/videos");
        var json = await list.Content.ReadAsStringAsync();
        Assert.DoesNotContain("ANON-FEED", json); // the anonymous write was dropped
    }

    [Fact]
    public async Task Inbound_video_cot_is_projected_into_the_registry()
    {
        var now = DateTimeOffset.UtcNow;
        const string uid = "atak-shared-feed-uid";
        var xml =
            $"<event version=\"2.0\" uid=\"{uid}\" type=\"b-i-v\" how=\"h-g-i-g-o\" " +
            $"time=\"{now:yyyy-MM-ddTHH:mm:ssZ}\" start=\"{now:yyyy-MM-ddTHH:mm:ssZ}\" stale=\"{now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}\">" +
            "<point lat=\"48.85\" lon=\"2.35\" hae=\"0\" ce=\"9999999\" le=\"9999999\"/>" +
            "<detail><contact callsign=\"ATAK-CAM\"/>" +
            $"<__video uid=\"{uid}\" url=\"rtsp://uas.test.lan:8554/dl\">" +
            $"<ConnectionEntry networkTimeout=\"12000\" uid=\"{uid}\" path=\"/dl\" protocol=\"rtsp\" " +
            "bufferTime=\"-1\" address=\"uas.test.lan\" port=\"8554\" roverPort=\"-1\" rtspReliable=\"1\" " +
            "ignoreEmbeddedKLV=\"false\" alias=\"ATAK-CAM\"/></__video></detail></event>";

        var ingest = await fx.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/cot")
        {
            Content = new StringContent(xml, Encoding.UTF8, "application/xml"),
            Headers = { { "authorization", $"Bearer {fx.AdminToken}" } },
        });
        Assert.Equal(HttpStatusCode.OK, ingest.StatusCode);

        // The projection runs off the broker (background service) — poll briefly.
        for (var i = 0; i < 30; i++)
        {
            var list = await SendAsync(HttpMethod.Get, "/api/videos");
            var json = await list.Content.ReadAsStringAsync();
            if (json.Contains("ATAK-CAM"))
            {
                Assert.Contains("uas.test.lan", json);
                Assert.Contains("48.85", json);
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail("inbound __video CoT was not projected into /api/videos within 3s");
    }

    [Fact]
    public async Task Deleted_marker_stays_in_mission_and_restores_from_snapshot()
    {
        const string uid = "restore-test-marker";
        const string mission = "RESTORE-TEST";
        var now = DateTimeOffset.UtcNow;
        var xml =
            $"<event version=\"2.0\" uid=\"{uid}\" type=\"a-h-G\" how=\"h-g-i-g-o\" " +
            $"time=\"{now:yyyy-MM-ddTHH:mm:ssZ}\" start=\"{now:yyyy-MM-ddTHH:mm:ssZ}\" stale=\"{now.AddHours(1):yyyy-MM-ddTHH:mm:ssZ}\">" +
            "<point lat=\"50.0\" lon=\"8.0\" hae=\"0\" ce=\"10\" le=\"10\"/>" +
            "<detail><contact callsign=\"RESTOREME\"/></detail></event>";
        var ingest = await fx.Client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/api/cot")
        {
            Content = new StringContent(xml, Encoding.UTF8, "application/xml"),
            Headers = { { "authorization", $"Bearer {fx.AdminToken}" } },
        });
        Assert.Equal(HttpStatusCode.OK, ingest.StatusCode);

        var create = await SendAsync(HttpMethod.Put, $"/Marti/api/missions/{mission}?creatorUid=test-eud");
        Assert.True(create.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created);

        // Web add path — takes the attach-time CoT snapshot.
        var add = await SendAsync(HttpMethod.Post, $"/api/missions/{mission}/items", new { uids = new[] { uid } });
        Assert.Equal(HttpStatusCode.OK, add.StatusCode);

        // Delete the marker from the map (t-x-d-d + store purge)…
        var del = await SendAsync(HttpMethod.Delete, $"/api/markers/{uid}");
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Get, $"/Marti/api/cot/xml/{uid}")).StatusCode);

        // …the mission keeps it, listed as missing + restorable.
        var detail = await SendAsync(HttpMethod.Get, $"/api/missions/{mission}/detail");
        using (var dDoc = await JsonOf(detail))
        {
            var missing = dDoc.RootElement.GetProperty("missing");
            var entry = missing.EnumerateArray().First(x => x.GetProperty("uid").GetString() == uid);
            Assert.True(entry.GetProperty("restorable").GetBoolean());
        }

        // Restore re-populates the map from the snapshot.
        var restore = await SendAsync(HttpMethod.Post, $"/api/missions/{mission}/restore", new { uids = new[] { uid } });
        Assert.Equal(HttpStatusCode.OK, restore.StatusCode);
        using (var rDoc = await JsonOf(restore))
        {
            Assert.Equal(1, rDoc.RootElement.GetProperty("restored").GetInt32());
        }

        var resolved = await SendAsync(HttpMethod.Get, $"/Marti/api/cot/xml/{uid}");
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);
        Assert.Contains("RESTOREME", await resolved.Content.ReadAsStringAsync());

        var after = await SendAsync(HttpMethod.Get, $"/api/missions/{mission}/detail");
        using var aDoc = await JsonOf(after);
        Assert.Empty(aDoc.RootElement.GetProperty("missing").EnumerateArray());
        Assert.Contains(aDoc.RootElement.GetProperty("mapItems").EnumerateArray(),
            x => x.GetProperty("uid").GetString() == uid);
    }

    [Fact]
    public async Task Recordings_can_be_listed_served_and_deleted()
    {
        // Drop a fake segment into the recordings dir the API serves from.
        var feed = await CreateFeedAsync("VID-RECDIR"); // ensures DataDir/videos exists
        _ = feed;
        var dataDir = fx.Factory.Services.GetRequiredService<FrostTak.Application.Options.FtTakOptions>().DataDir;
        var recDir = Path.Combine(dataDir, "videos", "recordings", "cam1");
        Directory.CreateDirectory(recDir);
        await File.WriteAllBytesAsync(Path.Combine(recDir, "clip.mp4"), [0x00, 0x01, 0x02, 0x03]);

        var list = await SendAsync(HttpMethod.Get, "/api/videos/recordings");
        var listJson = await list.Content.ReadAsStringAsync();
        Assert.Contains("clip.mp4", listJson);

        var file = await SendAsync(HttpMethod.Get, "/api/videos/recordings/cam1/clip.mp4");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal("video/mp4", file.Content.Headers.ContentType?.MediaType);

        // Traversal is contained.
        var traversal = await SendAsync(HttpMethod.Get, "/api/videos/recordings/..%2F..%2Fstreams.json");
        Assert.Equal(HttpStatusCode.NotFound, traversal.StatusCode);

        var del = await SendAsync(HttpMethod.Delete, "/api/videos/recordings/cam1/clip.mp4");
        Assert.Equal(HttpStatusCode.OK, del.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendAsync(HttpMethod.Get, "/api/videos/recordings/cam1/clip.mp4")).StatusCode);
    }
}
