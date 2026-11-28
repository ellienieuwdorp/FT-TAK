namespace FrostTak.Api.TypedCot;

/// <summary>
/// A CasEvac / MEDEVAC 9-line request projected from a <c>b-r-f-h-c</c> CoT.
/// The 9-line fields live on the CoT's <c>detail/_medevac_</c> element (all as
/// attributes) with an optional nested <c>zMist</c> report; both are kept as
/// string maps so FT-TAK carries whatever ATAK sends without a 40-column schema.
/// </summary>
public sealed record CasEvacReport(
    string Uid,
    string? SenderUid,
    string? Callsign,
    double Lat,
    double Lon,
    DateTimeOffset Timestamp,
    string? Title,
    IReadOnlyDictionary<string, string> Medevac,
    IReadOnlyDictionary<string, string>? Zmist,
    DateTimeOffset ReceivedAt);

/// <summary>An emergency beacon projected from a <c>b-a-*</c> CoT.</summary>
public sealed record AlertRecord(
    string Uid,
    string Type,
    string? Callsign,
    double Lat,
    double Lon,
    bool Active,
    DateTimeOffset Time,
    DateTimeOffset ReceivedAt);
