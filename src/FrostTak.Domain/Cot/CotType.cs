namespace FrostTak.Domain.Cot;

/// <summary>MIL-STD-2525 affiliation, from the 2nd atom of a CoT type (<c>a-f-…</c>).</summary>
public enum Affiliation
{
    Unknown,
    Friendly,
    Hostile,
    Neutral,
    Pending,
    AssumedFriend,
    Suspect,
    Joker,
    Faker,
    None,
}

/// <summary>
/// Parsing of the dot/dash CoT type grammar. A CoT <c>type</c> is a hierarchy
/// like <c>a-f-G-U-C</c> (atom, friendly, ground, unit, combat) or
/// <c>b-t-f</c> (bits, text, file → GeoChat). Only the structure the server
/// routes on is interpreted here; the rest travels opaque in the detail.
/// </summary>
public static class CotType
{
    /// <summary>A location-bearing object ("atom"): type starts with <c>a-</c>.</summary>
    public static bool IsAtom(string type) => type.StartsWith("a-", StringComparison.Ordinal);

    /// <summary>A GeoChat / text message: type starts with <c>b-t-f</c>.</summary>
    public static bool IsChat(string type) => type.StartsWith("b-t-f", StringComparison.Ordinal);

    /// <summary>An emergency / alert beacon: type starts with <c>b-a-</c>.</summary>
    public static bool IsAlert(string type) => type.StartsWith("b-a-", StringComparison.Ordinal);

    /// <summary>A CasEvac / MEDEVAC 9-line request: type <c>b-r-f-h-c</c>.</summary>
    public static bool IsCasEvac(string type) => type.StartsWith("b-r-f-h-c", StringComparison.Ordinal);

    /// <summary>
    /// Transient control traffic — the keep-alive ping (<c>t-x-c-t</c>) and the
    /// protocol-version negotiation (<c>t-x-takp-…</c>). These are connection
    /// plumbing, never situational-awareness data: they must not be persisted,
    /// counted as markers, or fanned out.
    /// </summary>
    public static bool IsControl(string type) =>
        type.StartsWith("t-x-c-t", StringComparison.Ordinal) ||
        type.StartsWith("t-x-takp", StringComparison.Ordinal);

    /// <summary>A self-position report from an EUD (friendly ground unit).</summary>
    public static bool IsPresence(string type) =>
        type.StartsWith("a-f-G-U", StringComparison.Ordinal) ||
        type.StartsWith("a-f-G-E", StringComparison.Ordinal);

    public static Affiliation AffiliationOf(string type)
    {
        // Atom affiliation is the 2nd dash-delimited token: a-<aff>-…
        if (!IsAtom(type) || type.Length < 3)
        {
            return Affiliation.Unknown;
        }

        return type[2] switch
        {
            'f' => Affiliation.Friendly,
            'h' => Affiliation.Hostile,
            'n' => Affiliation.Neutral,
            'p' => Affiliation.Pending,
            'a' => Affiliation.AssumedFriend,
            's' => Affiliation.Suspect,
            'j' => Affiliation.Joker,
            'k' => Affiliation.Faker,
            'o' => Affiliation.None,
            'u' => Affiliation.Unknown,
            _ => Affiliation.Unknown,
        };
    }
}
