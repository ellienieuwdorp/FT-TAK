using Microsoft.EntityFrameworkCore;
using FrostTak.Application.Admin;

namespace FrostTak.Infrastructure.Persistence;

/// <summary>
/// EF Core implementation of <see cref="IAdminStore{T}"/> over the shared
/// <see cref="TakDbContext"/>. Works for any entity whose key is a string
/// <c>Id</c> registered on the context.
/// </summary>
public sealed class EfAdminStore<T>(IDbContextFactory<TakDbContext> factory) : IAdminStore<T>
    where T : class
{
    public async Task<IReadOnlyList<T>> ListAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<T>().AsNoTracking().ToListAsync(ct);
    }

    public async Task<T?> GetAsync(string id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Set<T>().FindAsync([id], ct);
    }

    public async Task AddAsync(T entity, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Add(entity);
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(T entity, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Update(entity);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var entity = await db.Set<T>().FindAsync([id], ct);
        if (entity is null)
        {
            return false;
        }

        db.Remove(entity);
        await db.SaveChangesAsync(ct);
        return true;
    }
}
