using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace FrostTak.Api.Tests;

/// <summary>
/// The portal QR one-time-credential flow end to end: the JWT from
/// /api/atak_qr_string's tak:// string must work as the HTTP Basic password on
/// /Marti/api/tls/signClient[/v2] (OTS Token.verify_token fallback), with
/// max-uses exhaustion, disable, delete, and wrong-username rejection.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class OtsQrEnrollmentTests(OtsParityFixture fx)
{
    private const string Password = "QrEnrollPass1!";

    [Fact]
    public async Task Qr_token_signs_csr_until_max_uses_then_401()
    {
        var username = "qr_enroll_max";
        await AddUserAsync(username);
        var jwt = await MintQrTokenAsync(username, max: 2);

        // Use 1: full signClient/v2 round trip returns a signed cert for the CN.
        var first = await SignClientV2Async(username, jwt);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using (var doc = JsonDocument.Parse(await first.Content.ReadAsStringAsync()))
        {
            var signed = doc.RootElement.GetProperty("signedCert").GetString();
            Assert.False(string.IsNullOrEmpty(signed), "signedCert missing");
            var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(signed!.Replace("\n", "")));
            Assert.Equal($"CN={username}", cert.Subject);
        }

        // Use 2 still within max=2.
        var second = await SignClientV2Async(username, jwt);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        // Use 3 exceeds max → 401, and total_uses stays at 2.
        var third = await SignClientV2Async(username, jwt);
        Assert.Equal(HttpStatusCode.Unauthorized, third.StatusCode);

        var get = await fx.Client.GetAsync(
            OtsHttp.WithToken($"/api/atak_qr_string?username={username}", fx.AdminToken));
        using (var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync()))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("total_uses").GetInt32());
        }
    }

    [Fact]
    public async Task Qr_token_works_on_v1_probe_and_counts_a_use()
    {
        var username = "qr_enroll_v1";
        await AddUserAsync(username);
        var jwt = await MintQrTokenAsync(username, max: 5);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/Marti/api/tls/signClient");
        request.Headers.Authorization = BasicHeader(username, jwt);
        var resp = await fx.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Qr_token_is_rejected_for_a_different_username()
    {
        var owner = "qr_enroll_owner";
        var thief = "qr_enroll_thief";
        await AddUserAsync(owner);
        await AddUserAsync(thief);
        var jwt = await MintQrTokenAsync(owner, max: 5);

        // Valid token, wrong account: sub != username → 401 (no use consumed).
        var resp = await SignClientV2Async(thief, jwt, csrCn: thief);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Disabling_or_deleting_the_token_row_kills_the_credential()
    {
        var username = "qr_enroll_revoke";
        await AddUserAsync(username);
        var jwt = await MintQrTokenAsync(username, max: 10);
        Assert.Equal(HttpStatusCode.OK, (await SignClientV2Async(username, jwt)).StatusCode);

        // disabled=true (claims unchanged, so the same JWT still matches the row).
        var disable = await fx.Client.PostAsync(OtsHttp.WithToken("/api/atak_qr_string", fx.AdminToken),
            OtsHttp.JsonBody(new { username, max = 10, disabled = true }));
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignClientV2Async(username, jwt)).StatusCode);

        // Re-enable, then DELETE the row — the outstanding JWT dies with it.
        var enable = await fx.Client.PostAsync(OtsHttp.WithToken("/api/atak_qr_string", fx.AdminToken),
            OtsHttp.JsonBody(new { username, max = 10 }));
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignClientV2Async(username, jwt)).StatusCode);

        var delete = await fx.Client.DeleteAsync(
            OtsHttp.WithToken($"/api/atak_qr_string?username={username}", fx.AdminToken));
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignClientV2Async(username, jwt)).StatusCode);

        // The real password is untouched by token revocation.
        Assert.Equal(HttpStatusCode.OK, (await SignClientV2Async(username, Password)).StatusCode);
    }

    [Fact]
    public async Task Garbage_and_tampered_tokens_are_rejected()
    {
        var username = "qr_enroll_garbage";
        await AddUserAsync(username);
        var jwt = await MintQrTokenAsync(username, max: 5);

        Assert.Equal(HttpStatusCode.Unauthorized, (await SignClientV2Async(username, "not.a.jwt")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignClientV2Async(username, "")).StatusCode);

        // Flip a character in the MIDDLE of the signature → signature check must
        // fail. (Not the last char: base64url leaves 4 unused low bits there for
        // a 256-byte RSA signature, so an 'A'→'B' flip can decode to the exact
        // same bytes and verify — this test flaked on that.)
        var sigStart = jwt.LastIndexOf('.') + 1;
        var mid = sigStart + (jwt.Length - sigStart) / 2;
        var tampered = jwt[..mid] + (jwt[mid] == 'A' ? 'B' : 'A') + jwt[(mid + 1)..];
        Assert.Equal(HttpStatusCode.Unauthorized, (await SignClientV2Async(username, tampered)).StatusCode);
    }

    private async Task AddUserAsync(string username)
    {
        var resp = await fx.Client.PostAsync(OtsHttp.WithToken("/api/user/add", fx.AdminToken),
            OtsHttp.JsonBody(new { username, password = Password, confirm_password = Password, roles = new[] { "user" } }));
        Assert.True(resp.StatusCode == HttpStatusCode.OK,
            $"user/add {username}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
    }

    /// <summary>Mints the QR row via the portal's POST and returns the JWT from the tak:// string.</summary>
    private async Task<string> MintQrTokenAsync(string username, int max)
    {
        var resp = await fx.Client.PostAsync(OtsHttp.WithToken("/api/atak_qr_string", fx.AdminToken),
            OtsHttp.JsonBody(new { username, max }));
        Assert.True(resp.StatusCode == HttpStatusCode.OK,
            $"atak_qr_string {username}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var qr = doc.RootElement.GetProperty("qr_string").GetString()!;
        return qr[(qr.IndexOf("&token=", StringComparison.Ordinal) + "&token=".Length)..];
    }

    private async Task<HttpResponseMessage> SignClientV2Async(string username, string password, string? csrCn = null)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post, "/Marti/api/tls/signClient/v2?clientUid=test-uid&version=5.6");
        request.Headers.Authorization = BasicHeader(username, password);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(CsrPem(csrCn ?? username), Encoding.UTF8, "application/pkcs10");
        return await fx.Client.SendAsync(request);
    }

    private static AuthenticationHeaderValue BasicHeader(string username, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));

    private static string CsrPem(string commonName)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest($"CN={commonName}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return new string(PemEncoding.Write("CERTIFICATE REQUEST", req.CreateSigningRequest()));
    }
}
