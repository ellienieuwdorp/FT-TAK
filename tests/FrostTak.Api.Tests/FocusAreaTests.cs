using FrostTak.Application.Cot;
using FrostTak.Domain.Cot;
using FrostTak.Plugins.BuiltIn;

namespace FrostTak.Api.Tests;

/// <summary>
/// The focus-area gate's two halves: the shared egress predicate
/// (<see cref="FocusAreaState.ShouldDeliver"/>, consulted by the TAK fan-out,
/// the web SignalR broadcaster and the recent-CoT backfill) and the ingest
/// source-eligibility rule (<see cref="FocusAreaPlugin.IsFilterableSource"/>).
/// </summary>
public class FocusAreaTests
{
    // One bbox around Southampton; inside = 50.9, -1.4 · outside = 52.0, 5.0.
    private static FocusAreaState LiveState(bool applyToEuds = false)
    {
        var state = new FocusAreaState();
        state.Update([FocusArea.Bbox(50.5, -2.0, 51.2, 0.5)], applyToEuds);
        return state;
    }

    private static CotEvent Evt(string type, double lat, double lon)
    {
        var now = DateTimeOffset.UtcNow;
        return new CotEvent
        {
            Uid = "test-uid",
            Type = type,
            Time = now,
            Start = now,
            Stale = now.AddMinutes(5),
            Point = new CotPoint(lat, lon, 0, 10, 10),
            Callsign = "TEST",
            RawXml = "<event/>",
        };
    }

    [Fact]
    public void Gate_off_delivers_everything()
    {
        var state = new FocusAreaState();
        Assert.True(state.ShouldDeliver(Evt("a-f-A", 52.0, 5.0)));
    }

    [Fact]
    public void Positioned_track_outside_area_is_dropped()
    {
        Assert.False(LiveState().ShouldDeliver(Evt("a-f-A", 52.0, 5.0)));
        Assert.False(LiveState().ShouldDeliver(Evt("b-m-p-s-m", 52.0, 5.0)));
    }

    [Fact]
    public void Positioned_track_inside_area_is_delivered()
    {
        Assert.True(LiveState().ShouldDeliver(Evt("a-f-A", 50.9, -1.4)));
    }

    [Fact]
    public void Chat_control_and_positionless_are_exempt()
    {
        var state = LiveState(applyToEuds: true);
        Assert.True(state.ShouldDeliver(Evt("b-t-f", 52.0, 5.0)));
        Assert.True(state.ShouldDeliver(Evt("t-x-c-t", 52.0, 5.0)));
        Assert.True(state.ShouldDeliver(Evt("a-f-A", 0, 0)));
        Assert.True(state.ShouldDeliver(Evt("a-f-A", 99, 999)));
    }

    [Fact]
    public void Emergencies_are_always_delivered()
    {
        // Alert beacons (911, geofence breach) and CasEvac 9-lines must stay
        // visible outside the area, even with the EUD option on.
        var state = LiveState(applyToEuds: true);
        Assert.True(state.ShouldDeliver(Evt("b-a-o-tbl", 52.0, 5.0)));
        Assert.True(state.ShouldDeliver(Evt("b-a-g", 52.0, 5.0)));
        Assert.True(state.ShouldDeliver(Evt("b-r-f-h-c", 52.0, 5.0)));
    }

    [Fact]
    public void Presence_is_exempt_until_applyToEuds()
    {
        var pli = Evt("a-f-G-U-C", 52.0, 5.0);
        Assert.True(LiveState(applyToEuds: false).ShouldDeliver(pli));
        Assert.False(LiveState(applyToEuds: true).ShouldDeliver(pli));
    }

    [Fact]
    public void Disable_lifts_gate_and_euds_mode()
    {
        var state = LiveState(applyToEuds: true);
        state.Disable();
        Assert.True(state.ShouldDeliver(Evt("a-f-G-U-C", 52.0, 5.0)));
        Assert.False(state.ApplyToEuds);
    }

    [Theory]
    // pluginSourcesOnly on: plugin feeds always filterable, EUD streams only
    // with applyToEuds, web/HTTP sources never.
    [InlineData("plugin:ais", true, false, true)]
    [InlineData("tcp:1.2.3.4:abc", true, false, false)]
    [InlineData("tls:1.2.3.4:abc", true, false, false)]
    [InlineData("tcp:1.2.3.4:abc", true, true, true)]
    [InlineData("tls:1.2.3.4:abc", true, true, true)]
    [InlineData("web:resend", true, true, false)]
    [InlineData("http:inject", true, true, false)]
    // pluginSourcesOnly off: everything is filterable.
    [InlineData("web:resend", false, false, true)]
    [InlineData("tcp:1.2.3.4:abc", false, false, true)]
    public void Ingest_source_eligibility(string sourceId, bool pluginOnly, bool applyToEuds, bool filterable)
    {
        Assert.Equal(filterable, FocusAreaPlugin.IsFilterableSource(sourceId, pluginOnly, applyToEuds));
    }

    [Fact]
    public void Area_lines_with_name_labels_parse()
    {
        var areas = FocusAreaPlugin.ParseAreaLines(
            "bbox: 50.5, -2.0, 51.2, 0.5 # Harbour approach\ncircle: 50.9, -1.4, 75 # Patrol ring", out var error);

        Assert.Null(error);
        Assert.Equal(2, areas.Count);
        Assert.True(areas[0].Contains(50.9, -1.4));
        Assert.True(areas[1].Contains(50.9, -1.4));
    }

    [Fact]
    public void Unnamed_lines_and_full_line_comments_still_parse()
    {
        var areas = FocusAreaPlugin.ParseAreaLines(
            "# whole-line comment stays a comment\nbbox: 50.5, -2.0, 51.2, 0.5\n\ncircle: 50.9, -1.4, 75", out var error);

        Assert.Null(error);
        Assert.Equal(2, areas.Count);
    }

    [Fact]
    public void Unparseable_line_reports_error_but_keeps_valid_areas()
    {
        var areas = FocusAreaPlugin.ParseAreaLines(
            "bbox: 50.5, -2.0, 51.2, 0.5 # Harbour\nbbox: not, numbers, at, all # Broken", out var error);

        Assert.Single(areas);
        Assert.Contains("Unparseable", error);
    }
}
