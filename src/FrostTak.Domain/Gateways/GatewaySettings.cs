namespace FrostTak.Domain.Gateways;

/// <summary>
/// Global, admin-toggleable settings for the CoT Gateway fleet. Persisted as a
/// single JSON row (see the JsonFileRepository registration in Program.cs) so it
/// needs no schema migration.
/// </summary>
public sealed class GatewaySettings
{
    public const string SingletonId = "global";

    public string Id { get; set; } = SingletonId;

    /// <summary>
    /// When true, every gateway without an explicit per-gateway pin tracks the
    /// latest published release and self-updates to it.
    /// </summary>
    public bool AutoUpdate { get; set; }
}
