namespace FrostTak.Domain.Access;

/// <summary>
/// A named group (team) of users. Groups subscribe to channels with an IN/OUT
/// direction; every member inherits those subscriptions, so an operator assigns
/// a whole team to a channel at once instead of user by user. A user's effective
/// channel sets are the union of their direct subscriptions and the
/// subscriptions of every group they belong to.
/// </summary>
public sealed class UserGroup
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
}

/// <summary>Membership of a <see cref="UserGroup"/> — one row per (group, user).</summary>
public sealed class GroupMember
{
    public string Id { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string Username { get; set; } = "";
}

/// <summary>A group's subscription to a channel (inherited by all its members).</summary>
public sealed class GroupChannel
{
    public string Id { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string Channel { get; set; } = "";
    public bool CanIn { get; set; } = true;
    public bool CanOut { get; set; } = true;
}
