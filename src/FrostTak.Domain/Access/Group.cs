namespace FrostTak.Domain.Access;

/// <summary>
/// An access group / channel. Membership gates CoT routing and the visibility
/// of RBAC data packages and missions. <see cref="Id"/> equals <see cref="Name"/>.
/// </summary>
public sealed class Group
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }

    /// <summary><c>channel</c> (team colour / named channel) or <c>system</c>.</summary>
    public string Type { get; set; } = "channel";

    /// <summary>OTS-visible integer id; 0 = unassigned (backfilled lazily).</summary>
    public int IntId { get; set; }

    /// <summary>OTS group bit position (__ANON__ is 2, next free is max+1).</summary>
    public int Bitpos { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public string? DistinguishedName { get; set; }
}
