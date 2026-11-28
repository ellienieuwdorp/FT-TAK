using System.Globalization;
using System.Text.Json;

namespace FrostTak.Api;

/// <summary>
/// Forward geocoding for the operator map's search box: resolve a place name or
/// address to coordinates via OpenStreetMap Nominatim. Proxied server-side so the
/// browser needn't call Nominatim directly — one descriptive User-Agent (which
/// Nominatim requires), the call stays behind the <c>/api</c> auth gate, and the
/// upstream host isn't baked into the client. Coordinate entry ("lat, lon") is
/// parsed in the browser and never reaches this endpoint.
/// </summary>
public static class GeocodeEndpoints
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(8),
        DefaultRequestHeaders = { { "User-Agent", "FT-TAK-MapSearch/1.0 (https://github.com/mattronix/FT-TAK)" } },
    };

    public static void MapGeocodeEndpoints(this WebApplication app)
    {
        // GET /api/geocode?q=<place or address>&limit=<1-10>
        app.MapGet("/api/geocode", async (string? q, int? limit, CancellationToken ct) =>
        {
            var query = q?.Trim();
            if (string.IsNullOrWhiteSpace(query))
            {
                return Results.Ok(Array.Empty<object>());
            }

            var n = Math.Clamp(limit ?? 6, 1, 10);
            var url = "https://nominatim.openstreetmap.org/search?format=jsonv2&addressdetails=0" +
                      $"&limit={n}&q=" + Uri.EscapeDataString(query);

            try
            {
                using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct));
                var results = doc.RootElement.EnumerateArray()
                    .Select(h => new GeocodeHit(
                        h.TryGetProperty("display_name", out var dn) ? dn.GetString() ?? "" : "",
                        Num(h, "lat"),
                        Num(h, "lon"),
                        h.TryGetProperty("type", out var t) ? t.GetString() : null,
                        h.TryGetProperty("category", out var c) ? c.GetString() : null))
                    .Where(r => r.Lat != 0 || r.Lon != 0)
                    .ToList();
                return Results.Ok(results);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = "geocoding unavailable", detail = ex.Message }, statusCode: 502);
            }
        });
    }

    private static double Num(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.GetString() is { } s &&
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? d : 0;

    private sealed record GeocodeHit(string Name, double Lat, double Lon, string? Type, string? Category);
}
