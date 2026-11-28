namespace FrostTak.Domain.Geofencing;

/// <summary>
/// A user's opt-in to web zone alerts (sound + popup) for one geofence.
/// Absence of a row means no alerts — everyone is opted out by default.
/// </summary>
public sealed class ZoneNotify
{
    public string Username { get; set; } = "";

    public string FenceId { get; set; } = "";
}
