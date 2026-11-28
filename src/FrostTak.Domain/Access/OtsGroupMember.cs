namespace FrostTak.Domain.Access;

/// <summary>
/// An OTS-compatible group membership row: one row per (user, group, direction).
/// Direction is <c>IN</c> (publish into the group) or <c>OUT</c> (receive from
/// it); a fully subscribed user has both rows. <see cref="Id"/> is
/// <c>{username}|{groupName}|{direction}</c>.
/// </summary>
public sealed class OtsGroupMember
{
    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string Direction { get; set; } = "";
    public bool Active { get; set; } = true;
}
