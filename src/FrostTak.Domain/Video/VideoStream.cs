namespace FrostTak.Domain.Video;

/// <summary>
/// A registered video feed (camera / UAS / RTSP source). Surfaced to ATAK via
/// the Marti video connection manager (<c>/Marti/vcm</c>) so it appears in the
/// client's video list, and to the web player. Mirrors the OpenTAKServer
/// <c>video_streams</c> fields that matter for playback.
/// </summary>
public sealed class VideoStream
{
    public string Id { get; set; } = "";

    /// <summary>Display name / alias shown in ATAK and the web list.</summary>
    public string Alias { get; set; } = "";

    /// <summary>Stable UID ATAK keys the feed on.</summary>
    public string Uid { get; set; } = "";

    /// <summary><c>rtsp</c> | <c>rtmp</c> | <c>hls</c> | <c>https</c>.</summary>
    public string Protocol { get; set; } = "rtsp";

    /// <summary>Host/IP of the stream source (no scheme).</summary>
    public string Address { get; set; } = "";

    public int Port { get; set; } = 8554;

    /// <summary>Stream path, e.g. <c>cam1</c> (no leading slash).</summary>
    public string Path { get; set; } = "";

    public int? RoverPort { get; set; }

    public bool RtspReliable { get; set; }

    public int NetworkTimeout { get; set; } = 10000;

    public int BufferTime { get; set; } = -1;

    public bool Active { get; set; } = true;

    /// <summary>
    /// Optional map position of the camera. A positioned, active feed is also
    /// published as a <c>b-i-v</c> CoT marker (web map pin + ATAK map item).
    /// </summary>
    public double? Lat { get; set; }

    public double? Lon { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The full playback URL, assembled from the parts.</summary>
    public string Url => $"{Protocol}://{Address}:{Port}/{Path}";
}
