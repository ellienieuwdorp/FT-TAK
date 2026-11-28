using FrostTak.Domain.Cot;

namespace FrostTak.Domain.Presence;

/// <summary>
/// An End User Device — a connected TAK client's identity and last-known
/// presence. Built up from the self-position CoT reports (<c>a-f-G-U-*</c>) a
/// client emits, keyed by its stable <see cref="Uid"/>.
/// </summary>
public sealed record Eud
{
    public required string Uid { get; init; }
    public string? Callsign { get; init; }
    public string? TeamName { get; init; }
    public string? TeamRole { get; init; }
    public string? Platform { get; init; }
    public string? TakVersion { get; init; }
    public string? Device { get; init; }
    public string? Os { get; init; }
    public CotPoint LastPoint { get; init; } = CotPoint.Unknown;
    public required DateTimeOffset LastSeen { get; init; }

    /// <summary>Fold a fresh self-position report into the device's presence.</summary>
    public Eud WithReport(CotEvent evt) => this with
    {
        Callsign = evt.Callsign ?? Callsign,
        TeamName = evt.TeamName ?? TeamName,
        TeamRole = evt.TeamRole ?? TeamRole,
        Platform = evt.Platform ?? Platform,
        TakVersion = evt.TakVersion ?? TakVersion,
        Device = evt.Device ?? Device,
        Os = evt.Os ?? Os,
        LastPoint = evt.Point.IsValid ? evt.Point : LastPoint,
        LastSeen = evt.Time,
    };

    public static Eud FromReport(CotEvent evt) => new Eud
    {
        Uid = evt.Uid,
        LastSeen = evt.Time,
    }.WithReport(evt);
}
