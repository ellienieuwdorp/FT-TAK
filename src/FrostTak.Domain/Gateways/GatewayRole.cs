namespace FrostTak.Domain.Gateways;

/// <summary>
/// Deployment role of a gateway in the mesh-extension topology. Informational
/// for the fleet/monitoring view (which sites are the "cell towers", which are
/// mobile); the actual relay policy still comes from the channel bindings, so
/// changing a role never silently opens or closes a channel.
/// </summary>
public static class GatewayRole
{
    /// <summary>Fixed high-site relay — the "cell tower" of a mesh island:
    /// good antenna/height, mains or solar power, backhauled to FT-TAK.</summary>
    public const string Tower = "tower";

    /// <summary>Fixed relay/repeater site that is not a primary tower.</summary>
    public const string Relay = "relay";

    /// <summary>Vehicle/portable bridge that moves between coverage areas.</summary>
    public const string Mobile = "mobile";

    /// <summary>Generic leaf bridge (the default for existing gateways).</summary>
    public const string Node = "node";

    public static readonly string[] All = [Tower, Relay, Mobile, Node];

    /// <summary>Canonical lowercase role, falling back to <see cref="Node"/>.</summary>
    public static string Normalize(string? role)
    {
        var value = role?.Trim().ToLowerInvariant();
        return value is Tower or Relay or Mobile ? value : Node;
    }
}
