using System.Text.Json;

namespace FrostTak.Plugins.Sdk;

/// <summary>
/// An HTTP request delivered to a plugin-registered endpoint. Host-neutral by
/// design — a plugin never touches ASP.NET types, so the SDK stays free of a web
/// framework dependency and plugin assemblies stay small. The host adapts the
/// live <c>HttpContext</c> into this shape before invoking the handler.
/// </summary>
/// <param name="Method">Upper-case HTTP verb (GET/POST/PUT/DELETE/PATCH).</param>
/// <param name="Subpath">
/// The path AFTER <c>/api/plugins/{pluginId}/x/</c> — i.e. the route the plugin
/// registered, plus any trailing segments it chose to match loosely.
/// </param>
/// <param name="Query">Query-string parameters (last value wins on repeats).</param>
/// <param name="Headers">Request headers (last value wins on repeats).</param>
/// <param name="Body">The raw request body as text (empty string when none).</param>
/// <param name="CallerUsername">
/// The authenticated caller's username. Never null in practice — the host's auth
/// gate requires a valid token before dispatch — but treat it defensively.
/// </param>
/// <param name="CallerRole">The caller's role (e.g. <c>administrator</c>).</param>
public sealed record PluginHttpRequest(
    string Method,
    string Subpath,
    IReadOnlyDictionary<string, string> Query,
    IReadOnlyDictionary<string, string> Headers,
    string Body,
    string? CallerUsername,
    string? CallerRole)
{
    /// <summary>True when the caller holds the administrator role.</summary>
    public bool IsAdmin => string.Equals(CallerRole, "administrator", StringComparison.OrdinalIgnoreCase);

    /// <summary>Deserialize the JSON body into <typeparamref name="T"/>, or null if empty/invalid.</summary>
    public T? Json<T>() where T : class
    {
        if (string.IsNullOrWhiteSpace(Body))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(Body, JsonOpts);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
}

/// <summary>
/// A plugin endpoint's response. Build one with the static helpers; the host
/// writes <see cref="Body"/> with <see cref="ContentType"/> and <see cref="Status"/>.
/// </summary>
public sealed record PluginHttpResponse(int Status, string? Body = null, string ContentType = "application/json")
{
    /// <summary>JSON response (serializes <paramref name="value"/>); default 200.</summary>
    public static PluginHttpResponse Json(object value, int status = 200) =>
        new(status, JsonSerializer.Serialize(value, PluginHttpRequest.JsonOpts), "application/json");

    /// <summary>Plain-text response; default 200.</summary>
    public static PluginHttpResponse Text(string text, int status = 200) =>
        new(status, text, "text/plain; charset=utf-8");

    /// <summary>204 No Content.</summary>
    public static PluginHttpResponse NoContent() => new(204);

    /// <summary>A JSON error body <c>{ "error": "…" }</c>; default 400.</summary>
    public static PluginHttpResponse Error(string message, int status = 400) =>
        Json(new { error = message }, status);

    /// <summary>404 with a JSON error body.</summary>
    public static PluginHttpResponse NotFound(string message = "not found") => Error(message, 404);
}

/// <summary>Handles a request to a plugin-registered endpoint.</summary>
public delegate Task<PluginHttpResponse> PluginEndpointHandler(PluginHttpRequest request, CancellationToken ct);

/// <summary>
/// Describes a plugin endpoint. <see cref="Route"/> is matched against the path
/// after <c>/api/plugins/{pluginId}/x/</c> — e.g. route <c>"status"</c> answers
/// <c>GET /api/plugins/myplugin/x/status</c>. Routes are matched exactly; to take
/// a variable tail, register the prefix and inspect <see cref="PluginHttpRequest.Subpath"/>.
/// </summary>
/// <param name="Method">HTTP verb; case-insensitive.</param>
/// <param name="Route">Path under the plugin's <c>/x/</c> prefix (no leading slash).</param>
/// <param name="RequireAdmin">When true, only administrator callers are allowed (403 otherwise).</param>
/// <param name="Description">Shown on the admin Development page.</param>
public sealed record PluginEndpointSpec(
    string Method, string Route, bool RequireAdmin = false, string? Description = null);
