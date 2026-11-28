using System.Net;
using System.Text.Json;

namespace FrostTak.Api.Tests;

/// <summary>
/// QR-string parity (contract group "qr-mesh-trust"): the ATAK token
/// create/read/delete cycle with Token.to_json(hash=False) keys, the iTAK
/// plain-string response, and the auth_required 401s.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class OtsQrParityTests(OtsParityFixture fx)
{
    [Fact]
    public async Task Atak_qr_string_round_trip_post_get_delete()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // POST → Token.to_json(hash=False) 7 keys + success + disabled + qr_string.
        var post = await fx.Client.PostAsync(OtsHttp.WithToken("/api/atak_qr_string", fx.AdminToken),
            OtsHttp.JsonBody(new { username = fx.AdminUsername, exp = now + 86400, nbf = now, max = 5 }));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        using (var doc = await post.ReadJsonAsync())
        {
            var root = doc.RootElement;
            JsonAssert.ExactKeys(root, OtsKeys.AtakQrPost, "POST atak_qr_string");
            Assert.True(root.GetProperty("success").GetBoolean());
            Assert.Equal(fx.AdminUsername, root.GetProperty("sub").GetString());
            Assert.Equal("OpenTAKServer", root.GetProperty("iss").GetString());
            Assert.Equal("OpenTAKServer", root.GetProperty("aud").GetString());
            Assert.Equal(5, root.GetProperty("max").GetInt32());
            Assert.Equal(JsonValueKind.Number, root.GetProperty("iat").ValueKind);
            AssertQrString(root.GetProperty("qr_string").GetString());
        }

        // GET → same shape + total_uses.
        var get = await fx.Client.GetAsync(OtsHttp.WithToken("/api/atak_qr_string", fx.AdminToken));
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using (var doc = await get.ReadJsonAsync())
        {
            var root = doc.RootElement;
            JsonAssert.ExactKeys(root, OtsKeys.AtakQrGet, "GET atak_qr_string");
            Assert.True(root.GetProperty("success").GetBoolean());
            Assert.Equal(fx.AdminUsername, root.GetProperty("sub").GetString());
            Assert.Equal(0, root.GetProperty("total_uses").GetInt32());
            AssertQrString(root.GetProperty("qr_string").GetString());
        }

        // DELETE → exactly {"success": true}.
        var delete = await fx.Client.DeleteAsync(OtsHttp.WithToken("/api/atak_qr_string", fx.AdminToken));
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        using (var doc = await delete.ReadJsonAsync())
        {
            JsonAssert.SuccessTrue(doc.RootElement);
        }

        // GET after delete → 404 "No token found for <username>".
        var gone = await fx.Client.GetAsync(OtsHttp.WithToken("/api/atak_qr_string", fx.AdminToken));
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        using (var doc = await gone.ReadJsonAsync())
        {
            JsonAssert.SuccessError(doc.RootElement, $"No token found for {fx.AdminUsername}");
        }
    }

    [Fact]
    public async Task Itak_qr_string_is_plain_text_with_three_commas()
    {
        var resp = await fx.Client.GetAsync(OtsHttp.WithToken("/api/itak_qr_string", fx.AdminToken));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        // Flask returns a bare string → text/html; charset=utf-8, per contract.
        Assert.Equal("text/html; charset=utf-8", resp.Content.Headers.ContentType?.ToString());

        var body = await resp.Content.ReadAsStringAsync();
        Assert.StartsWith("OpenTAKServer_", body);
        Assert.Equal(3, body.Count(c => c == ','));

        // "OpenTAKServer_{hostname},{hostname},{port},SSL"
        var parts = body["OpenTAKServer_".Length..].Split(',');
        Assert.Equal(4, parts.Length);
        Assert.Equal(parts[0], parts[1]);
        Assert.True(int.TryParse(parts[2], out _), $"port segment should be numeric, got \"{parts[2]}\"");
        Assert.Equal("SSL", parts[3]);
    }

    [Fact]
    public async Task Qr_routes_anonymous_return_401_envelope()
    {
        var post = await fx.Client.PostAsync("/api/atak_qr_string",
            OtsHttp.JsonBody(new { username = "nobody" }));
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
        using (var doc = await post.ReadJsonAsync())
        {
            JsonAssert.ErrorEnvelope(doc.RootElement, 401,
                "You must sign in to view this resource.", "POST atak_qr_string");
        }

        var itak = await fx.Client.GetAsync("/api/itak_qr_string");
        Assert.Equal(HttpStatusCode.Unauthorized, itak.StatusCode);
        using (var doc = await itak.ReadJsonAsync())
        {
            JsonAssert.ErrorEnvelope(doc.RootElement, 401,
                "You must sign in to view this resource.", "GET itak_qr_string");
        }
    }

    private void AssertQrString(string? qr)
    {
        Assert.False(string.IsNullOrEmpty(qr), "qr_string missing");
        Assert.StartsWith("tak://com.atakmap.app/enroll?host=", qr);
        Assert.Contains($"username={fx.AdminUsername}", qr);
        Assert.Contains("&token=", qr);
        var token = qr![(qr.IndexOf("&token=", StringComparison.Ordinal) + "&token=".Length)..];
        Assert.False(string.IsNullOrEmpty(token), "qr_string token value is empty");
    }
}
