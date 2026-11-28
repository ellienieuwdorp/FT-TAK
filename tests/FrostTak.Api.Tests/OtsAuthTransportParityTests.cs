using System.Net;

namespace FrostTak.Api.Tests;

/// <summary>
/// Token transport parity (contract shared shapes): the same token must
/// authenticate via the <c>?auth_token=</c> query param AND via the
/// <c>Authentication-Token</c> header, and an invalid token yields the exact
/// 401 envelope.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class OtsAuthTransportParityTests(OtsParityFixture fx)
{
    [Fact]
    public async Task Query_param_and_header_both_authenticate_the_same_request()
    {
        var viaQuery = await fx.Client.GetAsync(OtsHttp.WithToken("/api/me", fx.AdminToken));
        Assert.Equal(HttpStatusCode.OK, viaQuery.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/me");
        request.Headers.TryAddWithoutValidation("Authentication-Token", fx.AdminToken);
        var viaHeader = await fx.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, viaHeader.StatusCode);

        using var queryDoc = await viaQuery.ReadJsonAsync();
        using var headerDoc = await viaHeader.ReadJsonAsync();
        Assert.Equal(fx.AdminUsername, queryDoc.RootElement.GetProperty("username").GetString());
        Assert.Equal(fx.AdminUsername, headerDoc.RootElement.GetProperty("username").GetString());
    }

    [Fact]
    public async Task Invalid_token_returns_exact_401_envelope()
    {
        var resp = await fx.Client.GetAsync("/api/me?auth_token=not-a-real-token");

        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.ErrorEnvelope(doc.RootElement, 401, "You must sign in to view this resource.");
    }
}
