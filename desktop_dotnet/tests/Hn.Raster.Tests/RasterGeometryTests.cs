using System.Globalization;

namespace Hn.Raster.Tests;

/// <summary>
/// 像素尺寸口径：<c>floor(pt × dpi / 72)</c>。
/// 期望值全部来自 2026-12-12 spike 对 PDFium 的**实测**（不是从公式反推的）：
/// 595×842pt @300dpi ⇒ 2479×3508；597/598/599pt 三档证明是 floor 而非 round/ceil。
/// </summary>
public sealed class RasterGeometryTests
{
    [Theory]
    [InlineData(595, 842, 72, 595, 842)]     // 72dpi 时 pt 与 px 1:1
    [InlineData(595, 842, 300, 2479, 3508)]  // A4：595×300/72=2479.16、842×300/72=3508.33
    [InlineData(595, 842, 600, 4958, 7016)]
    [InlineData(597, 842, 300, 2487, 3508)]  // 2487.5 ⇒ floor 2487（round 会给 2488）
    [InlineData(598, 842, 300, 2491, 3508)]  // 2491.67 ⇒ 2491
    [InlineData(599, 842, 300, 2495, 3508)]  // 2495.83 ⇒ 2495
    public void Pixel_size_is_floor_of_points_times_dpi(
        double widthPoints,
        double heightPoints,
        double dpi,
        int expectedWidth,
        int expectedHeight)
    {
        var size = RasterGeometry.PixelSize(widthPoints, heightPoints, dpi);

        Assert.Equal(expectedWidth, size.Width);
        Assert.Equal(expectedHeight, size.Height);
    }

    [Theory]
    [InlineData("de-DE")]
    [InlineData("ar-SA")]
    [InlineData("zh-CN")]
    public void Pixel_size_is_culture_invariant(string cultureName)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);

            var size = RasterGeometry.PixelSize(595, 842, 300);

            Assert.Equal(2479, size.Width);
            Assert.Equal(3508, size.Height);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(30000)]
    [InlineData(double.NaN)]
    public void Invalid_dpi_is_rejected(double dpi)
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => RasterGeometry.PixelSize(595, 842, dpi));
        Assert.Equal("dpi", exception.ParamName);
    }

    [Theory]
    [InlineData(0, 842)]
    [InlineData(595, -1)]
    public void Non_positive_page_size_is_rejected(double width, double height)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => RasterGeometry.PixelSize(width, height, 300));
    }
}
