namespace FrostTak.Application.Admin;

/// <summary>
/// Generic persistence port for the admin-configuration entities (missions,
/// federations, data packages, groups, roles, plugins). Each entity has a
/// string <c>Id</c> key. This keeps the five admin contexts to one store
/// implementation while they are simple CRUD; a context graduates to its own
/// rich port + CQRS handlers when its real behaviour (subscriptions, routing,
/// enforcement) is built.
/// </summary>
public interface IAdminStore<T>
    where T : class
{
    Task<IReadOnlyList<T>> ListAsync(CancellationToken ct);

    Task<T?> GetAsync(string id, CancellationToken ct);

    Task AddAsync(T entity, CancellationToken ct);

    /// <summary>
    /// Atomically insert an entity, returning <c>false</c> when its string
    /// <c>Id</c> already exists instead of throwing. Used as a durable claim
    /// for idempotent inbound reports (duplicate mesh packets must not bridge
    /// twice). Other database failures still propagate.
    /// </summary>
    Task<bool> TryAddAsync(T entity, CancellationToken ct);

    Task UpdateAsync(T entity, CancellationToken ct);

    Task<bool> DeleteAsync(string id, CancellationToken ct);
}
