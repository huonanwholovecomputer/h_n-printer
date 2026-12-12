using System.IO;

namespace Hn.Raster.Tests;

/// <summary>
/// 180° 旋转：纯字节操作的正确性（像素顺序整体反转 = 上下左右同时翻转），
/// 以及它在真实渲染路径上「改了方向、没改尺寸、没碰别的页」。
/// </summary>
public sealed class RasterTransformsTests
{
    private static string FixturePath =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "probe-3pages.pdf");

    [Fact]
    public void Rotate180_maps_corners_and_is_its_own_inverse()
    {
        // 3×2 像素：每个像素 4 字节，值 = 像素序号 * 10 + 通道
        const int width = 3;
        const int height = 2;
        var original = new byte[width * height * 4];
        for (var pixel = 0; pixel < width * height; pixel++)
        {
            for (var channel = 0; channel < 4; channel++)
            {
                original[pixel * 4 + channel] = (byte)(pixel * 10 + channel);
            }
        }

        var buffer = original.ToArray();
        RasterTransforms.Rotate180(buffer, width, height);

        // 第 1 个像素（左上）应变成原来的最后一个（右下），反之亦然
        Assert.Equal(original[((width * height) - 1) * 4], buffer[0]);
        Assert.Equal(original[0], buffer[((width * height) - 1) * 4]);
        // 中间像素（索引 3）在 6 个像素里镜像到索引 2
        Assert.Equal(original[2 * 4], buffer[3 * 4]);

        RasterTransforms.Rotate180(buffer, width, height);
        Assert.Equal(original, buffer);
    }

    [Fact]
    public void Rotate180_keeps_single_pixel_unchanged()
    {
        var buffer = new byte[] { 1, 2, 3, 4 };

        RasterTransforms.Rotate180(buffer, 1, 1);

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, buffer);
    }

    [Fact]
    public void Rotate180_rejects_wrong_buffer_length()
    {
        var exception = Assert.Throws<ArgumentException>(
            () => RasterTransforms.Rotate180(new byte[10], 2, 2));

        Assert.Equal("bgra", exception.ParamName);
    }

    [Fact]
    public void Render_with_rotation_keeps_size_and_changes_pixels()
    {
        using var temp = new TempDirectory();
        var upright = Path.Combine(temp.Path, "upright.png");
        var rotated = Path.Combine(temp.Path, "rotated.png");

        var uprightInfo = PdfRasterizer.RenderPageToPng(FixturePath, 1, 72, upright);
        var rotatedInfo = PdfRasterizer.RenderPageToPng(FixturePath, 1, 72, rotated, rotate180: true);

        Assert.Equal(uprightInfo.PixelWidth, rotatedInfo.PixelWidth);
        Assert.Equal(uprightInfo.PixelHeight, rotatedInfo.PixelHeight);
        Assert.Equal(uprightInfo.RawBytes, rotatedInfo.RawBytes);

        // 夹具的蓝色矩形贴左上，旋转 180° 后必然不同（若相同说明旋转没生效）
        var a = File.ReadAllBytes(upright);
        var b = File.ReadAllBytes(rotated);
        Assert.False(a.SequenceEqual(b), "rotate180 输出与原图逐字节相同（旋转没有生效）");
    }

    [Fact]
    public void Rotation_does_not_leak_into_other_pages()
    {
        using var temp = new TempDirectory();
        var p1 = Path.Combine(temp.Path, "p1.png");
        var p1Normal = Path.Combine(temp.Path, "p1-normal.png");

        PdfRasterizer.RenderPageToPng(FixturePath, 1, 72, p1, rotate180: true);
        PdfRasterizer.RenderPageToPng(FixturePath, 1, 72, p1Normal);

        var rotated = File.ReadAllBytes(p1);
        var normal = File.ReadAllBytes(p1Normal);
        Assert.False(rotated.SequenceEqual(normal), "同一页先转后不转，输出却一样（状态被缓存/泄漏）");
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "hn-raster-rotate-" + Guid.NewGuid().ToString("N"));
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
            }
        }
    }
}
