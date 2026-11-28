namespace FrostTak.Domain.Comms;

/// <summary>
/// A shared operator note — the comms panel's Notes channel. One flat, shared
/// board every web operator sees; notes are editable by their author (or an
/// administrator) and persist across sessions.
/// </summary>
public sealed class Note
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public string Author { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}
