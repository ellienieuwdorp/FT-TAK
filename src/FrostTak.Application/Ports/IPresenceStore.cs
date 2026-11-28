using FrostTak.Domain.Cot;
using FrostTak.Domain.Presence;

namespace FrostTak.Application.Ports;

/// <summary>Current EUD presence, folded from self-position CoT reports.</summary>
public interface IPresenceStore
{
    Task<Eud> UpsertFromReportAsync(CotEvent report, CancellationToken ct);

    /// <summary>Remove an EUD from the roster. Returns true if a row was deleted.</summary>
    Task<bool> DeleteAsync(string uid, CancellationToken ct);

    Task<IReadOnlyList<Eud>> GetOnlineAsync(DateTimeOffset since, CancellationToken ct);
}
