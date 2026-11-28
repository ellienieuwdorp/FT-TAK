namespace FrostTak.Domain.Profiles;

/// <summary>
/// One preference entry pushed to EUDs as part of a device profile — applied at
/// certificate enrollment and/or on every connection (mirrors OpenTAKServer's
/// <c>device_profiles</c>). The entry lands in the profile's
/// <c>preference.pref</c> as <c>&lt;entry key="…" class="…"&gt;value&lt;/entry&gt;</c>.
/// </summary>
public sealed class DeviceProfile
{
    public string Id { get; set; } = "";

    public string PreferenceKey { get; set; } = "";

    public string PreferenceValue { get; set; } = "";

    /// <summary>Java class of the value, e.g. <c>class java.lang.String</c> / <c>class java.lang.Boolean</c>.</summary>
    public string ValueClass { get; set; } = "class java.lang.String";

    /// <summary>Apply during certificate enrollment.</summary>
    public bool Enrollment { get; set; } = true;

    /// <summary>Apply on every streaming connection.</summary>
    public bool Connection { get; set; }

    public bool Active { get; set; } = true;

    /// <summary>Restrict to one device UID; null applies to every EUD.</summary>
    public string? EudUid { get; set; }

    /// <summary>Apply to every caller regardless of group membership.</summary>
    public bool AssignAll { get; set; } = true;

    /// <summary>
    /// Channel/group names this profile targets when <see cref="AssignAll"/> is
    /// off — the caller must be a member of at least one.
    /// </summary>
    public List<string> Groups { get; set; } = [];

    /// <summary>
    /// Conflict precedence when several profiles set the same preference key:
    /// 0–1000, 0 wins, default 500. Ties break toward the more specific
    /// assignment (device &gt; group &gt; all), then the newer publish.
    /// </summary>
    public int Priority { get; set; } = 500;

    public DateTimeOffset PublishTime { get; set; }
}
