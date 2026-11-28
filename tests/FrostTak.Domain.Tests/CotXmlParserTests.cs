using FrostTak.Domain.Cot;
using Xunit;

namespace FrostTak.Domain.Tests;

public class CotXmlParserTests
{
    // A representative ATAK self-position report.
    private const string AtakPresence =
        """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <event version="2.0" uid="ANDROID-abc123" type="a-f-G-U-C" how="m-g"
               time="2026-11-26T10:00:00.000Z" start="2026-11-26T10:00:00.000Z" stale="2026-11-26T10:05:00.000Z">
          <point lat="51.5" lon="-0.12" hae="42.0" ce="3.5" le="9999999.0"/>
          <detail>
            <contact callsign="RAVEN01" endpoint="*:-1:stcp"/>
            <__group name="Cyan" role="Team Lead"/>
            <takv device="Pixel 7" platform="ATAK-CIV" os="34" version="5.1.0"/>
          </detail>
        </event>
        """;

    [Fact]
    public void Parses_core_fields()
    {
        var evt = CotXmlParser.TryParse(AtakPresence);

        Assert.NotNull(evt);
        Assert.Equal("ANDROID-abc123", evt!.Uid);
        Assert.Equal("a-f-G-U-C", evt.Type);
        Assert.Equal("m-g", evt.How);
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero), evt.Time);
        Assert.Equal(new DateTimeOffset(2026, 11, 26, 10, 5, 0, TimeSpan.Zero), evt.Stale);
    }

    [Fact]
    public void Parses_point()
    {
        var evt = CotXmlParser.TryParse(AtakPresence)!;

        Assert.Equal(51.5, evt.Point.Lat, 6);
        Assert.Equal(-0.12, evt.Point.Lon, 6);
        Assert.Equal(42.0, evt.Point.Hae, 6);
        Assert.True(evt.Point.IsValid);
        Assert.True(evt.Point.HasAltitude);
    }

    [Fact]
    public void Parses_contact_and_group_from_detail()
    {
        var evt = CotXmlParser.TryParse(AtakPresence)!;

        Assert.Equal("RAVEN01", evt.Callsign);
        Assert.Equal("Cyan", evt.TeamName);
        Assert.Equal("Team Lead", evt.TeamRole);
        Assert.Equal("ATAK-CIV", evt.Platform);
        Assert.Equal("5.1.0", evt.TakVersion);
        Assert.Contains("takv", evt.DetailXml);
    }

    [Fact]
    public void Friendly_atom_is_classified_and_is_presence()
    {
        var evt = CotXmlParser.TryParse(AtakPresence)!;

        Assert.Equal(Affiliation.Friendly, evt.Affiliation);
        Assert.True(evt.IsPresenceReport);
    }

    [Fact]
    public void Retains_raw_xml_for_fan_out()
    {
        var evt = CotXmlParser.TryParse(AtakPresence)!;
        Assert.Equal(AtakPresence, evt.RawXml);
    }

    [Theory]
    [InlineData("not xml at all")]
    [InlineData("<notanevent uid=\"x\" type=\"y\"/>")]
    [InlineData("<event how=\"m-g\"/>")] // missing uid + type
    [InlineData("")]
    public void Rejects_invalid_input(string input)
    {
        Assert.Null(CotXmlParser.TryParse(input));
    }

    [Fact]
    public void Hostile_and_chat_types_classify()
    {
        Assert.Equal(Affiliation.Hostile, CotType.AffiliationOf("a-h-G"));
        Assert.True(CotType.IsChat("b-t-f"));
        Assert.True(CotType.IsAlert("b-a-o-tbl"));
        Assert.False(CotType.IsAtom("b-t-f"));
    }
}
