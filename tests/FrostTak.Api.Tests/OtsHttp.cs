using System.Text;
using System.Text.Json;

namespace FrostTak.Api.Tests;

/// <summary>
/// Request plumbing for the OTS parity suite. OTS request bodies use exact
/// snake_case keys, so anonymous objects are serialized with their property
/// names verbatim (no camelCase naming policy).
/// </summary>
internal static class OtsHttp
{
    public static StringContent JsonBody(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    public static async Task<JsonDocument> ReadJsonAsync(this HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    /// <summary>
    /// Attach the token as the <c>?auth_token=</c> query param — the transport
    /// the portal uses on every call (PORTAL_API_CONTRACT.md, shared shapes).
    /// </summary>
    public static string WithToken(string path, string token) =>
        path + (path.Contains('?') ? "&" : "?") + "auth_token=" + Uri.EscapeDataString(token);
}
