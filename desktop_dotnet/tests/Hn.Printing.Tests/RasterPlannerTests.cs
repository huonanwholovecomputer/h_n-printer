namespace Hn.Printing.Tests;

public class RasterPlannerTests
{
    public static IEnumerable<object[]> OracleCases => new[]
    {
        new object[] { 595.276, 841.89, 600.0, 600.0, 4960, 7015, 0, 0, "fit", 100.0, 4960, 7015, 4960, 7015, false },
        new object[] { 595.276, 841.89, 600.0, 600.0, 4960, 7015, 0, 0, "actual", 100.0, 4961, 7016, 4961, 7016, false },
        new object[] { 595.276, 841.89, 600.0, 600.0, 4960, 7015, 0, 0, "percent", 150.0, 7441, 10524, 7441, 10524, false },
        new object[] { 595.276, 841.89, 600.0, 600.0, 4000, 6000, 0, 0, "fit", 100.0, 4000, 5657, 4000, 5657, false },
        new object[] { 841.89, 595.276, 600.0, 600.0, 4960, 7015, 0, 0, "fit", 100.0, 4960, 3507, 4960, 3507, false },
        new object[] { 841.89, 595.276, 600.0, 600.0, 4960, 7015, 0, 0, "actual", 100.0, 7016, 4961, 7016, 4961, false },
        new object[] { 595.276, 841.89, 600.0, 600.0, 0, 0, 0, 0, "fit", 100.0, 4961, 7016, 4961, 7016, false },
        new object[] { 100.0, 100.0, 600.0, 600.0, 4960, 7015, 0, 0, "fit", 100.0, 833, 833, 833, 833, false },
        new object[] { 100.0, 100.0, 300.0, 300.0, 4960, 7015, 100, 0, "fit", 100.0, 417, 417, 139, 139, true },
        new object[] { 100.0, 100.0, 300.0, 300.0, 4960, 7015, 0, 10000, "fit", 100.0, 417, 417, 100, 100, true },
        new object[] { 200.0, 100.0, 96.0, 96.0, 1000, 800, 0, 0, "percent", -5.0, 27, 13, 27, 13, false },
        new object[] { 200.0, 100.0, 96.0, 96.0, 1000, 800, 0, 0, "percent", 999.0, 1067, 533, 1067, 533, false },
        new object[] { 200.0, 100.0, 96.0, 96.0, 1000, 800, 0, 0, "bogus", 75.0, 267, 133, 267, 133, false },
    };

    [Theory]
    [MemberData(nameof(OracleCases))]
    public void Plan_page_raster_matches_python_oracle_cases(
        double w, double h, double dpiX, double dpiY, int pw, int ph, int dpiCap, int limit,
        string mode, double percent, int dw, int dh, int rw, int rh, bool capped)
    {
        var plan = RasterPlanner.PlanPageRaster(w, h, dpiX, dpiY, pw, ph, dpiCap, limit, mode, percent);
        Assert.Equal(new RasterPlan(dw, dh, rw, rh, capped), plan);
    }

    [Fact]
    public void Plan_page_draw_matches_python_oracle_and_rotation_conditions()
    {
        var landOnPortrait = RasterPlanner.PlanPageDraw(841.89, 595.276, 600, 600, 4960, 7015);
        Assert.Equal(90, landOnPortrait.Angle);
        Assert.Equal(new RasterPlan(4960, 7015, 4960, 7015, false), landOnPortrait.Raster);

        var landOnPortraitActual = RasterPlanner.PlanPageDraw(841.89, 595.276, 600, 600, 4960, 7015, true, 0, 0, "actual", 100);
        Assert.Equal(90, landOnPortraitActual.Angle);
        Assert.Equal(new RasterPlan(4961, 7016, 4961, 7016, false), landOnPortraitActual.Raster);

        var portraitOnPortrait = RasterPlanner.PlanPageDraw(595.276, 841.89, 600, 600, 4960, 7015);
        Assert.Equal(0, portraitOnPortrait.Angle);
        Assert.Equal((4960, 7015), (portraitOnPortrait.DrawWidth, portraitOnPortrait.DrawHeight));

        var portraitOnLandscape = RasterPlanner.PlanPageDraw(595.276, 841.89, 600, 600, 7015, 4960);
        Assert.Equal(90, portraitOnLandscape.Angle);
        Assert.Equal((7015, 4960), (portraitOnLandscape.DrawWidth, portraitOnLandscape.DrawHeight));

        var disabled = RasterPlanner.PlanPageDraw(841.89, 595.276, 600, 600, 4960, 7015, landscapeFill: false);
        Assert.Equal(0, disabled.Angle);
        Assert.Equal((4960, 3507), (disabled.DrawWidth, disabled.DrawHeight));
    }

    [Theory]
    [InlineData("FIT", 150, "fit", 150)]
    [InlineData("percent", 4.5, "percent", 10)]
    [InlineData("percent", 2.5, "percent", 10)]
    [InlineData("percent", 900, "percent", 400)]
    [InlineData("x", 33, "fit", 33)]
    [InlineData(null, null, "fit", 100)]
    [InlineData("ACTUAL", double.NaN, "actual", 100)]
    public void Normalize_scale_matches_python(string? mode, object? percent, string expectedMode, int expectedPercent)
    {
        var value = percent is null ? (double?)null : Convert.ToDouble(percent, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal((expectedMode, expectedPercent), RasterPlanner.NormalizeScale(mode, value));
    }

    [Fact]
    public void Scale_helpers_describe_modes()
    {
        Assert.Equal(1.0, RasterPlanner.ScaleFactor("actual", 150));
        Assert.Equal(1.5, RasterPlanner.ScaleFactor("percent", 150));
        Assert.Null(RasterPlanner.ScaleFactor("fit", 150));
        Assert.Equal("实际大小（100%）", RasterPlanner.DescribeScale("actual", 0));
        Assert.Equal("自定义缩放 150%", RasterPlanner.DescribeScale("percent", 150));
        Assert.Equal("调整为可打印区域大小", RasterPlanner.DescribeScale("fit", 0));
    }

    [Theory]
    [InlineData(false, false, MonochromeRenderChoice.ColorRgb)]
    [InlineData(false, true, MonochromeRenderChoice.ColorRgb)]
    [InlineData(true, false, MonochromeRenderChoice.GrayHardMono1)]
    [InlineData(true, true, MonochromeRenderChoice.GrayDitherMono1)]
    public void Color_mode_uses_needs_dither_only_for_mono_devices(bool mono, bool needsDither, MonochromeRenderChoice expected)
    {
        Assert.Equal(expected, RasterPlanner.ChooseColorMode(mono, needsDither));
    }

    [Fact]
    public void Page_needs_dither_or_of_nonblack_evidence_and_hairline_black_excluded()
    {
        Assert.False(RasterPlanner.PageNeedsDither(false, false, false, false, false)); // CAD 纯黑细线
        Assert.True(RasterPlanner.PageNeedsDither(true, false, false, false, false));
        Assert.True(RasterPlanner.PageNeedsDither(false, true, false, false, false));
        Assert.True(RasterPlanner.PageNeedsDither(false, false, true, false, false));
        Assert.True(RasterPlanner.PageNeedsDither(false, false, false, true, false));
        Assert.True(RasterPlanner.PageNeedsDither(false, false, false, false, true));
    }
}
