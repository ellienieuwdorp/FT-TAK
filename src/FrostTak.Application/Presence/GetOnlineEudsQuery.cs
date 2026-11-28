using FrostTak.Application.Abstractions;
using FrostTak.Application.Cqrs;
using FrostTak.Application.Ports;
using FrostTak.Domain.Presence;

namespace FrostTak.Application.Presence;

/// <summary>Read side: EUDs seen within <paramref name="Window"/> (default 5 min).</summary>
public sealed record GetOnlineEudsQuery(TimeSpan? Window = null) : IQuery<IReadOnlyList<Eud>>;

public sealed class GetOnlineEudsQueryHandler(IPresenceStore presence, ISystemClock clock)
    : IQueryHandler<GetOnlineEudsQuery, IReadOnlyList<Eud>>
{
    public Task<IReadOnlyList<Eud>> HandleAsync(GetOnlineEudsQuery query, CancellationToken ct)
    {
        var window = query.Window ?? TimeSpan.FromMinutes(5);
        return presence.GetOnlineAsync(clock.UtcNow - window, ct);
    }
}
