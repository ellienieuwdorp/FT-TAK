namespace FrostTak.Domain.Access;

/// <summary>
/// One device's (EUD uid, or the "web"/"device:default" pseudo-devices)
/// mute overlay on a channel the owning USER holds a grant in. Grants
/// (UserChannel/GroupChannel) stay per-user; this row only suspends a
/// direction FOR THIS DEVICE. Rows exist only while a flag is true —
/// no row means the device is tuned into everything the user holds.
/// Flags are muted-not-active (default false) so the additive column
/// self-heal keeps subscriptions audible, same invariant as UserChannel.
/// </summary>
public sealed class DeviceChannelMute
{
    public const string WebDevice = "web";
    public const string DefaultDevice = "device:default";

    public static string Normalize(string? deviceUid) =>
        string.IsNullOrWhiteSpace(deviceUid) ? DefaultDevice : deviceUid.Trim();

    public string Id { get; set; } = "";        // Guid.NewGuid().ToString("N")
    public string Username { get; set; } = "";  // the VERIFIED owner identity
    public string DeviceUid { get; set; } = ""; // EUD uid | "web" | "device:default"
    public string Channel { get; set; } = "";   // includes "__ANON__"
    public bool MutedIn { get; set; }           // receive suspended (domain IN)
    public bool MutedOut { get; set; }          // publish suspended (domain OUT)
}
