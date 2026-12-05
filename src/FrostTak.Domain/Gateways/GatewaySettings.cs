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

    /// <summary>
    /// Fleet-wide defaults for the fields a gateway may leave unset (null) in its
    /// own ConfigJson to inherit these instead. Connection details (usb/tcp,
    /// device path, lat/lon) are never defaultable here — always per-gateway.
    /// Null fields here fall back to <see cref="Gateway.DefaultConfigJson"/>'s
    /// hardcoded literals, so an admin can override just one field.
    /// </summary>
    public bool? DefaultChatEnabled { get; set; }

    /// <summary>
    /// Fleet-wide default channel bindings — null/empty means a gateway that
    /// leaves <c>meshChannels</c> unset in its own config falls back to the
    /// daemon's own hardcoded single-channel default (index 0, no fleet-level
    /// override set here yet).
    /// </summary>
    public List<MeshChannelBinding>? DefaultMeshChannels { get; set; }

    public string? DefaultCallsignPrefix { get; set; }
    public string? DefaultCotType { get; set; }
    public string? DefaultGroupName { get; set; }
    public string? DefaultGroupRole { get; set; }
    public int? DefaultStaleSeconds { get; set; }
    public int? DefaultHeartbeatSeconds { get; set; }
    public int? DefaultConfigPollSeconds { get; set; }
    public bool? DefaultDebug { get; set; }
}

/// <summary>
/// Maps one local Meshtastic channel INDEX to a FrostTak channel (one of the
/// Access → Channels entries) and which direction(s) relay across it. Mirrors
/// the ft-cot-gateway daemon's <c>config.MeshChannelBinding</c> — keep both in
/// sync. A message's shared channel NAME (not its raw index number) is what
/// the relay translates across gateways, and index-less/disabled channels are
/// simply never relayed in that direction — see GatewayChatRelayService.
/// </summary>
public sealed class MeshChannelBinding
{
    /// <summary>Meshtastic has exactly 8 channels; valid indices are 0..<see cref="MaxIndex"/>.</summary>
    public const int MaxIndex = 7;

    /// <summary>Number of Meshtastic channels per node (0-7).</summary>
    public const int ChannelCount = 8;

    public int Index { get; set; }
    public string Channel { get; set; } = "";
    public bool RelayIn { get; set; }
    public bool RelayOut { get; set; }
}
