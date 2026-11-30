using FrostTak.Api;
using FrostTak.Api.Import;

namespace FrostTak.Api.Tests;

/// <summary>
/// The pure logic behind the offline-map composer: the content label that
/// summarises which layers made it into a build's combined package, and the
/// GroundOverlay doc.kml an image-overlay ingredient contributes (gx:LatLonQuad
/// corner ordering, rotated box, opacity→colour-alpha).
/// </summary>
public class OfflineComposerTests
{
    private static OfflineMapIngredient Done(string type, Action<OfflineMapIngredient>? set = null)
    {
        var ing = new OfflineMapIngredient { Type = type, Status = "done" };
        set?.Invoke(ing);
        return ing;
    }

    [Fact]
    public void ContentLabel_lists_every_finished_layer()
    {
        var job = new OfflineMapJob
        {
            Ingredients =
            [
                Done("tiles", i => { i.MinZoom = 10; i.MaxZoom = 14; }),
                Done("dted", i => i.Level = 2),
                Done("buildings"),
                Done("overlay"),
                Done("overlay"),
            ],
        };

        Assert.Equal("Tiles z10–14 · DTED2 · Buildings · 2 overlays",
            OfflineMapService.ComputeContentLabel(job));
    }

    [Fact]
    public void ContentLabel_omits_failed_layers()
    {
        var job = new OfflineMapJob
        {
            Ingredients =
            [
                Done("tiles", i => { i.MinZoom = 10; i.MaxZoom = 14; }),
                new OfflineMapIngredient { Type = "dted", Level = 2, Status = "failed", Error = "ocean" },
                Done("overlay"),
            ],
        };

        // One overlay → singular, and the failed DTED layer is not advertised.
        Assert.Equal("Tiles z10–14 · 1 overlay", OfflineMapService.ComputeContentLabel(job));
    }

    [Fact]
    public void ContentLabel_falls_back_to_the_legacy_single_source()
    {
        // A map created before layered builds: no ingredients, legacy fields set.
        var job = new OfflineMapJob
        {
            Source = "osm", SourceLabel = "OSM", MinZoom = 8, MaxZoom = 12, Status = "done",
        };

        Assert.Equal("Tiles z8–12", OfflineMapService.ComputeContentLabel(job));
    }

    [Fact]
    public void ContentLabel_is_empty_when_nothing_finished()
    {
        var job = new OfflineMapJob
        {
            Ingredients = [new OfflineMapIngredient { Type = "tiles", Status = "failed" }],
        };

        Assert.Equal("Empty", OfflineMapService.ComputeContentLabel(job));
    }

    [Fact]
    public void OverlayKml_box_carries_bounds_rotation_and_opacity_alpha()
    {
        var ov = new ImageOverlay
        {
            Name = "AO GRG", North = 52.5, South = 52.0, East = 4.9, West = 4.0,
            RotationDeg = 12, OpacityPct = 100,
        };

        var doc = OfflineMapService.OverlayKmlDoc(ov, "files/grg.png");

        Assert.Contains("<north>52.5</north>", doc);
        Assert.Contains("<south>52</south>", doc);
        Assert.Contains("<east>4.9</east>", doc);
        Assert.Contains("<west>4</west>", doc);
        Assert.Contains("<rotation>12</rotation>", doc);
        Assert.Contains("<href>files/grg.png</href>", doc);
        Assert.Contains("<color>ffffffff</color>", doc); // 100% → alpha ff
        Assert.DoesNotContain("gx:LatLonQuad", doc);
    }

    [Fact]
    public void OverlayKml_quad_emits_ccw_from_lower_left_as_lon_lat()
    {
        // Stored corners TL·TR·BR·BL as [lat,lon].
        var ov = new ImageOverlay
        {
            Name = "Quad",
            OpacityPct = 70,
            Quad =
            [
                [52.0, 4.0], // TL
                [52.0, 5.0], // TR
                [51.0, 5.0], // BR
                [51.0, 4.0], // BL
            ],
        };

        var doc = OfflineMapService.OverlayKmlDoc(ov, "files/q.png");

        // gx:LatLonQuad wants BL BR TR TL, each "lon,lat".
        Assert.Contains("<coordinates>4,51 5,51 5,52 4,52</coordinates>", doc);
        Assert.Contains("<color>b2ffffff</color>", doc); // 70% → 178 → 0xB2
    }
}
