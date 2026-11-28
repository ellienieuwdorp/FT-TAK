using System.Net;
using System.Text.Json;

namespace FrostTak.Api.Tests;

/// <summary>
/// POST /api/login parity (contract group "login-session"): the Flask-Security
/// envelope with exact key sets at every level, the presence-only
/// include_auth_token switch, and the generic-squashed vs. un-squashed error
/// messages.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class OtsLoginParityTests(OtsParityFixture fx)
{
    private const string GenericAuthnFailed = "Authentication failed - identity or password/passcode invalid";

    [Fact]
    public async Task Login_with_include_auth_token_returns_exact_envelope_and_token()
    {
        var resp = await fx.Client.PostAsync("/api/login?include_auth_token",
            OtsHttp.JsonBody(new { username = fx.AdminUsername, password = fx.AdminPassword }));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        var root = doc.RootElement;

        // {"meta":{"code":200},"response":{"csrf_token","tf_required","user":{"authentication_token"}}}
        JsonAssert.ExactKeys(root, OtsKeys.Envelope);
        JsonAssert.ExactKeys(root.GetProperty("meta"), ["code"]);
        Assert.Equal(200, root.GetProperty("meta").GetProperty("code").GetInt32());

        var response = root.GetProperty("response");
        JsonAssert.ExactKeys(response, ["csrf_token", "tf_required", "user"]);
        Assert.False(response.GetProperty("tf_required").GetBoolean());
        Assert.Equal(JsonValueKind.String, response.GetProperty("csrf_token").ValueKind);
        Assert.False(string.IsNullOrEmpty(response.GetProperty("csrf_token").GetString()));

        var user = response.GetProperty("user");
        JsonAssert.ExactKeys(user, ["authentication_token"]);
        Assert.False(string.IsNullOrEmpty(user.GetProperty("authentication_token").GetString()));
    }

    [Fact]
    public async Task Login_without_include_auth_token_returns_empty_user_object()
    {
        var resp = await fx.Client.PostAsync("/api/login",
            OtsHttp.JsonBody(new { username = fx.AdminUsername, password = fx.AdminPassword }));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        var root = doc.RootElement;

        JsonAssert.ExactKeys(root, OtsKeys.Envelope);
        Assert.Equal(200, root.GetProperty("meta").GetProperty("code").GetInt32());

        var response = root.GetProperty("response");
        JsonAssert.ExactKeys(response, ["csrf_token", "tf_required", "user"]);

        // user.get_security_payload() default: literally {} with no keys at all.
        JsonAssert.ExactKeys(response.GetProperty("user"), []);
    }

    [Fact]
    public async Task Login_with_wrong_password_returns_squashed_generic_400()
    {
        var resp = await fx.Client.PostAsync("/api/login?include_auth_token",
            OtsHttp.JsonBody(new { username = fx.AdminUsername, password = "definitely-wrong-1" }));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        var root = doc.RootElement;

        // Error bodies carry ONLY field_errors + errors — no csrf_token.
        JsonAssert.ExactKeys(root, OtsKeys.Envelope);
        Assert.Equal(400, root.GetProperty("meta").GetProperty("code").GetInt32());

        var response = root.GetProperty("response");
        JsonAssert.ExactKeys(response, ["errors", "field_errors"]);

        var fieldErrors = response.GetProperty("field_errors");
        JsonAssert.ExactKeys(fieldErrors, [""]);
        Assert.Equal(GenericAuthnFailed, fieldErrors.GetProperty("")[0].GetString());
        Assert.Equal(GenericAuthnFailed, response.GetProperty("errors")[0].GetString());
    }

    [Fact]
    public async Task Login_with_password_only_returns_user_does_not_exist()
    {
        var resp = await fx.Client.PostAsync("/api/login",
            OtsHttp.JsonBody(new { password = "SomePassword123" }));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        var root = doc.RootElement;

        JsonAssert.ExactKeys(root, OtsKeys.Envelope);
        Assert.Equal(400, root.GetProperty("meta").GetProperty("code").GetInt32());

        // No identity field supplied → USER_DOES_NOT_EXIST is NOT squashed.
        var response = root.GetProperty("response");
        JsonAssert.ExactKeys(response, ["errors", "field_errors"]);
        JsonAssert.ExactKeys(response.GetProperty("field_errors"), [""]);
        Assert.Equal("Specified user does not exist", response.GetProperty("field_errors").GetProperty("")[0].GetString());
        Assert.Equal("Specified user does not exist", response.GetProperty("errors")[0].GetString());
    }
}
