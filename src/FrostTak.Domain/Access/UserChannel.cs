namespace FrostTak.Domain.Access;

/// <summary>
/// A user's subscription to a channel (group) with a direction, the TAK Server
/// "channels" model: <see cref="CanOut"/> lets the user PUBLISH CoT into the
/// channel; <see cref="CanIn"/> lets the user RECEIVE CoT from it. Fan-out
/// delivers an event only where a sender's OUT channel intersects a receiver's
/// IN channel. A user with no explicit subscriptions defaults to the
/// <c>__ANON__</c> channel in both directions, so an unconfigured server still
/// broadcasts everything to everyone.
/// </summary>
public sealed class UserChannel
{
    public string Id { get; set; } = "";

    /// <summary>The subscriber — the cert CN / login username the connection presents.</summary>
    public string Username { get; set; } = "";

    /// <summary>The channel (group) name.</summary>
    public string Channel { get; set; } = "";

    /// <summary>Receive CoT from this channel.</summary>
    public bool CanIn { get; set; } = true;

    /// <summary>Publish CoT into this channel.</summary>
    public bool CanOut { get; set; } = true;

    /// <summary>
    /// Receive side toggled OFF by the user's own device (the ATAK channels UI,
    /// PUT /Marti/api/groups/active). A mute suspends the direction without
    /// revoking the admin-granted membership — flipping the toggle back on
    /// needs no re-grant. Named as a muted (default false) rather than an
    /// active (default true) flag so the additive column self-heal's
    /// NOT NULL DEFAULT false leaves every pre-existing subscription audible.
    /// </summary>
    public bool MutedIn { get; set; }

    /// <summary>Publish side toggled OFF by the user's own device.</summary>
    public bool MutedOut { get; set; }
}
