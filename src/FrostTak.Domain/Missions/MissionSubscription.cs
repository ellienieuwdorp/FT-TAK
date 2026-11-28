namespace FrostTak.Domain.Missions;

/// <summary>A TAK client's subscription to a Data Sync mission.</summary>
public sealed class MissionSubscription
{
    public string Id { get; set; } = "";
    public string MissionName { get; set; } = "";
    public string ClientUid { get; set; } = "";
    public string Username { get; set; } = "";
    public string Role { get; set; } = "MISSION_SUBSCRIBER";
    public DateTimeOffset CreateTime { get; set; }
}
