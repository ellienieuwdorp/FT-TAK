using FrostTak.Domain.Video;
using Xunit;

namespace FrostTak.Domain.Tests;

public class VideoStreamTests
{
    [Fact]
    public void NormalizeAddress_splits_a_full_url_pasted_into_the_address_box()
    {
        var (address, protocol, port, path) =
            VideoStream.NormalizeAddress("rtsp://cam.paste.lan:1935/app/stream1", "rtsp", 8554, "");

        Assert.Equal("cam.paste.lan", address);
        Assert.Equal("rtsp", protocol);
        Assert.Equal(1935, port);
        Assert.Equal("app/stream1", path);
    }

    [Fact]
    public void NormalizeAddress_strips_scheme_but_keeps_port_and_path_typed_separately()
    {
        // The exact live Wowza defect: scheme glued to host in the address box,
        // port (1935) and path entered in their own fields — those must survive.
        var (address, protocol, port, path) = VideoStream.NormalizeAddress(
            "rtsp://9627b0bf2a7b.entrypoint.cloud.wowza.com", "rtsp", 1935, "app-p5260J38/66abe4b9_stream1");

        Assert.Equal("9627b0bf2a7b.entrypoint.cloud.wowza.com", address);
        Assert.Equal(1935, port);
        Assert.Equal("app-p5260J38/66abe4b9_stream1", path);
    }

    [Fact]
    public void NormalizeAddress_leaves_a_bare_host_untouched()
    {
        var (address, protocol, port, path) =
            VideoStream.NormalizeAddress("192.168.1.50", "rtsp", 8554, "stream1");

        Assert.Equal("192.168.1.50", address);
        Assert.Equal("rtsp", protocol);
        Assert.Equal(8554, port);
        Assert.Equal("stream1", path);
    }

    [Fact]
    public void NormalizeAddress_maps_an_m3u8_url_to_hls()
    {
        var (address, protocol, port, path) =
            VideoStream.NormalizeAddress("https://cdn.lan/live/index.m3u8", "https", 443, "");

        Assert.Equal("cdn.lan", address);
        Assert.Equal("hls", protocol);
        Assert.Equal("live/index.m3u8", path);
    }

    [Fact]
    public void Url_never_doubles_the_scheme_even_for_a_legacy_dirty_address()
    {
        // Belt-and-suspenders: a row already persisted with a scheme in Address
        // must not emit "rtsp://rtsp://…" from the computed Url getter.
        var dirty = new VideoStream
        {
            Protocol = "rtsp",
            Address = "rtsp://9627b0bf2a7b.entrypoint.cloud.wowza.com",
            Port = 1935,
            Path = "app-p5260J38/66abe4b9_stream1",
        };

        Assert.Equal(
            "rtsp://9627b0bf2a7b.entrypoint.cloud.wowza.com:1935/app-p5260J38/66abe4b9_stream1",
            dirty.Url);
        Assert.Equal("9627b0bf2a7b.entrypoint.cloud.wowza.com", VideoStream.HostOf(dirty.Address));
    }
}
