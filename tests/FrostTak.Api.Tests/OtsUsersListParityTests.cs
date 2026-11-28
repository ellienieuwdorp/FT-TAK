using System.Net;
using System.Text.Json;

namespace FrostTak.Api.Tests;

/// <summary>
/// GET /api/users parity (contract group "me-status-users"): paginate()
/// wrapper with per_page defaulting to 10, the literal non-localized 400 for
/// a non-integer page, and the roles_accepted 403 (never 401) for anonymous
/// callers.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class OtsUsersListParityTests(OtsParityFixture fx)
{
    [Fact]
    public async Task Users_returns_pagination_wrapper_with_default_per_page_10()
    {
        var resp = await fx.Client.GetAsync(OtsHttp.WithToken("/api/users", fx.AdminToken));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        var root = doc.RootElement;

        JsonAssert.ExactKeys(root, OtsKeys.Pagination);
        Assert.Equal(10, root.GetProperty("per_page").GetInt32());
        Assert.Equal(1, root.GetProperty("current_page").GetInt32());
        Assert.True(root.GetProperty("total").GetInt32() >= 1);

        var results = root.GetProperty("results");
        Assert.Equal(JsonValueKind.Array, results.ValueKind);
        Assert.True(results.GetArrayLength() >= 1, "expected at least the seeded admin in results");

        // Each row is the COMPLETE User.to_json(), token included.
        JsonAssert.ExactKeys(results[0], OtsKeys.UserToJson, "results[0]");
    }

    [Fact]
    public async Task Users_with_non_integer_page_returns_literal_400_body()
    {
        var resp = await fx.Client.GetAsync(OtsHttp.WithToken("/api/users?page=abc", fx.AdminToken));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.SuccessError(doc.RootElement, "Invalid page or per_page number");
    }

    [Fact]
    public async Task Users_anonymous_returns_403_not_401()
    {
        // roles_accepted with no auth_required: anonymous callers get the
        // UNAUTHZ body, there is no 401 path on this endpoint.
        var resp = await fx.Client.GetAsync("/api/users");

        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.ErrorEnvelope(doc.RootElement, 403, "You do not have permission to view this resource.");
    }
}
