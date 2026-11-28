using System.Text;

namespace FrostTak.Api.Ots;

/// <summary>
/// An error whose <see cref="Exception.Message"/> mirrors the Python
/// <c>str(e)</c> that OTS puts into its 400 <c>{"success": false, "error": ...}</c> body.
/// </summary>
internal sealed class MeshtasticUrlException(string message) : Exception(message)
{
}

/// <summary>
/// One ChannelSettings message from a Meshtastic URL. <see cref="Raw"/> keeps
/// the wire bytes verbatim — python-protobuf preserves unknown fields when a
/// parsed sub-message is appended to a new ChannelSet, so re-encoding from the
/// raw bytes reproduces OTS's canonical URLs byte-for-byte.
/// </summary>
internal sealed class MeshtasticChannelSettings
{
    public byte[] Raw { get; set; } = [];
    public byte[] Psk { get; set; } = [];
    public string Name { get; set; } = "";
    public bool UplinkEnabled { get; set; }
    public bool DownlinkEnabled { get; set; }
    public int PositionPrecision { get; set; }
}

/// <summary>Parsed Meshtastic ChannelSet: per-channel settings + the shared LoRaConfig.</summary>
internal sealed class MeshtasticChannelSet
{
    public List<MeshtasticChannelSettings> Settings { get; } = [];

    /// <summary>LoRaConfig wire bytes verbatim (occurrences concatenated = protobuf merge).</summary>
    public byte[] LoraConfigRaw { get; set; } = [];

    public int ModemPreset { get; set; }
    public int Region { get; set; }
    public int HopLimit { get; set; }
    public bool TxEnabled { get; set; }
    public int TxPower { get; set; }
    public bool Sx126xRxBoostedGain { get; set; }
}

/// <summary>
/// Minimal hand-rolled protobuf wire reader/writer for the Meshtastic URL
/// payload, plus the Python-compatible urlsafe-base64 and bleach helpers the
/// OTS endpoints need. Field numbers verified against the meshtastic package's
/// generated descriptors and the contract's live example URL:
/// <code>
/// ChannelSet      { repeated ChannelSettings settings = 1; LoRaConfig lora_config = 2; }
/// ChannelSettings { bytes psk = 2; string name = 3; bool uplink_enabled = 5;
///                   bool downlink_enabled = 6; ModuleSettings module_settings = 7; }
/// ModuleSettings  { uint32 position_precision = 1; }
/// LoRaConfig      { bool use_preset = 1; ModemPreset modem_preset = 2; RegionCode region = 7;
///                   uint32 hop_limit = 8; bool tx_enabled = 9; int32 tx_power = 10;
///                   bool sx126x_rx_boosted_gain = 13; }
/// </code>
/// Unknown fields are skipped on parse but survive in the raw bytes, which is
/// what the canonical URL is rebuilt from.
/// </summary>
internal static class MeshtasticUrl
{
    public const string UrlPrefix = "https://meshtastic.org/e/#";

    // str(google.protobuf.message.DecodeError) from ChannelSet.ParseFromString
    // on protobuf 5.x (the runtime the meshtastic package pulls in).
    private const string DecodeErrorMessage =
        "Error parsing message with type 'meshtastic.protobuf.ChannelSet'";

    /// <summary>
    /// bleach.clean as OTS uses it on base64/url material: HTML-escape
    /// <c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c>. Canonical urlsafe-base64 text is
    /// unaffected; anything else is mutated exactly like the Python side.
    /// </summary>
    public static string HtmlEscape(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>urlsafe_b64encode with '=' padding retained, as OTS stores/returns it.</summary>
    public static string EncodeUrlSafeBase64(byte[] data) =>
        Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_');

    /// <summary>
    /// base64.urlsafe_b64decode bug-for-bug: translates <c>-_</c> to <c>+/</c>,
    /// silently discards non-alphabet characters, stops once padding completes
    /// a quantum, and raises binascii's exact error strings otherwise.
    /// </summary>
    public static byte[] DecodePythonUrlSafeBase64(string value)
    {
        var output = new List<byte>();
        var quadPos = 0;
        var pads = 0;
        var dataChars = 0;
        var accum = 0;

        foreach (var raw in value)
        {
            var c = raw == '-' ? '+' : raw == '_' ? '/' : raw;
            if (c == '=')
            {
                if (quadPos >= 2 && quadPos + ++pads >= 4)
                {
                    return [.. output];
                }

                continue;
            }

            var bits = Base64Value(c);
            if (bits < 0)
            {
                continue;
            }

            dataChars++;
            switch (quadPos)
            {
                case 0:
                    accum = bits;
                    quadPos = 1;
                    break;
                case 1:
                    output.Add((byte)((accum << 2) | (bits >> 4)));
                    accum = bits & 0xF;
                    quadPos = 2;
                    break;
                case 2:
                    output.Add((byte)((accum << 4) | (bits >> 2)));
                    accum = bits & 0x3;
                    quadPos = 3;
                    break;
                default:
                    output.Add((byte)((accum << 6) | bits));
                    quadPos = 0;
                    break;
            }
        }

        if (quadPos == 1)
        {
            throw new MeshtasticUrlException(
                $"Invalid base64-encoded string: number of data characters ({dataChars}) cannot be 1 more than a multiple of 4");
        }

        if (quadPos != 0)
        {
            throw new MeshtasticUrlException("Incorrect padding");
        }

        return [.. output];
    }

    /// <summary>Label → int for Config.LoRaConfig.ModemPreset (reverse of OtsShapes).</summary>
    public static int? ModemPresetFromLabel(string label) => label switch
    {
        "LONG_FAST" => 0,
        "LONG_SLOW" => 1,
        "VERY_LONG_SLOW" => 2,
        "MEDIUM_SLOW" => 3,
        "MEDIUM_FAST" => 4,
        "SHORT_SLOW" => 5,
        "SHORT_FAST" => 6,
        "LONG_MODERATE" => 7,
        "SHORT_TURBO" => 8,
        _ => null,
    };

    /// <summary>Label → int for Config.LoRaConfig.RegionCode (reverse of OtsShapes).</summary>
    public static int? LoraRegionFromLabel(string label) => label switch
    {
        "UNSET" => 0,
        "US" => 1,
        "EU_433" => 2,
        "EU_868" => 3,
        "CN" => 4,
        "JP" => 5,
        "ANZ" => 6,
        "KR" => 7,
        "TW" => 8,
        "RU" => 9,
        "IN" => 10,
        "NZ_865" => 11,
        "TH" => 12,
        "LORA_24" => 13,
        "UA_433" => 14,
        "UA_868" => 15,
        "MY_433" => 16,
        "MY_919" => 17,
        "SG_923" => 18,
        _ => null,
    };

    /// <summary>Parses a ChannelSet; any malformed wire data raises the protobuf DecodeError string.</summary>
    public static MeshtasticChannelSet ParseChannelSet(byte[] data)
    {
        var set = new MeshtasticChannelSet();
        var lora = new List<byte>();
        var pos = 0;
        while (pos < data.Length)
        {
            var (field, wire) = ReadTag(data, ref pos);
            if (field == 1 && wire == 2)
            {
                set.Settings.Add(ParseChannelSettings(ReadLengthDelimited(data, ref pos)));
            }
            else if (field == 2 && wire == 2)
            {
                var sub = ReadLengthDelimited(data, ref pos);
                ParseLoraConfig(sub, set);
                lora.AddRange(sub);
            }
            else
            {
                SkipField(data, ref pos, wire);
            }
        }

        set.LoraConfigRaw = [.. lora];
        return set;
    }

    /// <summary>
    /// OTS save_channel URL canonicalization: a fresh single-channel ChannelSet
    /// (that channel + the shared lora_config, which CopyFrom always marks
    /// present, so the field is emitted even when empty), urlsafe-base64'd with
    /// padding behind the meshtastic.org prefix.
    /// </summary>
    public static string BuildChannelUrl(byte[] settingsRaw, byte[] loraConfigRaw)
    {
        var buf = new List<byte>();
        WriteBytesField(buf, 1, settingsRaw);
        WriteBytesField(buf, 2, loraConfigRaw);
        return UrlPrefix + EncodeUrlSafeBase64([.. buf]);
    }

    /// <summary>Serializes a Mode-B ChannelSettings exactly like python-protobuf (fields in number order, defaults omitted).</summary>
    public static byte[] BuildChannelSettingsBytes(byte[] psk, string name, bool uplinkEnabled, bool downlinkEnabled, int positionPrecision)
    {
        var buf = new List<byte>();
        if (psk.Length != 0)
        {
            WriteBytesField(buf, 2, psk);
        }

        if (name.Length != 0)
        {
            WriteBytesField(buf, 3, Encoding.UTF8.GetBytes(name));
        }

        if (uplinkEnabled)
        {
            WriteVarintField(buf, 5, 1);
        }

        if (downlinkEnabled)
        {
            WriteVarintField(buf, 6, 1);
        }

        // module_settings presence is set by the position_precision assignment,
        // so the sub-message is emitted even if its payload were empty.
        var module = new List<byte>();
        if (positionPrecision != 0)
        {
            WriteVarintField(module, 1, (uint)positionPrecision);
        }

        WriteBytesField(buf, 7, [.. module]);
        return [.. buf];
    }

    /// <summary>Serializes a Mode-B LoRaConfig (negative tx_power as the 10-byte two's-complement varint).</summary>
    public static byte[] BuildLoraConfigBytes(bool usePreset, int modemPreset, int region, int hopLimit, bool txEnabled, int txPower, bool sx126xRxBoostedGain)
    {
        var buf = new List<byte>();
        if (usePreset)
        {
            WriteVarintField(buf, 1, 1);
        }

        if (modemPreset != 0)
        {
            WriteVarintField(buf, 2, (ulong)(long)modemPreset);
        }

        if (region != 0)
        {
            WriteVarintField(buf, 7, (ulong)(long)region);
        }

        if (hopLimit != 0)
        {
            WriteVarintField(buf, 8, (uint)hopLimit);
        }

        if (txEnabled)
        {
            WriteVarintField(buf, 9, 1);
        }

        if (txPower != 0)
        {
            WriteVarintField(buf, 10, (ulong)(long)txPower);
        }

        if (sx126xRxBoostedGain)
        {
            WriteVarintField(buf, 13, 1);
        }

        return [.. buf];
    }

    private static MeshtasticChannelSettings ParseChannelSettings(byte[] raw)
    {
        var channel = new MeshtasticChannelSettings { Raw = raw };
        var pos = 0;
        while (pos < raw.Length)
        {
            var (field, wire) = ReadTag(raw, ref pos);
            if (field == 2 && wire == 2)
            {
                channel.Psk = ReadLengthDelimited(raw, ref pos);
            }
            else if (field == 3 && wire == 2)
            {
                channel.Name = ReadUtf8(ReadLengthDelimited(raw, ref pos));
            }
            else if (field == 5 && wire == 0)
            {
                channel.UplinkEnabled = ReadVarint(raw, ref pos) != 0;
            }
            else if (field == 6 && wire == 0)
            {
                channel.DownlinkEnabled = ReadVarint(raw, ref pos) != 0;
            }
            else if (field == 7 && wire == 2)
            {
                // Repeated occurrences merge into the same sub-message.
                ParseModuleSettings(ReadLengthDelimited(raw, ref pos), channel);
            }
            else
            {
                SkipField(raw, ref pos, wire);
            }
        }

        return channel;
    }

    private static void ParseModuleSettings(byte[] data, MeshtasticChannelSettings channel)
    {
        var pos = 0;
        while (pos < data.Length)
        {
            var (field, wire) = ReadTag(data, ref pos);
            if (field == 1 && wire == 0)
            {
                channel.PositionPrecision = unchecked((int)(uint)ReadVarint(data, ref pos));
            }
            else
            {
                SkipField(data, ref pos, wire);
            }
        }
    }

    private static void ParseLoraConfig(byte[] data, MeshtasticChannelSet set)
    {
        var pos = 0;
        while (pos < data.Length)
        {
            var (field, wire) = ReadTag(data, ref pos);
            if (wire != 0)
            {
                SkipField(data, ref pos, wire);
                continue;
            }

            var value = ReadVarint(data, ref pos);
            switch (field)
            {
                case 2: set.ModemPreset = unchecked((int)value); break;
                case 7: set.Region = unchecked((int)value); break;
                case 8: set.HopLimit = unchecked((int)(uint)value); break;
                case 9: set.TxEnabled = value != 0; break;
                case 10: set.TxPower = unchecked((int)value); break;
                case 13: set.Sx126xRxBoostedGain = value != 0; break;
                default: break; // use_preset (1) and anything unknown: not stored.
            }
        }
    }

    private static (int Field, int Wire) ReadTag(byte[] data, ref int pos)
    {
        var key = ReadVarint(data, ref pos);
        var field = key >> 3;
        var wire = (int)(key & 7);
        if (field == 0 || field > 0x1FFFFFFF || wire is 3 or 4 or 6 or 7)
        {
            throw new MeshtasticUrlException(DecodeErrorMessage);
        }

        return ((int)field, wire);
    }

    private static ulong ReadVarint(byte[] data, ref int pos)
    {
        ulong value = 0;
        for (var i = 0; i < 10; i++)
        {
            if (pos >= data.Length)
            {
                throw new MeshtasticUrlException(DecodeErrorMessage);
            }

            var b = data[pos++];
            value |= (ulong)(b & 0x7F) << (7 * i);
            if ((b & 0x80) == 0)
            {
                return value;
            }
        }

        throw new MeshtasticUrlException(DecodeErrorMessage);
    }

    private static byte[] ReadLengthDelimited(byte[] data, ref int pos)
    {
        var length = ReadVarint(data, ref pos);
        if (length > (ulong)(data.Length - pos))
        {
            throw new MeshtasticUrlException(DecodeErrorMessage);
        }

        var slice = data[pos..(pos + (int)length)];
        pos += (int)length;
        return slice;
    }

    private static void SkipField(byte[] data, ref int pos, int wire)
    {
        switch (wire)
        {
            case 0:
                ReadVarint(data, ref pos);
                break;
            case 1:
                if (data.Length - pos < 8)
                {
                    throw new MeshtasticUrlException(DecodeErrorMessage);
                }

                pos += 8;
                break;
            case 2:
                ReadLengthDelimited(data, ref pos);
                break;
            default: // wire 5; others were rejected by ReadTag.
                if (data.Length - pos < 4)
                {
                    throw new MeshtasticUrlException(DecodeErrorMessage);
                }

                pos += 4;
                break;
        }
    }

    // proto3 strings must be valid UTF-8; upb fails the whole parse otherwise.
    private static string ReadUtf8(byte[] data)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(data);
        }
        catch (DecoderFallbackException)
        {
            throw new MeshtasticUrlException(DecodeErrorMessage);
        }
    }

    private static void WriteVarint(List<byte> buf, ulong value)
    {
        do
        {
            var b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0)
            {
                b |= 0x80;
            }

            buf.Add(b);
        }
        while (value != 0);
    }

    private static void WriteVarintField(List<byte> buf, int field, ulong value)
    {
        WriteVarint(buf, ((ulong)field << 3) | 0);
        WriteVarint(buf, value);
    }

    private static void WriteBytesField(List<byte> buf, int field, byte[] data)
    {
        WriteVarint(buf, ((ulong)field << 3) | 2);
        WriteVarint(buf, (ulong)data.Length);
        buf.AddRange(data);
    }

    private static int Base64Value(char c) => c switch
    {
        >= 'A' and <= 'Z' => c - 'A',
        >= 'a' and <= 'z' => c - 'a' + 26,
        >= '0' and <= '9' => c - '0' + 52,
        '+' => 62,
        '/' => 63,
        _ => -1,
    };
}
