using System.Text.Json.Serialization;

namespace FrostTak.Domain.Gateways;

/// <summary>
/// A CoT Gateway: an edge daemon (e.g. a Meshtastic bridge on a Raspberry Pi)
/// that connects to FT-TAK with a dedicated <c>ftk_</c> API key, reports health
/// over heartbeats, and polls its remotely-managed configuration. A mutable row
/// entity (modelled on <c>StoredEud</c>): string <see cref="Id"/> key, type-
/// specific settings carried as a JSON string rather than a nested object to
/// keep the EF mapping flat and additively self-healing.
/// </summary>
public sealed class Gateway
{
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>Gateway kind (currently <c>meshtastic</c>).</summary>
    public string Type { get; set; } = "meshtastic";

    /// <summary>Deployment role in the mesh-extension topology — see
    /// <see cref="GatewayRole"/>. Monitoring/UI only; relay policy is still
    /// governed by the per-gateway channel bindings.</summary>
    public string Role { get; set; } = GatewayRole.Node;

    /// <summary>Id of the dedicated <c>ApiKey</c> minted for this gateway.</summary>
    public string ApiKeyId { get; set; } = "";

    /// <summary>
    /// Plaintext of the gateway's API key, kept so the public <c>install.sh</c>
    /// endpoint can bake it into the installer (the stored ApiKey holds only a
    /// hash and cannot be reversed). Gated behind the per-gateway install token;
    /// never serialized to clients. Internal self-hosted-tool tradeoff.
    /// </summary>
    [JsonIgnore]
    public string ApiKeyPlain { get; set; } = "";

    /// <summary>Remotely-managed, type-specific settings as a JSON string.</summary>
    public string? ConfigJson { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Random token gating the public <c>install.sh</c> retrieval.</summary>
    public string InstallToken { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }

    public string? CreatedBy { get; set; }

    public DateTimeOffset? LastHeartbeat { get; set; }

    public string? LastIp { get; set; }

    public string? Version { get; set; }

    /// <summary>
    /// Admin-pinned desired release tag (e.g. <c>v0.2.0</c>), the literal
    /// <c>latest</c> to track the newest release, or null/empty to leave this
    /// gateway on its current version. Drives the self-update instruction the
    /// daemon receives with its config.
    /// </summary>
    public string? TargetVersion { get; set; }

    /// <summary>Free-form JSON the daemon reports: connection/nodes/lastError/update/channels/radioConfig.</summary>
    public string? StatusJson { get; set; }

    /// <summary>
    /// One-shot admin command: "next time this gateway polls its config, tell
    /// it to reconnect and re-run the handshake" (which re-captures channels,
    /// PSKs, and the raw radio config). Cleared by the server the moment it's
    /// served, so it fires exactly once per click.
    /// </summary>
    public bool RefreshRequested { get; set; }

    /// <summary>
    /// One-shot admin command: restart just the daemon process (systemd's
    /// <c>Restart=always</c> relaunches it immediately — no privilege needed,
    /// the daemon just exits). Cleared once served.
    /// </summary>
    public bool ServiceRestartRequested { get; set; }

    /// <summary>
    /// One-shot admin command: reboot the whole host. The daemon runs
    /// unprivileged (systemd <c>NoNewPrivileges=true</c>, so sudo/setuid can't
    /// grant it root) — it signals a privileged sibling unit via a sentinel
    /// file under its RuntimeDirectory rather than rebooting directly. Only
    /// takes effect on gateways reinstalled after that sibling unit shipped
    /// (see deploy/install.sh / InstallScript). Cleared once served.
    /// </summary>
    public bool HostRestartRequested { get; set; }

    /// <summary>A sane default config for the given gateway type.</summary>
    // Canonical remote-config schema — MUST match the ft-cot-gateway daemon's
    // Remote struct and the frontend Gateways.jsx MESH_DEFAULT. Connection
    // details and lat/lon are always concrete (never inherited). Every other
    // field defaults to null so a new gateway inherits the fleet-wide defaults
    // (GatewaySettings) — see GatewayEndpoints.ResolveMeshConfig, which resolves
    // null fields to the global default and then a hardcoded fallback before
    // the value ever reaches the daemon (which never sees null for these).
    public static string DefaultConfigJson(string type) => type switch
    {
        "meshtastic" =>
            "{\"connection\":\"usb\",\"devicePath\":\"\",\"tcpHost\":\"\",\"tcpPort\":4403,"
            + "\"channel\":null,\"meshChannels\":null,"
            + "\"callsignPrefix\":null,\"cotType\":null,"
            + "\"groupName\":null,\"groupRole\":null,\"staleSeconds\":null,"
            + "\"heartbeatSeconds\":null,\"configPollSeconds\":null,\"chatEnabled\":null,\"debug\":null,"
            + "\"lat\":null,\"lon\":null}",
        _ => "{}",
    };
}
