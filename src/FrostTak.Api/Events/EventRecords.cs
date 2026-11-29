namespace FrostTak.Api.Events;

/// <summary>
/// A notable server-side occurrence surfaced in the operator's COT EVENTS feed:
/// geofence crossings, object deletions, mission lifecycle, emergency beacons.
/// Distinct from raw CoT (every position report) — these are the events an
/// operator wants called out. JSON-file backed, pushed live over SignalR.
/// </summary>
public sealed record CotEventRecord(
    string Id,
    string Kind,          // geofence-enter | geofence-exit | delete | mission | alert
    string Severity,      // info | warn | critical
    string Title,
    string? Detail,
    string? Uid,          // the subject object/device uid, when applicable
    double? Lat,
    double? Lon,
    DateTimeOffset At,
    string? CotType = null); // the subject's CoT type, when known — lets the feed draw its real icon

/// <summary>
/// An administrative/system action for the AUDIT feed: who did what. Recorded at
/// the mutating endpoints (user/plugin/mission/channel/cert/settings changes).
/// </summary>
public sealed record AuditRecord(
    string Id,
    string Actor,         // username, or "system"/"plugin:…"
    string Action,        // e.g. user.create, plugin.toggle, mission.delete
    string Target,        // the thing acted on
    string? Detail,
    DateTimeOffset At,
    string? Ip = null,     // source address (XFF-resolved for web, socket for TAK)
    string? Client = null); // acting client: "web", device uid/callsign, "tak-client"
