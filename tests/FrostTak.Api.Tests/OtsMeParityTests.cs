using System.Net;

namespace FrostTak.Api.Tests;

/// <summary>
/// GET /api/me parity (contract group "me-status-users"): @auth_required →
/// 401 envelope for anonymous callers, full User.to_json() key set when
/// authenticated.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class OtsMeParityTests(OtsParityFixture fx)
{
    [Fact]
    public async Task Me_anonymous_returns_exact_401_envelope()
    {
        var resp = await fx.Client.GetAsync("/api/me");

        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.ErrorEnvelope(doc.RootElement, 401, "You must sign in to view this resource.");
    }

    [Fact]
    public async Task Me_authenticated_returns_full_user_to_json_key_set()
    {
        var resp = await fx.Client.GetAsync(OtsHttp.WithToken("/api/me", fx.AdminToken));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        var root = doc.RootElement;

        // User.serialize() 14 keys + the fresh per-request "token".
        JsonAssert.ExactKeys(root, OtsKeys.UserToJson);
        Assert.Equal(fx.AdminUsername, root.GetProperty("username").GetString());
        Assert.True(root.GetProperty("active").GetBoolean());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("token").GetString()));

        var roles = root.GetProperty("roles");
        Assert.True(roles.GetArrayLength() >= 1, "expected at least one role on the admin user");
        JsonAssert.ExactKeys(roles[0], OtsKeys.Role, "roles[0]");
    }
}
