namespace FrostTak.Domain.Cot;

/// <summary>
/// A Cursor-on-Target event — the atomic unit of situational awareness every
/// TAK client speaks. This is the core aggregate of the messaging context:
/// identity (<see cref="Uid"/>), classification (<see cref="Type"/>), validity
/// window (<see cref="Time"/>/<see cref="Start"/>/<see cref="Stale"/>), a
/// <see cref="CotPoint"/>, and an opaque detail payload. <see cref="RawXml"/>
/// is retained verbatim so the event can be re-emitted to other clients with
/// byte-for-byte wire fidelity.
/// </summary>
public sealed record CotEvent
{
    public required string Uid { get; init; }
    public required string Type { get; init; }
    public string? How { get; init; }

    public required DateTimeOffset Time { get; init; }
    public required DateTimeOffset Start { get; init; }
    public required DateTimeOffset Stale { get; init; }

    public required CotPoint Point { get; init; }

    /// <summary>Callsign from <c>detail/contact/@callsign</c>, when present.</summary>
    public string? Callsign { get; init; }

    /// <summary>The OUT channels this event was published into (ingest metadata, not CoT XML).</summary>
    public IReadOnlyCollection<string>? Channels { get; init; }

    /// <summary>Team colour from <c>detail/__group/@name</c> (e.g. "Cyan").</summary>
    public string? TeamName { get; init; }

    /// <summary>Team role from <c>detail/__group/@role</c> (e.g. "Team Member").</summary>
    public string? TeamRole { get; init; }

    /// <summary>Client platform from <c>detail/takv/@platform</c> (e.g. "ATAK-CIV").</summary>
    public string? Platform { get; init; }

    /// <summary>Client version from <c>detail/takv/@version</c>.</summary>
    public string? TakVersion { get; init; }

    /// <summary>Device model from <c>detail/takv/@device</c> (e.g. "SAMSUNG SM-G991B").</summary>
    public string? Device { get; init; }

    /// <summary>OS string from <c>detail/takv/@os</c> (Android API level, or an OS name).</summary>
    public string? Os { get; init; }

    /// <summary>Inner XML of <c>&lt;detail&gt;</c>, retained for downstream parsing.</summary>
    public string? DetailXml { get; init; }

    /// <summary>The full <c>&lt;event&gt;</c> element exactly as received.</summary>
    public required string RawXml { get; init; }

    public Affiliation Affiliation => CotType.AffiliationOf(Type);

    public bool IsStaleAt(DateTimeOffset now) => now > Stale;

    /// <summary>A self-position report that should update EUD presence.</summary>
    public bool IsPresenceReport => CotType.IsPresence(Type) && Callsign is not null;
}
