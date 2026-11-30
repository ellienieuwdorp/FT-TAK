namespace FrostTak.Domain.Maps;

/// <summary>
/// A map tile source in ATAK's <c>&lt;customMapSource&gt;</c> form. The canonical
/// <see cref="Url"/> uses ATAK's <c>{$z}/{$x}/{$y}</c> placeholders; the web map
/// consumes the same source by swapping them to MapLibre's <c>{z}/{x}/{y}</c>.
/// Sources can be uploaded (ATAK XML), created from a URL template, downloaded
/// as the XML ATAK imports, and bundled into data packages — so the server, the
/// web client, and every EUD share one set of basemaps.
/// </summary>
public sealed class MapSource
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>Tile URL template with ATAK placeholders, e.g. <c>https://…/{$z}/{$x}/{$y}.png</c>.</summary>
    public string Url { get; set; } = "";

    public int MinZoom { get; set; }

    public int MaxZoom { get; set; } = 19;

    /// <summary><c>png</c> | <c>jpg</c>.</summary>
    public string TileType { get; set; } = "png";

    public string BackgroundColor { get; set; } = "#000000";

    /// <summary>Seeded built-in (default basemap) vs user-added.</summary>
    public bool BuiltIn { get; set; }

    /// <summary>
    /// Bundle this source into the ATAK enrollment profile zip (subject to the
    /// server-wide <c>EnrollmentOptions.DeployMapSources</c> switch). On by
    /// default; turn off per-source to keep a one-off/test basemap out of
    /// every EUD's enrollment bundle.
    /// </summary>
    public bool InstallOnEnrollment { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }
}
