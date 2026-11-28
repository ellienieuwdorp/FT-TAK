namespace FrostTak.Domain.Access;

/// <summary>An RBAC role (e.g. administrator, operator, viewer). <see cref="Id"/> equals <see cref="Name"/>.</summary>
public sealed class Role
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
}
