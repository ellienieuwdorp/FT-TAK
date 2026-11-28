using System.Net;
using System.Text;
using System.Text.Json;

namespace FrostTak.Api.Tests;

/// <summary>
/// Meshtastic parity (contract group "qr-mesh-trust"): a REAL two-channel
/// ChannelSet protobuf URL (hand-encoded fixture below) must yield one stored
/// row per channel with label-string enums and padded urlsafe-base64 psks,
/// plus the generate_psk shape and the UnmappedInstanceError delete quirk.
/// </summary>
[Collection(OtsParityCollection.Name)]
public class OtsMeshtasticParityTests(OtsParityFixture fx)
{
    private const string NameA = "ParityChanA";
    private const string NameB = "ParityChanB";

    private static readonly byte[] PskA = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
    private static readonly byte[] PskB = Enumerable.Range(161, 16).Select(i => (byte)i).ToArray();

    [Fact]
    public async Task Generate_psk_returns_44_char_padded_urlsafe_base64()
    {
        var resp = await fx.Client.GetAsync(OtsHttp.WithToken("/api/meshtastic/generate_psk", fx.AdminToken));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        var root = doc.RootElement;
        JsonAssert.ExactKeys(root, OtsKeys.GeneratePsk);
        Assert.True(root.GetProperty("success").GetBoolean());

        // urlsafe_b64encode(os.urandom(32)) → 44 chars ending in '='.
        Assert.Matches("^[A-Za-z0-9_-]{43}=$", root.GetProperty("psk").GetString());
    }

    [Fact]
    public async Task Multi_channel_url_round_trip_stores_one_row_per_channel()
    {
        var url = BuildTwoChannelUrl();

        // POST → {"success": true, "url": "<canonical URL of the LAST channel>"}.
        var post = await fx.Client.PostAsync(OtsHttp.WithToken("/api/meshtastic/channel", fx.AdminToken),
            OtsHttp.JsonBody(new { url }));
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        string? lastUrl;
        using (var doc = await post.ReadJsonAsync())
        {
            var root = doc.RootElement;
            JsonAssert.ExactKeys(root, OtsKeys.MeshtasticPost, "POST meshtastic/channel");
            Assert.True(root.GetProperty("success").GetBoolean());
            lastUrl = root.GetProperty("url").GetString();
            Assert.StartsWith("https://meshtastic.org/e/#", lastUrl);
        }

        var get = await fx.Client.GetAsync(
            OtsHttp.WithToken("/api/meshtastic/channel?per_page=100", fx.AdminToken));
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using (var doc = await get.ReadJsonAsync())
        {
            var root = doc.RootElement;
            JsonAssert.ExactKeys(root, OtsKeys.Pagination);

            var rows = root.GetProperty("results").EnumerateArray()
                .Where(r => r.GetProperty("name").GetString() is NameA or NameB).ToList();
            Assert.Equal(2, rows.Count);

            var rowA = rows.Single(r => r.GetProperty("name").GetString() == NameA);
            var rowB = rows.Single(r => r.GetProperty("name").GetString() == NameB);
            AssertChannelRow(rowA, NameA, PskA);
            AssertChannelRow(rowB, NameB, PskB);

            // Each channel gets its own canonical single-channel URL; the POST
            // response carried the LAST channel's.
            Assert.NotEqual(rowA.GetProperty("url").GetString(), rowB.GetProperty("url").GetString());
            Assert.Equal(rowB.GetProperty("url").GetString(), lastUrl);
        }
    }

    [Fact]
    public async Task Delete_unknown_url_returns_unmapped_nonetype_quirk()
    {
        // db.session.delete(None) → UnmappedInstanceError, str() exactly
        // "Class 'builtins.NoneType' is not mapped" (audit correction 1).
        var resp = await fx.Client.DeleteAsync(OtsHttp.WithToken(
            "/api/meshtastic/channel?url=" + Uri.EscapeDataString("https://meshtastic.org/e/#AAAAAAAA"),
            fx.AdminToken));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.SuccessError(doc.RootElement, "Class 'builtins.NoneType' is not mapped");
    }

    [Fact]
    public async Task Meshtastic_routes_anonymous_return_401_envelope()
    {
        var resp = await fx.Client.GetAsync("/api/meshtastic/generate_psk");

        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        using var doc = await resp.ReadJsonAsync();
        JsonAssert.ErrorEnvelope(doc.RootElement, 401, "You must sign in to view this resource.");
    }

    private static void AssertChannelRow(JsonElement row, string name, byte[] psk)
    {
        JsonAssert.ExactKeys(row, OtsKeys.MeshtasticRow, $"channel row {name}");

        // psk stored as urlsafe base64 WITH '=' padding retained.
        var expectedPsk = UrlSafeBase64(psk, keepPadding: true);
        Assert.Equal(expectedPsk, row.GetProperty("psk").GetString());
        Assert.EndsWith("=", row.GetProperty("psk").GetString());

        Assert.Equal(name, row.GetProperty("name").GetString());
        Assert.True(row.GetProperty("uplink_enabled").GetBoolean());
        Assert.True(row.GetProperty("downlink_enabled").GetBoolean());
        Assert.Equal(32, row.GetProperty("position_precision").GetInt32());

        // Enum fields serialize as LABEL STRINGS, not ints.
        Assert.Equal("US", row.GetProperty("lora_region").GetString());
        Assert.Equal("MEDIUM_SLOW", row.GetProperty("modem_preset").GetString());

        Assert.Equal(3, row.GetProperty("lora_hop_limit").GetInt32());
        Assert.True(row.GetProperty("lora_tx_enabled").GetBoolean());
        Assert.Equal(30, row.GetProperty("lora_tx_power").GetInt32());
        Assert.True(row.GetProperty("lora_sx126x_rx_boosted_gain").GetBoolean());
        Assert.StartsWith("https://meshtastic.org/e/#", row.GetProperty("url").GetString());
    }

    // --- minimal protobuf wire-format encoder for the meshtastic ChannelSet ---
    // ChannelSet { repeated ChannelSettings settings = 1; LoRaConfig lora_config = 2; }
    // ChannelSettings { bytes psk = 2; string name = 3; bool uplink_enabled = 5;
    //                   bool downlink_enabled = 6; ModuleSettings module_settings = 7; }
    // ModuleSettings  { uint32 position_precision = 1; }
    // LoRaConfig      { bool use_preset = 1; ModemPreset modem_preset = 2;
    //                   RegionCode region = 7; uint32 hop_limit = 8; bool tx_enabled = 9;
    //                   int32 tx_power = 10; bool sx126x_rx_boosted_gain = 13; }

    private static string BuildTwoChannelUrl()
    {
        var set = new List<byte>();
        WriteLenField(set, 1, ChannelSettingsBytes(PskA, NameA));
        WriteLenField(set, 1, ChannelSettingsBytes(PskB, NameB));
        WriteLenField(set, 2, LoraConfigBytes());

        // Meshtastic share links strip the base64 padding; OTS re-pads before decoding.
        return "https://meshtastic.org/e/#" + UrlSafeBase64(set.ToArray(), keepPadding: false);
    }

    private static byte[] ChannelSettingsBytes(byte[] psk, string name)
    {
        var b = new List<byte>();
        WriteLenField(b, 2, psk);
        WriteLenField(b, 3, Encoding.UTF8.GetBytes(name));
        WriteVarintField(b, 5, 1); // uplink_enabled
        WriteVarintField(b, 6, 1); // downlink_enabled

        var module = new List<byte>();
        WriteVarintField(module, 1, 32); // position_precision
        WriteLenField(b, 7, module.ToArray());
        return b.ToArray();
    }

    private static byte[] LoraConfigBytes()
    {
        var b = new List<byte>();
        WriteVarintField(b, 1, 1);   // use_preset = true
        WriteVarintField(b, 2, 3);   // modem_preset = MEDIUM_SLOW
        WriteVarintField(b, 7, 1);   // region = US
        WriteVarintField(b, 8, 3);   // hop_limit = 3
        WriteVarintField(b, 9, 1);   // tx_enabled = true
        WriteVarintField(b, 10, 30); // tx_power = 30
        WriteVarintField(b, 13, 1);  // sx126x_rx_boosted_gain = true
        return b.ToArray();
    }

    private static void WriteVarint(List<byte> buf, ulong value)
    {
        while (value >= 0x80)
        {
            buf.Add((byte)(value | 0x80));
            value >>= 7;
        }

        buf.Add((byte)value);
    }

    private static void WriteVarintField(List<byte> buf, int field, ulong value)
    {
        WriteVarint(buf, (ulong)(field << 3));
        WriteVarint(buf, value);
    }

    private static void WriteLenField(List<byte> buf, int field, byte[] payload)
    {
        WriteVarint(buf, (ulong)((field << 3) | 2));
        WriteVarint(buf, (ulong)payload.Length);
        buf.AddRange(payload);
    }

    private static string UrlSafeBase64(byte[] bytes, bool keepPadding)
    {
        var s = Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_');
        return keepPadding ? s : s.TrimEnd('=');
    }
}
