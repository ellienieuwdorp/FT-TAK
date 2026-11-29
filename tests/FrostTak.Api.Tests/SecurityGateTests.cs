using System.Net;
using System.Net.Http.Headers;

namespace FrostTak.Api.Tests;

/// <summary>
/// Regression tests for the authorization gate (2026-11-28 security review).
/// Guards the two anonymous criticals — admin creation (POST /api/users) and CA
/// reset (POST /api/setup/ca) — and the authenticated privilege-escalation gap
/// where any logged-in user could reach admin-only writes.
/// </summary>
[Collection(OtsParityCollection.Name)]
public sealed class SecurityGateTests(OtsParityFixture fx)
{
    // Native routes read the bearer, not the OTS ?auth_token= query param.
    private static Task<HttpResponseMessage> PostBearer(HttpClient c, string path, string? token, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = OtsHttp.JsonBody(body) };
        if (token is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return c.SendAsync(req);
    }

    private static Task<HttpResponseMessage> GetBearer(HttpClient c, string path, string? token)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        if (token is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return c.SendAsync(req);
    }

    // Create a viewer (as admin) and return a logged-in viewer token.
    private async Task<string> NewViewerTokenAsync(string username)
    {
        var create = await fx.Client.PostAsync(
            OtsHttp.WithToken("/api/users", fx.AdminToken),
            OtsHttp.JsonBody(new { username, password = "ViewerPass1", role = "viewer" }));
        Assert.Contains(create.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.OK });
        return await fx.LoginAsync(username, "ViewerPass1");
    }

    [Fact] // C1
    public async Task Anonymous_user_create_is_forbidden()
    {
        var resp = await PostBearer(fx.Client, "/api/users", null,
            new { username = "anon_admin", password = "x", role = "administrator" });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact] // C1 / H1 — a non-admin cannot mint an administrator
    public async Task Viewer_cannot_create_a_user()
    {
        var viewer = await NewViewerTokenAsync("sec_viewer_create");
        var resp = await PostBearer(fx.Client, "/api/users", viewer,
            new { username = "evil_admin", password = "x", role = "administrator" });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact] // H1 — a non-admin cannot mint a client certificate for any CN
    public async Task Viewer_cannot_issue_a_certificate()
    {
        var viewer = await NewViewerTokenAsync("sec_viewer_cert");
        var resp = await PostBearer(fx.Client, "/api/certs", viewer, new { commonName = fx.AdminUsername });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact] // H2 — a non-admin cannot add a map source (the SSRF vector)
    public async Task Viewer_cannot_create_a_map_source()
    {
        var viewer = await NewViewerTokenAsync("sec_viewer_maps");
        var resp = await PostBearer(fx.Client, "/api/mapsources", viewer,
            new { name = "x", url = "http://169.254.169.254/{z}/{x}/{y}" });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact] // C2 — CA reset is refused once an administrator exists (fixture seeds one)
    public async Task Anonymous_ca_reset_is_forbidden_when_configured()
    {
        var resp = await PostBearer(fx.Client, "/api/setup/ca", null, new { commonName = "evil-ca" });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact] // not over-locked: an admin can still perform the admin write
    public async Task Admin_can_create_a_user()
    {
        var resp = await PostBearer(fx.Client, "/api/users", fx.AdminToken,
            new { username = "sec_admin_made", password = "GoodPass1", role = "operator" });
        Assert.Contains(resp.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.OK });
    }

    [Fact] // bug — an admin-only GET must 403 for a non-admin, not 500
    public async Task Admin_only_get_is_403_for_viewer_and_200_for_admin()
    {
        var viewer = await NewViewerTokenAsync("sec_viewer_dev");
        var vr = await GetBearer(fx.Client, "/api/dev/info", viewer);
        Assert.Equal(HttpStatusCode.Forbidden, vr.StatusCode); // was 500 (Results.Forbid with no scheme)

        var ar = await GetBearer(fx.Client, "/api/dev/info", fx.AdminToken);
        Assert.Equal(HttpStatusCode.OK, ar.StatusCode);
    }

    [Fact] // bug — a deactivated user's live token is rejected immediately
    public async Task Deactivated_user_token_is_rejected_on_native_routes()
    {
        var token = await NewViewerTokenAsync("sec_disabled_user");

        // Works while enabled (a native, any-authenticated-user read).
        var ok = await GetBearer(fx.Client, "/api/cot/recent", token);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        // Deactivate the account (token is deliberately left in the store).
        var deact = await fx.Client.PostAsync(
            OtsHttp.WithToken("/api/user/deactivate", fx.AdminToken),
            OtsHttp.JsonBody(new { username = "sec_disabled_user" }));
        Assert.Equal(HttpStatusCode.OK, deact.StatusCode);

        // The same token must now be dead, not valid until expiry.
        var dead = await GetBearer(fx.Client, "/api/cot/recent", token);
        Assert.Equal(HttpStatusCode.Unauthorized, dead.StatusCode);
    }
}
