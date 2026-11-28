using System.Text.Json;
using Xunit.Sdk;

namespace FrostTak.Api.Tests;

/// <summary>
/// The exact OTS key sets from docs/PORTAL_API_CONTRACT.md. Parity means the
/// key SET matches byte-for-byte (order irrelevant) — nothing missing, nothing
/// extra.
/// </summary>
internal static class OtsKeys
{
    /// <summary>Flask-Security universal envelope.</summary>
    public static readonly string[] Envelope = ["meta", "response"];

    /// <summary>OTS paginate() wrapper.</summary>
    public static readonly string[] Pagination = ["results", "total_pages", "current_page", "per_page", "total"];

    /// <summary>User.to_json(): serialize() + fresh "token".</summary>
    public static readonly string[] UserToJson =
    [
        "id", "username", "active", "last_login_at", "last_login_ip",
        "current_login_at", "current_login_ip", "email", "login_count",
        "euds", "video_streams", "roles", "groups", "group_memberships", "token",
    ];

    /// <summary>Role.serialize().</summary>
    public static readonly string[] Role = ["name", "description", "permissions", "update_timestamp"];

    /// <summary>Group.serialize() — nested in /api/me users; int bitpos, no id.</summary>
    public static readonly string[] GroupSerialize =
        ["name", "distinguishedName", "created", "type", "bitpos", "description"];

    /// <summary>Group.to_json() — /api/groups rows; + id, bitpos as binary string.</summary>
    public static readonly string[] GroupToJson =
        ["name", "distinguishedName", "created", "type", "bitpos", "description", "id"];

    /// <summary>GroupUser.to_json() — "group_memberships" rows on a user.</summary>
    public static readonly string[] GroupMembership = ["username", "group_name", "direction", "active"];

    /// <summary>GET /api/groups/members rows — NO group_name key.</summary>
    public static readonly string[] GroupMemberRow = ["username", "direction", "active"];

    public static readonly string[] SuccessOnly = ["success"];

    public static readonly string[] SuccessError = ["success", "error"];

    /// <summary>POST /api/atak_qr_string: Token.to_json(hash=False) + success/disabled/qr_string.</summary>
    public static readonly string[] AtakQrPost =
        ["sub", "iat", "iss", "aud", "max", "nbf", "exp", "success", "disabled", "qr_string"];

    /// <summary>GET /api/atak_qr_string: the POST shape + total_uses.</summary>
    public static readonly string[] AtakQrGet =
        ["sub", "iat", "iss", "aud", "max", "nbf", "exp", "success", "disabled", "total_uses", "qr_string"];

    /// <summary>MeshtasticChannel.to_json().</summary>
    public static readonly string[] MeshtasticRow =
    [
        "psk", "name", "uplink_enabled", "downlink_enabled", "position_precision",
        "lora_region", "lora_hop_limit", "lora_tx_enabled", "lora_tx_power",
        "lora_sx126x_rx_boosted_gain", "modem_preset", "url",
    ];

    public static readonly string[] GeneratePsk = ["success", "psk"];

    public static readonly string[] MeshtasticPost = ["success", "url"];
}

/// <summary>
/// Exact-key-set assertions over System.Text.Json with a readable diff: the
/// sorted expected/actual lists plus the missing and extra keys.
/// </summary>
internal static class JsonAssert
{
    public static void ExactKeys(JsonElement element, string[] expected, string? context = null)
    {
        var ctx = context is null ? "" : $" ({context})";
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new XunitException($"expected a JSON object{ctx} but got {element.ValueKind}: {element.GetRawText()}");
        }

        var actualKeys = element.EnumerateObject().Select(p => p.Name)
            .OrderBy(n => n, StringComparer.Ordinal).ToList();
        var expectedKeys = expected.OrderBy(n => n, StringComparer.Ordinal).ToList();

        if (!actualKeys.SequenceEqual(expectedKeys, StringComparer.Ordinal))
        {
            var missing = expectedKeys.Except(actualKeys, StringComparer.Ordinal).ToList();
            var extra = actualKeys.Except(expectedKeys, StringComparer.Ordinal).ToList();
            throw new XunitException(
                $"JSON key set mismatch{ctx}\n"
                + $"  expected: [{string.Join(", ", expectedKeys)}]\n"
                + $"  actual:   [{string.Join(", ", actualKeys)}]\n"
                + $"  missing:  [{string.Join(", ", missing)}]\n"
                + $"  extra:    [{string.Join(", ", extra)}]");
        }
    }

    /// <summary>
    /// The Flask-Security error envelope, exact at every level:
    /// <c>{"meta":{"code":N},"response":{"errors":["&lt;message&gt;"]}}</c>.
    /// </summary>
    public static void ErrorEnvelope(JsonElement root, int code, string message, string? context = null)
    {
        var ctx = context is null ? "" : $" ({context})";
        ExactKeys(root, OtsKeys.Envelope, context);

        var meta = root.GetProperty("meta");
        ExactKeys(meta, ["code"], context);
        Assert.Equal(code, meta.GetProperty("code").GetInt32());

        var response = root.GetProperty("response");
        ExactKeys(response, ["errors"], context);
        var errors = response.GetProperty("errors");
        Assert.Equal(JsonValueKind.Array, errors.ValueKind);
        Assert.Equal(1, errors.GetArrayLength());
        var actual = errors[0].GetString();
        Assert.True(message == actual, $"error message mismatch{ctx}: expected \"{message}\" got \"{actual}\"");
    }

    /// <summary>OTS ad-hoc success body: exactly <c>{"success": true}</c>.</summary>
    public static void SuccessTrue(JsonElement root, string? context = null)
    {
        ExactKeys(root, OtsKeys.SuccessOnly, context);
        Assert.True(root.GetProperty("success").GetBoolean());
    }

    /// <summary>OTS ad-hoc error body: exactly <c>{"success": false, "error": "&lt;msg&gt;"}</c>.</summary>
    public static void SuccessError(JsonElement root, string error, string? context = null)
    {
        var ctx = context is null ? "" : $" ({context})";
        ExactKeys(root, OtsKeys.SuccessError, context);
        Assert.False(root.GetProperty("success").GetBoolean());
        var actual = root.GetProperty("error").GetString();
        Assert.True(error == actual, $"error mismatch{ctx}: expected \"{error}\" got \"{actual}\"");
    }
}
