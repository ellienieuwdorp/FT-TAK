namespace FrostTak.Domain.Meshtastic;

/// <summary>
/// A Meshtastic channel definition (OTS meshtastic_channels row). Enum-like
/// fields store the raw protobuf ints; the OTS serializer maps them to labels.
/// <see cref="Psk"/> is urlsafe-base64, empty = unencrypted.
/// </summary>
public sealed class MeshtasticChannel
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Psk { get; set; } = "";
    public bool UplinkEnabled { get; set; }
    public bool DownlinkEnabled { get; set; }
    public int PositionPrecision { get; set; } = 32;
    public int LoraRegion { get; set; }
    public int LoraHopLimit { get; set; } = 3;
    public bool LoraTxEnabled { get; set; } = true;
    public int LoraTxPower { get; set; }
    public bool LoraSx126xRxBoostedGain { get; set; }
    public int ModemPreset { get; set; }
}
