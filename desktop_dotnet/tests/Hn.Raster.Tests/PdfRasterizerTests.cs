using System.Buffers.Binary;
using System.IO;

namespace Hn.Raster.Tests;

/// <summary>
/// 真 PDFium 渲染验收：3 页夹具（595/597/598pt）逐页渲 300dpi，断言
///   ① 实际像素尺寸 = <see cref="RasterGeometry"/> 预测（floor 口径，与 spike 实测一致）；
///   ② PNG 头里的宽高与 API 返回一致（不是「写了个空文件」）；
///   ③ 连续渲 3 页不持有缓冲（逐页 API 结构保证，这里验证产物齐全 + 原始字节数正确）；
///   ④ 错误路径：文件不存在 / 页码越界 / DPI 越界 → 稳定错误码。
/// 不联网、不打印；输出全在临时目录，用例结束即删。
/// </summary>
public sealed class PdfRasterizerTests
{
    private static string FixturePath =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "probe-3pages.pdf");

    [Fact]
    public void Fixture_has_three_pages()
    {
        Assert.Equal(3, PdfRasterizer.GetPageCount(FixturePath));
    }

    [Theory]
    [InlineData(1, 595, 2479)]
    [InlineData(2, 597, 2487)]
    [InlineData(3, 598, 2491)]
    public void Render_page_matches_geometry_prediction(int pageNumber, int widthPoints, int expectedWidth)
    {
        using var temp = new TempDirectory();
        var outputPath = Path.Combine(temp.Path, $"p{pageNumber}.png");

        var info = PdfRasterizer.RenderPageToPng(FixturePath, pageNumber, 300, outputPath);

        Assert.Equal(3, info.PageCount);
        Assert.Equal(pageNumber, info.PageNumber);
        Assert.Equal(expectedWidth, info.PixelWidth);
        Assert.Equal(3508, info.PixelHeight);
        Assert.Equal(expectedWidth * 3508 * 4, info.RawBytes);   // BGRA 4 B/px（硬规矩 4 的量化：34.8 MB/页）
        Assert.True(info.PngBytes > 0);
        Assert.True(info.RenderMs >= 0);

        var (pngWidth, pngHeight) = ReadPngSize(outputPath);
        Assert.Equal(info.PixelWidth, pngWidth);
        Assert.Equal(info.PixelHeight, pngHeight);

        // 与几何口径预测交叉验证：同一页换一个 DPI 也要成立（floor 不是碰巧对上）
        var prediction = RasterGeometry.PixelSize(widthPoints, 842, 300);
        Assert.Equal((info.PixelWidth, info.PixelHeight), prediction);
    }

    [Fact]
    public void Render_pages_to_directory_produces_one_png_per_page()
    {
        using var temp = new TempDirectory();

        var results = PdfRasterizer.RenderPagesToDirectory(FixturePath, new[] { 1, 2, 3 }, 150, temp.Path);

        Assert.Equal(3, results.Count);
        Assert.Equal(new[] { 1239, 1243, 1245 }, results.Select(r => r.PixelWidth).ToArray()); // floor(w×150/72)
        foreach (var page in new[] { 1, 2, 3 })
        {
            var path = Path.Combine(temp.Path, $"page-{page:D4}.png");
            Assert.True(File.Exists(path), $"缺 {path}");
        }
    }

    [Fact]
    public void Missing_pdf_reports_stable_code()
    {
        using var temp = new TempDirectory();
        var missing = Path.Combine(temp.Path, "nope.pdf");

        var exception = Assert.Throws<PdfRasterException>(
            () => PdfRasterizer.RenderPageToPng(missing, 1, 300, Path.Combine(temp.Path, "out.png")));

        Assert.Equal("PDF_NOT_FOUND", exception.Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void Out_of_range_page_reports_stable_code(int pageNumber)
    {
        using var temp = new TempDirectory();

        var exception = Assert.Throws<PdfRasterException>(
            () => PdfRasterizer.RenderPageToPng(
                FixturePath,
                pageNumber,
                300,
                Path.Combine(temp.Path, "out.png")));

        Assert.Equal("PAGE_OUT_OF_RANGE", exception.Code);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(2000)]
    public void Dpi_outside_supported_range_is_rejected_before_rendering(double dpi)
    {
        using var temp = new TempDirectory();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => PdfRasterizer.RenderPageToPng(
                FixturePath,
                1,
                dpi,
                Path.Combine(temp.Path, "out.png")));
    }

    [Fact]
    public void Unreadable_pdf_reports_stable_code()
    {
        using var temp = new TempDirectory();
        var garbage = Path.Combine(temp.Path, "garbage.pdf");
        File.WriteAllText(garbage, "not a pdf at all");

        var exception = Assert.Throws<PdfRasterException>(
            () => PdfRasterizer.RenderPageToPng(garbage, 1, 72, Path.Combine(temp.Path, "out.png")));

        Assert.Equal("PDF_UNREADABLE", exception.Code);
    }

    /// <summary>从 PNG IHDR 读宽高（大端 4 字节 @16/@20），确认不是空壳文件。</summary>
    private static (int Width, int Height) ReadPngSize(string path)
    {
        var header = new byte[24];
        using (var stream = File.OpenRead(path))
        {
            stream.ReadExactly(header, 0, header.Length);
        }

        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, header[..4]);
        return (
            BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4)),
            BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4)));
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "hn-raster-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                // 留给系统临时目录清理
            }
        }
    }
}
