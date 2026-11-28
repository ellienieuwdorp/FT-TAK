using FrostTak.Domain.Cot;
using FrostTak.Domain.Presence;
using Xunit;

namespace FrostTak.Domain.Tests;

public class EudTests
{
    private static CotEvent Report(string callsign, double lat, double lon, DateTimeOffset time) => new()
    {
        Uid = "ANDROID-1",
        Type = "a-f-G-U-C",
        Time = time,
        Start = time,
        Stale = time.AddMinutes(5),
        Point = new CotPoint(lat, lon, 10, 5, CotPoint.NoValue),
        Callsign = callsign,
        TeamName = "Cyan",
        TeamRole = "Team Member",
        RawXml = "<event/>",
    };

    [Fact]
    public void FromReport_seeds_identity_and_presence()
    {
        var t = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
        var eud = Eud.FromReport(Report("RAVEN01", 51.5, -0.12, t));

        Assert.Equal("ANDROID-1", eud.Uid);
        Assert.Equal("RAVEN01", eud.Callsign);
        Assert.Equal("Cyan", eud.TeamName);
        Assert.Equal(51.5, eud.LastPoint.Lat, 6);
        Assert.Equal(t, eud.LastSeen);
    }

    [Fact]
    public void WithReport_advances_position_and_last_seen()
    {
        var t0 = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
        var t1 = t0.AddMinutes(1);

        var eud = Eud.FromReport(Report("RAVEN01", 51.5, -0.12, t0))
                     .WithReport(Report("RAVEN01", 52.0, -0.10, t1));

        Assert.Equal(52.0, eud.LastPoint.Lat, 6);
        Assert.Equal(t1, eud.LastSeen);
    }

    [Fact]
    public void WithReport_keeps_last_known_identity_when_fields_absent()
    {
        var t0 = new DateTimeOffset(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
        var seeded = Eud.FromReport(Report("RAVEN01", 51.5, -0.12, t0));

        var sparse = seeded.WithReport(new CotEvent
        {
            Uid = "ANDROID-1",
            Type = "a-f-G-U-C",
            Time = t0.AddMinutes(2),
            Start = t0,
            Stale = t0.AddMinutes(7),
            Point = new CotPoint(53.0, 0.0, 10, 5, CotPoint.NoValue),
            Callsign = null,
            RawXml = "<event/>",
        });

        Assert.Equal("RAVEN01", sparse.Callsign); // retained
        Assert.Equal(53.0, sparse.LastPoint.Lat, 6); // advanced
    }
}
