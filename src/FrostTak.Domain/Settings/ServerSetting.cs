namespace FrostTak.Domain.Settings;

/// <summary>
/// A single server-wide setting or secret, keyed by name — a tiny key/value row
/// so a value (e.g. the tile-access token) persists in the database across
/// restarts alongside the rest of the server's data, rather than in a config
/// file. <see cref="Id"/> is the key.
/// </summary>
public sealed class ServerSetting
{
    public string Id { get; set; } = "";

    public string Value { get; set; } = "";
}
