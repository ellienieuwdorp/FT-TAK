using System.Net;

namespace FrostTak.Api.Tests;

/// <summary>
/// Admin user-management parity (contract group "user-mgmt"): the ad-hoc
/// {"success": ...} envelopes, the password-reset rules (new_password field,
/// @/: rejection, token invalidation via uniquifier rotation), the
/// activate/deactivate flips with their 200-but-success:false quirks, and the
/// roles_accepted 403 for every anonymous call.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class OtsUserMgmtParityTests(OtsParityFixture fx)
{
    [Fact]
    public async Task Add_user_returns_exact_success_body()
    {
        await AddUserAsync("parity_add_user", "AddUserPass1");
    }

    [Fact]
    public async Task Add_duplicate_user_returns_already_exists_400()
    {
        await AddUserAsync("parity_dup_user", "DupUserPass1");

        var resp = await fx.Client.PostAsync(OtsHttp.WithToken("/api/user/add", fx.AdminToken),
            OtsHttp.JsonBody(new
            {
                username = "parity_dup_user",
                password = "DupUserPass1",
                confirm_password = "DupUserPass1",
                roles = new[] { "user" },
            }));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.SuccessError(doc.RootElement, "User parity_dup_user already exists");
    }

    [Fact]
    public async Task Password_reset_rejects_at_sign_with_exact_400()
    {
        await AddUserAsync("parity_atsign", "AtSignPass12");

        var resp = await fx.Client.PostAsync(OtsHttp.WithToken("/api/user/password/reset", fx.AdminToken),
            OtsHttp.JsonBody(new { username = "parity_atsign", new_password = "Bad@Password12" }));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.SuccessError(doc.RootElement, "Passwords should not include @ or : characters");
    }

    [Fact]
    public async Task Password_reset_succeeds_and_invalidates_outstanding_tokens()
    {
        await AddUserAsync("parity_pwreset", "OrigPass1234");
        var oldToken = await fx.LoginAsync("parity_pwreset", "OrigPass1234");

        var before = await fx.Client.GetAsync(OtsHttp.WithToken("/api/me", oldToken));
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        var reset = await fx.Client.PostAsync(OtsHttp.WithToken("/api/user/password/reset", fx.AdminToken),
            OtsHttp.JsonBody(new { username = "parity_pwreset", new_password = "NewPass56789" }));
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        using (var doc = await reset.ReadJsonAsync())
        {
            JsonAssert.SuccessTrue(doc.RootElement);
        }

        // fs_uniquifier rotation: ALL outstanding tokens for the user die.
        var after = await fx.Client.GetAsync(OtsHttp.WithToken("/api/me", oldToken));
        Assert.Equal(HttpStatusCode.Unauthorized, after.StatusCode);
        using (var doc = await after.ReadJsonAsync())
        {
            JsonAssert.ErrorEnvelope(doc.RootElement, 401, "You must sign in to view this resource.");
        }

        // The new credential authenticates.
        var newToken = await fx.LoginAsync("parity_pwreset", "NewPass56789");
        var fresh = await fx.Client.GetAsync(OtsHttp.WithToken("/api/me", newToken));
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
    }

    [Fact]
    public async Task Deactivate_and_activate_flip_active_in_users_listing()
    {
        await AddUserAsync("parity_toggle", "TogglePass12");
        Assert.True(await UserActiveAsync("parity_toggle"));

        var deactivate = await PostUserActionAsync("/api/user/deactivate", "parity_toggle");
        Assert.Equal(HttpStatusCode.OK, deactivate.StatusCode);
        using (var doc = await deactivate.ReadJsonAsync())
        {
            JsonAssert.SuccessTrue(doc.RootElement);
        }

        Assert.False(await UserActiveAsync("parity_toggle"));

        // Already deactivated → HTTP 200 carrying success:false (OTS quirk).
        var again = await PostUserActionAsync("/api/user/deactivate", "parity_toggle");
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        using (var doc = await again.ReadJsonAsync())
        {
            JsonAssert.SuccessError(doc.RootElement, "parity_toggle is already deactivated");
        }

        var activate = await PostUserActionAsync("/api/user/activate", "parity_toggle");
        Assert.Equal(HttpStatusCode.OK, activate.StatusCode);
        using (var doc = await activate.ReadJsonAsync())
        {
            JsonAssert.SuccessTrue(doc.RootElement);
        }

        Assert.True(await UserActiveAsync("parity_toggle"));

        // Already activated → HTTP 200 carrying success:false (OTS quirk).
        var activateAgain = await PostUserActionAsync("/api/user/activate", "parity_toggle");
        Assert.Equal(HttpStatusCode.OK, activateAgain.StatusCode);
        using (var doc = await activateAgain.ReadJsonAsync())
        {
            JsonAssert.SuccessError(doc.RootElement, "parity_toggle is already activated");
        }
    }

    [Fact]
    public async Task Delete_user_returns_success_and_removes_the_user()
    {
        await AddUserAsync("parity_delete", "DeletePass12");

        var resp = await fx.Client.PostAsync(OtsHttp.WithToken("/api/user/delete", fx.AdminToken),
            OtsHttp.JsonBody(new { username = "parity_delete" }));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using (var doc = await resp.ReadJsonAsync())
        {
            JsonAssert.SuccessTrue(doc.RootElement);
        }

        var list = await fx.Client.GetAsync(
            OtsHttp.WithToken("/api/users?username=parity_delete", fx.AdminToken));
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using (var doc = await list.ReadJsonAsync())
        {
            Assert.Equal(0, doc.RootElement.GetProperty("results").GetArrayLength());
            Assert.Equal(0, doc.RootElement.GetProperty("total").GetInt32());
        }
    }

    [Fact]
    public async Task Anonymous_calls_to_role_gated_routes_return_403_not_401()
    {
        // All five user-mgmt routes are roles_accepted('administrator') with NO
        // auth_required — anonymous callers get the UNAUTHZ 403 envelope.
        string[] routes =
        [
            "/api/user/add",
            "/api/user/delete",
            "/api/user/password/reset",
            "/api/user/activate",
            "/api/user/deactivate",
        ];

        foreach (var route in routes)
        {
            var resp = await fx.Client.PostAsync(route, OtsHttp.JsonBody(new { username = "nobody" }));
            Assert.True(resp.StatusCode == HttpStatusCode.Forbidden,
                $"{route}: expected 403 for anonymous caller, got {(int)resp.StatusCode}");
            using var doc = await resp.ReadJsonAsync();
            JsonAssert.ErrorEnvelope(doc.RootElement, 403,
                "You do not have permission to view this resource.", route);
        }
    }

    private async Task AddUserAsync(string username, string password)
    {
        var resp = await fx.Client.PostAsync(OtsHttp.WithToken("/api/user/add", fx.AdminToken),
            OtsHttp.JsonBody(new
            {
                username,
                password,
                confirm_password = password,
                roles = new[] { "user" },
            }));

        Assert.True(resp.StatusCode == HttpStatusCode.OK,
            $"/api/user/add {username}: expected 200, got {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.SuccessTrue(doc.RootElement, $"add {username}");
    }

    private Task<HttpResponseMessage> PostUserActionAsync(string route, string username) =>
        fx.Client.PostAsync(OtsHttp.WithToken(route, fx.AdminToken), OtsHttp.JsonBody(new { username }));

    private async Task<bool> UserActiveAsync(string username)
    {
        var resp = await fx.Client.GetAsync(
            OtsHttp.WithToken($"/api/users?username={Uri.EscapeDataString(username)}", fx.AdminToken));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        var results = doc.RootElement.GetProperty("results");
        Assert.Equal(1, results.GetArrayLength());
        return results[0].GetProperty("active").GetBoolean();
    }
}
