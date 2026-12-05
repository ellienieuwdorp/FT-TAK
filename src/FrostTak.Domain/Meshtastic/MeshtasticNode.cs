namespace FrostTak.Domain.Meshtastic;

/// <summary>
/// A node in the central Meshtastic node database. Learned automatically from
/// any gateway's mesh traffic (NODEINFO / POSITION / TELEMETRY) or added by an
/// admin, keyed by canonical Meshtastic node id (<c>!xxxxxxxx</c>). Redistributed
/// back to every gateway so one gateway learning a node benefits the whole fleet
/// (and the daemons can re-announce it onto their own meshes). Proof fields
/// record which gateway last heard it and when.
/// </summary>
public sealed class MeshtasticNode
{
    /// <summary>Canonical node id, e.g. <c>!a4c138b4</c> (key).</summary>
    public string Id { get; set; } = "";

    /// <summary>Raw node number (uint32) as a string; canonical id is <c>!</c> + hex.</summary>
    public string NodeNum { get; set; } = "";

    /// <summary>Long name (e.g. "Matt's T-Beam").</summary>
    public string LongName { get; set; } = "";

    /// <summary>Short name (4 chars).</summary>
    public string ShortName { get; set; } = "";

    /// <summary>Hardware model enum name/number (empty if unknown).</summary>
    public string HwModel { get; set; } = "";

    /// <summary>Meshtastic role (e.g. CLIENT, ROUTER; empty if unknown).</summary>
    public string Role { get; set; } = "";

    /// <summary>Base64 public key (PKI), if the node advertises one.</summary>
    public string PublicKey { get; set; } = "";

    /// <summary>Last known latitude (degrees).</summary>
    public double? Lat { get; set; }

    /// <summary>Last known longitude (degrees).</summary>
    public double? Lon { get; set; }

    /// <summary>Last known altitude (meters).</summary>
    public double? Alt { get; set; }

    /// <summary>Last known battery percentage.</summary>
    public int? Battery { get; set; }

    /// <summary>Last known SNR (dB).</summary>
    public float? Snr { get; set; }

    /// <summary>Last known RSSI.</summary>
    public int? Rssi { get; set; }

    /// <summary>Gateway id that last reported this node.</summary>
    public string SourceGatewayId { get; set; } = "";

    /// <summary>First time any gateway reported this node.</summary>
    public DateTimeOffset FirstSeen { get; set; }

    /// <summary>Most recent time any gateway reported this node.</summary>
    public DateTimeOffset LastSeen { get; set; }
}
