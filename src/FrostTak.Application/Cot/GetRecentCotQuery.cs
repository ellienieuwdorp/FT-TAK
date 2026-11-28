using FrostTak.Application.Cqrs;
using FrostTak.Application.Ports;
using FrostTak.Domain.Cot;

namespace FrostTak.Application.Cot;

/// <summary>Read side: the most recent CoT events, for the live map's initial load.</summary>
public sealed record GetRecentCotQuery(int Limit = 200) : IQuery<IReadOnlyList<CotEvent>>;

public sealed class GetRecentCotQueryHandler(ICotStore store)
    : IQueryHandler<GetRecentCotQuery, IReadOnlyList<CotEvent>>
{
    public Task<IReadOnlyList<CotEvent>> HandleAsync(GetRecentCotQuery query, CancellationToken ct) =>
        store.GetRecentAsync(Math.Clamp(query.Limit, 1, 1000), ct);
}
