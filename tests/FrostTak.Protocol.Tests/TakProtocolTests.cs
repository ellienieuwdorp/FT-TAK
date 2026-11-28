using Atakmap.Commoncommo.Protobuf.V1;
using FrostTak.Application.Messaging;
using FrostTak.Domain.Cot;
using FrostTak.Infrastructure.TakProto;
using Google.Protobuf;
using Xunit;
using DomainCotEvent = FrostTak.Domain.Cot.CotEvent;
using ProtoCotEvent = Atakmap.Commoncommo.Protobuf.V1.CotEvent;

namespace FrostTak.Protocol.Tests;

public class TakFramingTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(300)]
    [InlineData(16384)]
    public void Varint_round_trips(ulong value)
    {
        Span<byte> buf = stackalloc byte[10];
        var n = TakFraming.WriteVarint(value, buf);
        Assert.True(TakFraming.TryReadVarint(buf[..n], out var read, out var consumed));
        Assert.Equal(value, read);
        Assert.Equal(n, consumed);
    }

    [Fact]
    public void Frame_then_read_recovers_payload()
    {
        var payload = new byte[] { 1, 2, 3, 42, 200, 255 };
        var frame = TakFraming.FrameStreaming(payload);

        Assert.Equal(TakFraming.Magic, frame[0]);
        Assert.True(TakFraming.TryReadStreamingFrame(frame, out var got, out var consumed, out var corrupt));
        Assert.False(corrupt);
        Assert.Equal(payload, got);
        Assert.Equal(frame.Length, consumed);
    }

    [Fact]
    public void Partial_frame_is_not_yet_readable()
    {
        var frame = TakFraming.FrameStreaming(new byte[] { 9, 9, 9, 9, 9 });
        var partial = frame[..^2]; // missing last 2 payload bytes
        Assert.False(TakFraming.TryReadStreamingFrame(partial, out _, out _, out var corrupt));
        Assert.False(corrupt);
    }

    [Fact]
    public void Non_magic_lead_byte_is_flagged_corrupt()
    {
        Assert.False(TakFraming.TryReadStreamingFrame(new byte[] { 0x01, 0x02 }, out _, out _, out var corrupt));
        Assert.True(corrupt);
    }

    [Fact]
    public void Two_frames_back_to_back_read_in_sequence()
    {
        var a = TakFraming.FrameStreaming(new byte[] { 1 });
        var b = TakFraming.FrameStreaming(new byte[] { 2, 3 });
        var stream = a.Concat(b).ToArray();

        Assert.True(TakFraming.TryReadStreamingFrame(stream, out var first, out var c1, out _));
        Assert.Equal(new byte[] { 1 }, first);
        Assert.True(TakFraming.TryReadStreamingFrame(stream.AsSpan(c1), out var second, out _, out _));
        Assert.Equal(new byte[] { 2, 3 }, second);
    }
}

public class TakNegotiationTests
{
    [Fact]
    public void Version_support_announcement_is_valid_control_cot()
    {
        var xml = TakNegotiation.BuildVersionSupport(DateTimeOffset.UnixEpoch);
        var evt = CotXmlParser.TryParse(xml);
        Assert.NotNull(evt);
        Assert.Equal(TakNegotiation.VersionSupportType, evt!.Type);
        Assert.Contains("TakProtocolSupport version=\"1\"", xml);
    }

    [Fact]
    public void Reads_requested_version_from_takp_q()
    {
        var request =
            "<event version=\"2.0\" uid=\"x\" type=\"t-x-takp-q\" how=\"m-g\" " +
            "time=\"2026-01-01T00:00:00Z\" start=\"2026-01-01T00:00:00Z\" stale=\"2026-01-01T00:01:00Z\">" +
            "<point lat=\"0\" lon=\"0\" hae=\"0\" ce=\"0\" le=\"0\"/>" +
            "<detail><TakControl><TakRequest version=\"1\"/></TakControl></detail></event>";
        var evt = CotXmlParser.TryParse(request)!;
        Assert.Equal(1, TakNegotiation.GetRequestedVersion(evt));
    }

    [Fact]
    public void Non_request_events_have_no_version()
    {
        var evt = CotXmlParser.TryParse(TakNegotiation.BuildVersionSupport(DateTimeOffset.UnixEpoch))!;
        Assert.Null(TakNegotiation.GetRequestedVersion(evt));
    }
}

public class TakProtocolCodecTests
{
    private readonly TakProtocolCodec _codec = new();

    private static DomainCotEvent SampleEvent() => new()
    {
        Uid = "ANDROID-abc",
        Type = "a-f-G-U-C",
        How = "m-g",
        Time = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero),
        Start = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero),
        Stale = new DateTimeOffset(2026, 11, 26, 10, 5, 0, TimeSpan.Zero),
        Point = new CotPoint(51.5, -0.12, 42, 3.5, 9999999),
        Callsign = "RAVEN01",
        TeamName = "Cyan",
        TeamRole = "Team Member",
        DetailXml = "<contact callsign=\"RAVEN01\"/><__group name=\"Cyan\" role=\"Team Member\"/>",
        RawXml = "<event/>",
    };

    [Fact]
    public void Encode_produces_parseable_takmessage()
    {
        var bytes = _codec.EncodeTakMessage(SampleEvent());
        var message = TakMessage.Parser.ParseFrom(bytes);

        Assert.NotNull(message.CotEvent);
        Assert.Equal("ANDROID-abc", message.CotEvent.Uid);
        Assert.Equal("a-f-G-U-C", message.CotEvent.Type);
        Assert.Equal(51.5, message.CotEvent.Lat, 6);
        Assert.Equal((ulong)SampleEvent().Time.ToUnixTimeMilliseconds(), message.CotEvent.SendTime);
    }

    [Fact]
    public void Round_trip_preserves_core_fields()
    {
        var bytes = _codec.EncodeTakMessage(SampleEvent());
        var back = _codec.DecodeTakMessage(bytes);

        Assert.NotNull(back);
        Assert.Equal("ANDROID-abc", back!.Uid);
        Assert.Equal("a-f-G-U-C", back.Type);
        Assert.Equal("m-g", back.How);
        Assert.Equal(51.5, back.Point.Lat, 6);
        Assert.Equal(SampleEvent().Time, back.Time);
        Assert.Equal(Affiliation.Friendly, back.Affiliation);
        // Reconstructed RawXml must be valid and re-parseable by the XML parser.
        var reparsed = CotXmlParser.TryParse(back.RawXml);
        Assert.NotNull(reparsed);
        Assert.Equal("RAVEN01", reparsed!.Callsign);
    }

    [Fact]
    public void Decodes_typed_detail_fields_from_a_native_atak_message()
    {
        // A message an ATAK client would send: typed Contact/Group/Takv, NOT xmlDetail.
        var proto = new ProtoCotEvent
        {
            Uid = "ANDROID-xyz",
            Type = "a-f-G-U-C",
            How = "m-g",
            SendTime = 1_700_000_000_000,
            StartTime = 1_700_000_000_000,
            StaleTime = 1_700_000_300_000,
            Lat = 52.0,
            Lon = 4.3,
            Hae = 10,
            Ce = 5,
            Le = 9999999,
            Detail = new Detail
            {
                Contact = new Contact { Callsign = "FALCON", Endpoint = "*:-1:stcp" },
                Group = new Group { Name = "Blue", Role = "Team Lead" },
                Takv = new Takv { Platform = "ATAK-CIV", Version = "5.2.0", Device = "Pixel", Os = "34" },
            },
        };
        var bytes = new TakMessage { CotEvent = proto }.ToByteArray();

        var back = _codec.DecodeTakMessage(bytes);

        Assert.NotNull(back);
        Assert.Equal("FALCON", back!.Callsign);
        Assert.Equal("Blue", back.TeamName);
        Assert.Equal("ATAK-CIV", back.Platform);
        Assert.Equal("5.2.0", back.TakVersion);
        Assert.True(back.IsPresenceReport);
        // typed fields are rendered back into RawXml for XML fan-out
        Assert.Contains("callsign=\"FALCON\"", back.RawXml);
        Assert.Contains("__group", back.RawXml);
    }

    [Fact]
    public void Decode_returns_null_for_garbage()
    {
        Assert.Null(_codec.DecodeTakMessage(new byte[] { 0xff, 0xff, 0xff, 0x01 }));
    }
}
