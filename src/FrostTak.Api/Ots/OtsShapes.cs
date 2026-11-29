using FrostTak.Domain.Access;
using FrostTak.Domain.Identity;
using FrostTak.Domain.Meshtastic;
using FrostTak.Infrastructure.Persistence;

namespace FrostTak.Api.Ots;

/// <summary>
/// The OTS model serializers (User/Role/Group/GroupUser/Token/Meshtastic) as
/// exact-key dictionaries. Datetimes are RFC-1123 HTTP-date strings; nulls are
/// kept as explicit null entries.
/// </summary>
public static class OtsShapes
{
    // OTS evaluates Role.update_timestamp / Group.created defaults once per
    // process; a stable server-start stamp reproduces that.
    private static readonly DateTimeOffset StartTime = DateTimeOffset.UtcNow;

    public static Dictionary<string, object?> RoleJson(Role role) => new()
    {
        ["name"] = role.Name,
        ["description"] = role.Description,
        ["permissions"] = role.Name switch
        {
            "administrator" => new List<object?> { "administrator" },
            "user" => new List<object?> { "user-read", "user-write" },
            _ => null,
        },
        ["update_timestamp"] = OtsJson.HttpDate(StartTime),
    };

    /// <summary>Group.serialize(): int bitpos, no id — the shape nested in users.</summary>
    public static Dictionary<string, object?> GroupSerialize(Group g) => new()
    {
        ["name"] = g.Name,
        ["distinguishedName"] = g.DistinguishedName,
        ["created"] = OtsJson.HttpDate(g.CreatedAt),
        ["type"] = "SYSTEM",
        ["bitpos"] = g.Bitpos,
        ["description"] = g.Description,
    };

    /// <summary>Group.to_json(): serialize() + id, bitpos as a binary STRING ("11").</summary>
    public static Dictionary<string, object?> GroupToJson(Group g)
    {
        var json = GroupSerialize(g);
        json["id"] = g.IntId;
        json["bitpos"] = Convert.ToString(g.Bitpos, 2);
        return json;
    }

    public static Dictionary<string, object?> GroupMemberJson(OtsGroupMember m) => new()
    {
        ["username"] = m.Username,
        ["group_name"] = m.GroupName,
        ["direction"] = m.Direction,
        ["active"] = m.Active,
    };

    /// <summary>
    /// User.serialize(). <paramref name="memberGroups"/> holds the user's
    /// groups; "groups" emits one Group.serialize() PER MEMBERSHIP ROW (a user
    /// with IN+OUT rows sees the group twice — OTS does not dedupe).
    /// </summary>
    public static Dictionary<string, object?> UserSerialize(
        User u,
        IReadOnlyList<Role> allRoles,
        IReadOnlyList<Group> memberGroups,
        IReadOnlyList<OtsGroupMember> memberships,
        IReadOnlyList<Dictionary<string, object?>>? euds = null)
    {
        var role = allRoles.FirstOrDefault(r => r.Name == u.Role)
                   ?? new Role { Id = u.Role, Name = u.Role };

        var groups = new List<object?>();
        foreach (var m in memberships)
        {
            var g = memberGroups.FirstOrDefault(x => x.Name == m.GroupName);
            if (g is not null)
            {
                groups.Add(GroupSerialize(g));
            }
        }

        return new Dictionary<string, object?>
        {
            ["id"] = u.IntId,
            ["username"] = u.Username,
            ["active"] = u.Enabled,
            ["last_login_at"] = OtsJson.HttpDate(u.LastLoginAt),
            ["last_login_ip"] = u.LastLoginIp,
            ["current_login_at"] = OtsJson.HttpDate(u.CurrentLoginAt),
            ["current_login_ip"] = u.CurrentLoginIp,
            ["email"] = u.Email,
            ["login_count"] = u.LoginCount == 0 ? null : (object)u.LoginCount,
            ["euds"] = euds is null ? new List<object?>() : euds.Cast<object?>().ToList(),
            ["video_streams"] = new List<object?>(),
            ["roles"] = new List<object?> { RoleJson(role) },
            ["groups"] = groups,
            ["group_memberships"] = memberships.Select(m => (object?)GroupMemberJson(m)).ToList(),
        };
    }

    /// <summary>User.to_json(): serialize() + a fresh opaque auth token.</summary>
    public static Dictionary<string, object?> UserToJson(
        User u,
        IReadOnlyList<Role> allRoles,
        IReadOnlyList<Group> memberGroups,
        IReadOnlyList<OtsGroupMember> memberships,
        string token,
        IReadOnlyList<Dictionary<string, object?>>? euds = null)
    {
        var json = UserSerialize(u, allRoles, memberGroups, memberships, euds);
        json["token"] = token;
        return json;
    }

    /// <summary>
    /// OTS Team.colors — team name → hex. "White" really is #000000 in OTS
    /// (kept sic); a stored team name OUTSIDE this map is OTS's KeyError →
    /// werkzeug 500, which callers of <see cref="EudJson"/> must reproduce.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> TeamColors = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Cyan"] = "#00FFFF",
        ["White"] = "#000000",
        ["Yellow"] = "#FFFF00",
        ["Orange"] = "#FFA500",
        ["Magenta"] = "#FF00FF",
        ["Red"] = "#FF0000",
        ["Maroon"] = "#800000",
        ["Purple"] = "#800080",
        ["Dark Blue"] = "#00008B",
        ["Blue"] = "#0000FF",
        ["Teal"] = "#008080",
        ["Green"] = "#00FF00",
        ["Dark Green"] = "#228B22",
        ["Brown"] = "#964B00",
        ["Gray"] = "#808080",
    };

    /// <summary>
    /// EUD.serialize(): the 12-key shape nested in User payloads (/api/me,
    /// /api/users) — HTTP-date last_event_time, unlike to_json's ISO8601.
    /// team_id stays null (FT-TAK has no Team table).
    /// </summary>
    public static Dictionary<string, object?> EudSerialize(StoredEud e, int? userId, DateTimeOffset onlineSince) => new()
    {
        ["uid"] = e.Uid,
        ["callsign"] = e.Callsign,
        ["device"] = e.Device,
        ["os"] = e.Os,
        ["platform"] = e.Platform,
        ["version"] = e.TakVersion,
        ["phone_number"] = PhoneNumber(e),
        ["last_event_time"] = OtsJson.HttpDate(e.LastSeen),
        ["last_status"] = LastStatus(e, onlineSince),
        ["user_id"] = userId,
        ["team_id"] = null,
        ["team_role"] = e.TeamRole,
    };

    /// <summary>
    /// EUD.to_json(): the 16-key GET /api/eud row (alphabetical keys, matching
    /// the contract's literal example). last_point is hardcoded null in OTS;
    /// data_packages/config_hash are null until FT-TAK models the
    /// data-package↔creator/certificate links. team_color resolves through
    /// <see cref="TeamColors"/> — the caller 500s unknown SERVED teams before
    /// calling this, so an unknown name here degrades to null.
    /// </summary>
    public static Dictionary<string, object?> EudJson(StoredEud e, string? username, DateTimeOffset onlineSince) => new()
    {
        ["callsign"] = e.Callsign,
        ["config_hash"] = null,
        ["data_packages"] = null,
        ["device"] = e.Device,
        ["last_event_time"] = OtsJson.Iso8601Z(e.LastSeen),
        ["last_ip"] = e.LastIp,
        ["last_point"] = null,
        ["last_status"] = LastStatus(e, onlineSince),
        ["os"] = e.Os,
        ["phone_number"] = PhoneNumber(e),
        ["platform"] = e.Platform,
        ["team"] = e.TeamName,
        ["team_color"] = e.TeamName is not null && TeamColors.TryGetValue(e.TeamName, out var color) ? color : null,
        ["team_role"] = e.TeamRole,
        ["uid"] = e.Uid,
        ["username"] = username,
        ["version"] = e.TakVersion,
    };

    /// <summary>OTS wires phone_number as an int; the stored string goes out parsed or null.</summary>
    private static object? PhoneNumber(StoredEud e) =>
        e.PhoneNumber is not null && long.TryParse(e.PhoneNumber, out var n) ? n : null;

    /// <summary>Same 5-minute liveness rule as /Marti/api/clientEndPoints.</summary>
    private static string LastStatus(StoredEud e, DateTimeOffset onlineSince) =>
        e.LastSeen >= onlineSince ? "Connected" : "Disconnected";

    /// <summary>Token.to_json(hash=False): all 7 claim keys always present.</summary>
    public static Dictionary<string, object?> QrTokenJson(OtsQrToken t) => new()
    {
        ["sub"] = t.Username,
        ["iat"] = t.Iat,
        ["iss"] = "OpenTAKServer",
        ["aud"] = "OpenTAKServer",
        ["max"] = t.MaxUses,
        ["nbf"] = t.Nbf,
        ["exp"] = t.Exp,
    };

    public static string ModemPresetLabel(int value) => value switch
    {
        1 => "LONG_SLOW",
        2 => "VERY_LONG_SLOW",
        3 => "MEDIUM_SLOW",
        4 => "MEDIUM_FAST",
        5 => "SHORT_SLOW",
        6 => "SHORT_FAST",
        7 => "LONG_MODERATE",
        8 => "SHORT_TURBO",
        _ => "LONG_FAST",
    };

    public static string LoraRegionLabel(int value) => value switch
    {
        1 => "US",
        2 => "EU_433",
        3 => "EU_868",
        4 => "CN",
        5 => "JP",
        6 => "ANZ",
        7 => "KR",
        8 => "TW",
        9 => "RU",
        10 => "IN",
        11 => "NZ_865",
        12 => "TH",
        13 => "LORA_24",
        14 => "UA_433",
        15 => "UA_868",
        16 => "MY_433",
        17 => "MY_919",
        18 => "SG_923",
        _ => "UNSET",
    };

    /// <summary>MeshtasticChannel.to_json(): enum ints as labels, empty psk as null.</summary>
    public static Dictionary<string, object?> MeshtasticToJson(MeshtasticChannel c) => new()
    {
        ["psk"] = c.Psk == "" ? null : c.Psk,
        ["name"] = c.Name,
        ["uplink_enabled"] = c.UplinkEnabled,
        ["downlink_enabled"] = c.DownlinkEnabled,
        ["position_precision"] = c.PositionPrecision,
        ["lora_region"] = LoraRegionLabel(c.LoraRegion),
        ["lora_hop_limit"] = c.LoraHopLimit,
        ["lora_tx_enabled"] = c.LoraTxEnabled,
        ["lora_tx_power"] = c.LoraTxPower,
        ["lora_sx126x_rx_boosted_gain"] = c.LoraSx126xRxBoostedGain,
        ["modem_preset"] = ModemPresetLabel(c.ModemPreset),
        ["url"] = c.Url,
    };
}
