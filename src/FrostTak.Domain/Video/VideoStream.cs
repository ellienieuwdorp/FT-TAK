using System.Text.RegularExpressions;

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
    public string Url => $"{Protocol}://{HostOf(Address)}:{Port}/{Path}";

    // "scheme://host[:port][/path]" — mirrors the frontend parseFeedUrl.
    private static readonly Regex SchemeUrl = new(
        @"^\s*([a-z][a-z0-9+.-]*):\/\/([^/\s:?#]+)(?::(\d+))?(\/?\S*)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The bare host of an address, tolerating a scheme-prefixed value
    /// ("rtsp://host" → "host") so a legacy dirty <see cref="Address"/> can
    /// never double the scheme when a URL is composed. This is a READ guard;
    /// writers should store a bare host via <see cref="NormalizeAddress"/>.
    /// </summary>
    public static string HostOf(string address)
    {
        if (string.IsNullOrEmpty(address) || !address.Contains("://", StringComparison.Ordinal))
        {
            return address;
        }

        var m = SchemeUrl.Match(address);
        return m.Success ? m.Groups[2].Value : address;
    }

    /// <summary>
    /// Normalize a feed's address fields so the stored <see cref="Address"/> is
    /// always a bare host. When a whole URL is supplied in the address box
    /// ("rtsp://host:1935/app/stream"), its scheme/host/port/path are split out
    /// (mirroring the frontend parseFeedUrl); an embedded port/path overrides
    /// the passed values, but a scheme-only address ("rtsp://host") keeps the
    /// separately entered <paramref name="port"/>/<paramref name="path"/> — so
    /// the common "scheme pasted into host, port/path typed in their own boxes"
    /// case is preserved, not clobbered with a scheme default. A plain host is
    /// returned unchanged.
    /// </summary>
    public static (string Address, string Protocol, int Port, string Path) NormalizeAddress(
        string address, string protocol, int port, string path)
    {
        if (string.IsNullOrWhiteSpace(address) || !address.Contains("://", StringComparison.Ordinal))
        {
            return (address, protocol, port, path);
        }

        var m = SchemeUrl.Match(address);
        if (!m.Success)
        {
            return (address, protocol, port, path);
        }

        var scheme = m.Groups[1].Value.ToLowerInvariant();
        var host = m.Groups[2].Value;
        var urlPath = m.Groups[4].Value.TrimStart('/');
        var resolvedProtocol =
            Regex.IsMatch(urlPath, @"\.m3u8(\?|$)", RegexOptions.IgnoreCase) ? "hls"
            : scheme.StartsWith("rtsp", StringComparison.Ordinal) ? "rtsp"
            : scheme.StartsWith("rtmp", StringComparison.Ordinal) ? "rtmp"
            : scheme == "https" ? "https"
            : protocol;
        var resolvedPort = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : port;
        var resolvedPath = urlPath.Length > 0 ? urlPath : path;
        return (host, resolvedProtocol, resolvedPort, resolvedPath);
    }
}
