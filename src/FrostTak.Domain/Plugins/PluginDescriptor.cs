namespace FrostTak.Domain.Plugins;

/// <summary>
/// A registered plugin. <see cref="Kind"/> is <c>backend</c> (a loadable server
/// assembly adding endpoints/CoT processors) or <c>frontend</c> (a dynamic panel
/// or page in the web client). Registration + enable/disable is the seed of the
/// Plugins context; actual loading and lifecycle hooks follow.
/// </summary>
public sealed class PluginDescriptor
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "0.0.0";

    /// <summary><c>backend</c> or <c>frontend</c>.</summary>
    public string Kind { get; set; } = "backend";

    public bool Enabled { get; set; }
    public string? Description { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public string? Author { get; set; }

    /// <summary>
    /// True for plugins compiled into the server (shipped by default). Built-in
    /// plugins can be removed (<see cref="Removed"/>) but their row is kept so
    /// the removal survives restarts and the plugin can be re-added without a
    /// re-upload; uploaded .zip plugins are deleted outright instead.
    /// </summary>
    public bool BuiltIn { get; set; }

    /// <summary>A removed built-in: not loaded, hidden from the active list.</summary>
    public bool Removed { get; set; }

    /// <summary>Plugin-defined settings as a JSON object (schema in the manifest).</summary>
    public string? SettingsJson { get; set; }
}
