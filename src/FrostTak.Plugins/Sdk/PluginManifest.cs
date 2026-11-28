namespace FrostTak.Plugins.Sdk;

/// <summary>
/// Identity + metadata a plugin declares about itself. For built-in plugins the
/// manifest lives in code; for uploaded .zip plugins the same shape is read
/// from the bundle's <c>plugin.json</c> (which adds the loader-only fields
/// <see cref="EntryAssembly"/>/<see cref="EntryType"/>/<see cref="Sha256"/>).
/// </summary>
public sealed record PluginManifest
{
    /// <summary>Stable slug used as the registry key (e.g. <c>ais</c>).</summary>
    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Version { get; init; }

    public string? Author { get; init; }

    public string? Description { get; init; }

    /// <summary><c>backend</c> or <c>frontend</c>.</summary>
    public string Kind { get; init; } = "backend";

    /// <summary>
    /// Declarative settings schema: the admin console renders one settings page
    /// per plugin from these fields, so uploaded plugins get a settings UI
    /// without shipping any frontend code.
    /// </summary>
    public IReadOnlyList<PluginSettingField> Settings { get; init; } = [];

    // --- .zip bundle loader fields (ignored for built-ins) ---

    /// <summary>File name of the assembly inside the bundle to load.</summary>
    public string? EntryAssembly { get; init; }

    /// <summary>Fully-qualified type implementing <c>IFtPlugin</c>.</summary>
    public string? EntryType { get; init; }

    /// <summary>Hex SHA-256 of <see cref="EntryAssembly"/>, integrity-checked on upload.</summary>
    public string? Sha256 { get; init; }
}

/// <summary>
/// One field on a plugin's settings page. <paramref name="Type"/> is one of
/// <c>text</c>, <c>password</c>, <c>number</c>, <c>boolean</c>, <c>textarea</c>.
/// Password values are write-only through the API: reads return a mask and an
/// unchanged mask on save keeps the stored secret.
/// </summary>
public sealed record PluginSettingField(
    string Key,
    string Label,
    string Type = "text",
    string? Placeholder = null,
    string? Help = null,
    string? Default = null,
    // For Type="select": comma-separated choices, e.g. "dot,vessel,aircraft".
    string? Options = null);
