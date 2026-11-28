namespace FrostTak.Api.Tests;

/// <summary>
/// The pure geometry of the Elevation feature: 1° cell coverage of a bbox,
/// Copernicus GLO-30 tile naming, the ATAK zip layout, and the DTED post-grid
/// sizes (rows per level, longitude-zone column thinning — both verified
/// empirically against GDAL 3.6, which silently writes broken files when the
/// width is wrong).
/// </summary>
public class ElevationTests
{
    [Fact]
    public void Cells_cover_the_bbox_and_respect_integer_edges()
    {
        // Sub-degree box inside one cell.
        Assert.Equal([(52, 4)], ElevationService.Cells(52.1, 4.1, 52.4, 4.6));

        // Exact integer north/east edges must NOT drag in the next row/column.
        Assert.Equal([(52, 4)], ElevationService.Cells(52.0, 4.0, 53.0, 5.0));

        // Crossing a corner → 2×2.
        Assert.Equal(4, ElevationService.Cells(51.9, 3.9, 52.1, 4.1).Count);

        // Spanning the equator/prime meridian picks up the negative cells.
        Assert.Equal([(-1, -1), (-1, 0), (0, -1), (0, 0)],
            ElevationService.Cells(-0.5, -0.5, 0.5, 0.5));
    }

    [Theory]
    [InlineData(52, 4, "Copernicus_DSM_COG_10_N52_00_E004_00_DEM")]
    [InlineData(-34, -72, "Copernicus_DSM_COG_10_S34_00_W072_00_DEM")]
    [InlineData(0, 10, "Copernicus_DSM_COG_10_N00_00_E010_00_DEM")]
    [InlineData(8, -120, "Copernicus_DSM_COG_10_N08_00_W120_00_DEM")]
    public void TileStem_matches_the_bucket_naming(int lat, int lon, string expected) =>
        Assert.Equal(expected, ElevationService.TileStem(lat, lon));

    [Theory]
    [InlineData(52, 4, 2, "dted/e004/n52.dt2")]
    [InlineData(-34, -72, 0, "dted/w072/s34.dt0")]
    [InlineData(8, -120, 1, "dted/w120/n08.dt1")]
    public void DtedEntry_lays_out_atak_style(int lat, int lon, int level, string expected) =>
        Assert.Equal(expected, ElevationService.DtedEntry(lat, lon, level));

    [Fact]
    public void WarpExtent_puts_pixel_centers_exactly_on_dted_posts()
    {
        // dt1 at N52/E004, zone 2: 601×1201 posts, spacing 1/600 × 1/1200.
        var (w, s, e, n) = ElevationService.WarpExtent(52, 4, 601, 1201);
        Assert.Equal(4 - 1.0 / 1200, w, 12);
        Assert.Equal(52 - 1.0 / 2400, s, 12);
        Assert.Equal(5 + 1.0 / 1200, e, 12);
        Assert.Equal(53 + 1.0 / 2400, n, 12);

        // Pixel size must equal the post spacing exactly: width = cols·spacing.
        Assert.Equal(1.0 / 600, (e - w) / 601, 12);
        Assert.Equal(1.0 / 1200, (n - s) / 1201, 12);

        // First pixel center = exactly the SW post (the integer corner).
        Assert.Equal(4.0, w + (e - w) / 601 / 2, 12);
        Assert.Equal(52.0, s + (n - s) / 1201 / 2, 12);
    }

    [Theory]
    [InlineData(49, 2, 3601, 3601)]  // zone I below 50°
    [InlineData(50, 2, 1801, 3601)]  // zone boundary: 50°N cell thins ×2
    [InlineData(52, 2, 1801, 3601)]
    [InlineData(52, 1, 601, 1201)]
    [InlineData(52, 0, 61, 121)]
    [InlineData(-52, 0, 61, 121)]    // S52 cell spans -52..-51 → ref 51 → ×2
    [InlineData(-50, 0, 121, 121)]   // S50 cell spans -50..-49 → ref 49 → ×1
    [InlineData(75, 0, 31, 121)]     // ×4
    [InlineData(80, 0, 21, 121)]     // ×6
    public void DtedSize_thins_columns_by_latitude_zone(int lat, int level, int cols, int rows) =>
        Assert.Equal((cols, rows), ElevationService.DtedSize(lat, level));
}
