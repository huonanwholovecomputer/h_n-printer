using System.Text;
using Hn.Documents.Generation;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Graphics.Operations;
using PdfModifyCtm = UglyToad.PdfPig.Graphics.Operations.SpecialGraphicsState.ModifyCurrentTransformationMatrix;
using PdfPop = UglyToad.PdfPig.Graphics.Operations.SpecialGraphicsState.Pop;
using PdfPush = UglyToad.PdfPig.Graphics.Operations.SpecialGraphicsState.Push;

namespace Hn.Documents.Tests;

public class ImageToPdfTests
{
    private const double A4Width = 595.276;
    private const double A4Height = 841.89;

    private static readonly string ImageFixtures = LocateImageFixtures();

    private static string LocateImageFixtures()
    {
        var copied = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        if (File.Exists(Path.Combine(copied, "quadrants_400x200.png")))
        {
            return copied;
        }

        // 测试 csproj 目前只把 *.pdf 复制到输出目录；图片夹具就在源测试项目目录的 Fixtures 下。
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "Fixtures");
            if (File.Exists(Path.Combine(directory.FullName, "Hn.Documents.Tests.csproj"))
                && File.Exists(Path.Combine(candidate, "quadrants_400x200.png")))
            {
                return candidate;
            }
        }

        throw new DirectoryNotFoundException(
            "找不到图片夹具目录 Fixtures（需要 quadrants_400x200.png）：" + AppContext.BaseDirectory);
    }

    private static string FixturePath(string fileName) => Path.Combine(ImageFixtures, fileName);

    private static string CopyFixture(string fixtureName, TempDirectory temp, string? destinationName = null)
    {
        var destination = temp.Combine(destinationName ?? fixtureName);
        File.Copy(FixturePath(fixtureName), destination, overwrite: true);
        return destination;
    }

    private static (byte[] Bytes, DateTime LastWriteTimeUtc) TakeSnapshot(string path) =>
        (File.ReadAllBytes(path), File.GetLastWriteTimeUtc(path));

    private static void AssertSourceUnchanged(string path, (byte[] Bytes, DateTime LastWriteTimeUtc) snapshot)
    {
        Assert.Equal(snapshot.Bytes, File.ReadAllBytes(path));
        Assert.Equal(snapshot.LastWriteTimeUtc, File.GetLastWriteTimeUtc(path));
    }

    private static void AssertNoTempFiles(TempDirectory temp) =>
        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp-*", SearchOption.AllDirectories));

    private static void AssertSinglePageA4(
        string pdfPath,
        string expectedOrientation,
        int expectedRawWidth,
        int expectedRawHeight,
        string? expectedFilter)
    {
        using var document = PdfDocument.Open(pdfPath);
        Assert.Equal(1, document.NumberOfPages);
        var page = document.GetPage(1);
        var box = page.MediaBox.Bounds;
        var expectedWidth = expectedOrientation == "landscape" ? A4Height : A4Width;
        var expectedHeight = expectedOrientation == "landscape" ? A4Width : A4Height;
        Assert.InRange(box.Width, expectedWidth - 0.01, expectedWidth + 0.01);
        Assert.InRange(box.Height, expectedHeight - 0.01, expectedHeight + 0.01);

        var images = page.GetImages().ToList();
        Assert.Single(images);
        Assert.Equal(expectedRawWidth, images[0].WidthInSamples);
        Assert.Equal(expectedRawHeight, images[0].HeightInSamples);
        if (expectedFilter is not null)
        {
            Assert.Contains(expectedFilter, images[0].ImageDictionary.ToString(), StringComparison.Ordinal);
        }
    }

    private sealed record ImageRect(
        double PageWidth,
        double PageHeight,
        double Left,
        double Top,
        double Right,
        double Bottom)
    {
        public double Width => Right - Left;

        public double Height => Bottom - Top;

        public double CenterX => (Left + Right) / 2;

        public double CenterY => (Top + Bottom) / 2;
    }

    private static ImageRect GetImageRect(string pdfPath)
    {
        using var document = PdfDocument.Open(pdfPath);
        var page = document.GetPage(1);
        var images = page.GetImages().ToList();
        Assert.Single(images);
        var box = images[0].BoundingBox;
        var left = Math.Min(box.Left, box.Right);
        var right = Math.Max(box.Left, box.Right);
        var pdfBottom = Math.Min(box.Bottom, box.Top);
        var pdfTop = Math.Max(box.Bottom, box.Top);
        return new ImageRect(page.Width, page.Height, left, page.Height - pdfTop, right, page.Height - pdfBottom);
    }

    /// <summary>
    /// 不渲染像素，直接按 PDF 内容流里的 CTM 验证原始图片四象限被画到哪个显示象限，
    /// 以锁住 EXIF 5/6/7/8 的真实旋转/镜像方向（而不仅是页面宽高交换）。
    /// </summary>
    private static void AssertImagePixelsPlacedByExifOrientation(
        string pdfPath,
        int rawWidth,
        int rawHeight,
        int exifOrientation)
    {
        using var document = PdfDocument.Open(pdfPath);
        var page = document.GetPage(1);
        var ctm = new[] { 1d, 0d, 0d, 1d, 0d, 0d };
        var stack = new Stack<double[]>();
        double[]? imageCtm = null;
        foreach (var operation in page.Operations)
        {
            switch (operation)
            {
                case PdfPush:
                    stack.Push((double[])ctm.Clone());
                    break;
                case PdfPop:
                    ctm = stack.Pop();
                    break;
                case PdfModifyCtm modify:
                    ctm = MultiplyMatrices(modify.Value, ctm);
                    break;
                case InvokeNamedXObject:
                    imageCtm ??= (double[])ctm.Clone();
                    break;
            }
        }

        Assert.NotNull(imageCtm);
        var corners = new[] { (0d, 0d), (1d, 0d), (1d, 1d), (0d, 1d) }
            .Select(corner => MapImagePoint(corner.Item1, corner.Item2, imageCtm!, page.MediaBox.Bounds.Height))
            .ToArray();
        var minX = corners.Min(point => point.X);
        var maxX = corners.Max(point => point.X);
        var minY = corners.Min(point => point.Y);
        var maxY = corners.Max(point => point.Y);
        var expectedAspect = exifOrientation is >= 5 and <= 8
            ? (double)rawHeight / rawWidth
            : (double)rawWidth / rawHeight;
        var actualAspect = (maxX - minX) / (maxY - minY);
        Assert.InRange(actualAspect, expectedAspect - 0.01, expectedAspect + 0.01);

        var centerX = (minX + maxX) / 2;
        var centerY = (minY + maxY) / 2;
        foreach (var (u, v) in new[] { (0.25, 0.25), (0.75, 0.25), (0.25, 0.75), (0.75, 0.75) })
        {
            var (expectedLeft, expectedTop) = ExpectedDisplayQuadrant(exifOrientation, u, v);
            var mapped = MapImagePoint(u, v, imageCtm!, page.MediaBox.Bounds.Height);
            var actualLeft = mapped.X < centerX;
            var actualTop = mapped.Y < centerY;
            Assert.True(
                expectedLeft == actualLeft && expectedTop == actualTop,
                $"EXIF {exifOrientation} 原始象限 ({u:0.00},{v:0.00}) 摆放错误："
                + $"期望 {(expectedLeft ? "左" : "右")}{(expectedTop ? "上" : "下")}，"
                + $"实际 {(actualLeft ? "左" : "右")}{(actualTop ? "上" : "下")}");
        }
    }

    private static (double X, double Y) MapImagePoint(
        double uFraction,
        double vFraction,
        double[] ctm,
        double pageHeight)
    {
        // 图片 XObject 的单位方形：x 向右、y 向上；图像像素首行对应单位方形顶部（y=1）。
        var unitX = uFraction;
        var unitY = 1 - vFraction;
        var x = ctm[0] * unitX + ctm[2] * unitY + ctm[4];
        var y = ctm[1] * unitX + ctm[3] * unitY + ctm[5];
        return (x, pageHeight - y);
    }

    private static (bool Left, bool Top) ExpectedDisplayQuadrant(int exifOrientation, double s, double t)
    {
        // s=原始横向比例(左→右)，t=原始纵向比例(上→下)；返回显示坐标里是否在左半/上半。
        var (p, q) = exifOrientation switch
        {
            2 => (1 - s, t),
            3 => (1 - s, 1 - t),
            4 => (s, 1 - t),
            5 => (t, s),
            6 => (1 - t, s),
            7 => (1 - t, 1 - s),
            8 => (t, 1 - s),
            _ => (s, t),
        };
        return (p < 0.5, q < 0.5);
    }

    private static double[] MultiplyMatrices(double[] leftAppliedFirst, double[] rightAppliedSecond)
    {
        var a = leftAppliedFirst[0];
        var b = leftAppliedFirst[1];
        var c = leftAppliedFirst[2];
        var d = leftAppliedFirst[3];
        var e = leftAppliedFirst[4];
        var f = leftAppliedFirst[5];
        var ra = rightAppliedSecond[0];
        var rb = rightAppliedSecond[1];
        var rc = rightAppliedSecond[2];
        var rd = rightAppliedSecond[3];
        var re = rightAppliedSecond[4];
        var rf = rightAppliedSecond[5];
        return
        [
            ra * a + rc * b,
            rb * a + rd * b,
            ra * c + rc * d,
            rb * c + rd * d,
            ra * e + rc * f + re,
            rb * e + rd * f + rf,
        ];
    }

    [Theory]
    [InlineData(1, "landscape")]
    [InlineData(2, "landscape")]
    [InlineData(3, "landscape")]
    [InlineData(4, "landscape")]
    [InlineData(5, "portrait")]
    [InlineData(6, "portrait")]
    [InlineData(7, "portrait")]
    [InlineData(8, "portrait")]
    public void Jpeg_exif_orientation_controls_auto_page_and_pixel_placement(
        int exifOrientation,
        string expectedOrientation)
    {
        using var temp = new TempDirectory();
        var source = CopyFixture($"quadrants_400x200_exif{exifOrientation}.jpg", temp);
        var output = temp.Combine($"exif-{exifOrientation}.pdf");
        var snapshot = TakeSnapshot(source);

        var result = ImagePdfConverter.Convert(source, output);

        Assert.True(result.Ok, result.Error);
        Assert.Null(result.Error);
        Assert.Null(result.Failure);
        Assert.Equal(Path.GetFullPath(output), result.OutputPath);
        Assert.Equal(1, result.PageCount);
        Assert.Equal(expectedOrientation, result.Orientation);
        Assert.True(File.Exists(output));
        Assert.True(new FileInfo(output).Length > 1000);
        AssertSinglePageA4(output, expectedOrientation, 400, 200, "/DCTDecode");
        AssertImagePixelsPlacedByExifOrientation(output, 400, 200, exifOrientation);
        AssertSourceUnchanged(source, snapshot);
        AssertNoTempFiles(temp);
    }

    [Theory]
    [InlineData("quadrants_400x200.png", "landscape", 400, 200, "/FlateDecode")]
    [InlineData("quadrants_200x400.png", "portrait", 200, 400, "/FlateDecode")]
    [InlineData("quadrants_200x200.png", "portrait", 200, 200, "/FlateDecode")]
    [InlineData("quadrants_400x200_no_exif.jpg", "landscape", 400, 200, "/DCTDecode")]
    [InlineData("quadrants_400x200_exif1.jpg", "landscape", 400, 200, "/DCTDecode")]
    public void Supported_image_auto_orientation_embeds_image_and_keeps_source_readonly(
        string fixtureName,
        string expectedOrientation,
        int rawWidth,
        int rawHeight,
        string expectedFilter)
    {
        using var temp = new TempDirectory();
        var source = CopyFixture(fixtureName, temp);
        var output = temp.Combine("converted.pdf");
        var snapshot = TakeSnapshot(source);

        var result = ImagePdfConverter.Convert(source, output);

        Assert.True(result.Ok, result.Error);
        Assert.Null(result.Error);
        Assert.Equal(Path.GetFullPath(output), result.OutputPath);
        Assert.Equal(1, result.PageCount);
        Assert.Equal(expectedOrientation, result.Orientation);
        Assert.True(File.Exists(output));
        AssertSinglePageA4(output, expectedOrientation, rawWidth, rawHeight, expectedFilter);
        AssertImagePixelsPlacedByExifOrientation(output, rawWidth, rawHeight, 1);
        AssertSourceUnchanged(source, snapshot);
        AssertNoTempFiles(temp);
    }

    [Theory]
    [InlineData("  LANDSCAPE  ", "landscape")]
    [InlineData(" Portrait ", "portrait")]
    [InlineData("landscape", "landscape")]
    [InlineData("portrait", "portrait")]
    public void Explicit_orientation_is_trimmed_case_insensitive_and_forces_page_direction(
        string requestedOrientation,
        string expectedOrientation)
    {
        using var temp = new TempDirectory();
        // 未摆正的原始像素 400×200 + EXIF=6，auto 应为 portrait；显式指定时应改为指定方向且内容仍按 EXIF 摆正。
        var source = CopyFixture("quadrants_400x200_exif6.jpg", temp);
        var output = temp.Combine("explicit-orientation.pdf");
        var snapshot = TakeSnapshot(source);

        var result = ImagePdfConverter.Convert(
            source,
            output,
            new ImageToPdfOptions { Orientation = requestedOrientation });

        Assert.True(result.Ok, result.Error);
        Assert.Equal(expectedOrientation, result.Orientation);
        Assert.Equal(1, result.PageCount);
        AssertSinglePageA4(output, expectedOrientation, 400, 200, "/DCTDecode");
        AssertImagePixelsPlacedByExifOrientation(output, 400, 200, 6);

        var rect = GetImageRect(output);
        Assert.InRange(rect.Width, 200 - 0.01, 200 + 0.01);
        Assert.InRange(rect.Height, 400 - 0.01, 400 + 0.01);
        Assert.InRange(rect.CenterX, rect.PageWidth / 2 - 0.01, rect.PageWidth / 2 + 0.01);
        Assert.InRange(rect.CenterY, rect.PageHeight / 2 - 0.01, rect.PageHeight / 2 + 0.01);
        Assert.True(rect.Left >= -0.01 && rect.Top >= -0.01, "图片不应越出页面左上边界");
        Assert.True(
            rect.Right <= rect.PageWidth + 0.01 && rect.Bottom <= rect.PageHeight + 0.01,
            "图片不应越出页面右下边界");
        AssertSourceUnchanged(source, snapshot);
        AssertNoTempFiles(temp);
    }

    [Theory]
    [InlineData("auto")]
    [InlineData("sideways")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Unknown_missing_or_blank_orientation_falls_back_to_auto(string? requestedOrientation)
    {
        using var temp = new TempDirectory();
        var source = CopyFixture("quadrants_400x200_exif6.jpg", temp);
        var output = temp.Combine("fallback-auto.pdf");

        var result = ImagePdfConverter.Convert(
            source,
            output,
            new ImageToPdfOptions { Orientation = requestedOrientation });

        Assert.True(result.Ok, result.Error);
        Assert.Equal("portrait", result.Orientation);
        AssertSinglePageA4(output, "portrait", 400, 200, "/DCTDecode");
        AssertImagePixelsPlacedByExifOrientation(output, 400, 200, 6);
    }

    [Fact]
    public void Default_margin_downscales_large_image_to_fit_and_centers_without_cropping()
    {
        Assert.Equal(28.3465, ImageToPdfOptions.DefaultMargin, 3);
        using var temp = new TempDirectory();
        var source = CopyFixture("quadrants_2000x1000.png", temp);
        var output = temp.Combine("large.pdf");

        var result = ImagePdfConverter.Convert(source, output);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("landscape", result.Orientation);
        var rect = GetImageRect(output);
        var margin = ImageToPdfOptions.DefaultMargin;
        const double pageWidth = A4Height;
        const double pageHeight = A4Width;
        Assert.InRange(rect.Left, margin - 0.01, margin + 0.01);
        Assert.InRange(rect.Right, pageWidth - margin - 0.01, pageWidth - margin + 0.01);
        Assert.InRange(rect.Width, pageWidth - 2 * margin - 0.01, pageWidth - 2 * margin + 0.01);
        Assert.InRange(rect.Width / rect.Height, 2 - 0.001, 2 + 0.001);
        Assert.InRange(rect.CenterX, pageWidth / 2 - 0.01, pageWidth / 2 + 0.01);
        Assert.InRange(rect.CenterY, pageHeight / 2 - 0.01, pageHeight / 2 + 0.01);
        Assert.True(rect.Top >= margin - 0.01 && rect.Bottom <= pageHeight - margin + 0.01, "图片必须落在版心内");
    }

    [Fact]
    public void Configured_margin_is_applied_uniformly_and_margin_zero_allow_upscale_fills_content_box()
    {
        using var temp = new TempDirectory();
        var source = CopyFixture("quadrants_2000x1000.png", temp);

        var marginOutput = temp.Combine("margin50.pdf");
        var marginResult = ImagePdfConverter.Convert(
            source,
            marginOutput,
            new ImageToPdfOptions { Margin = 50 });
        Assert.True(marginResult.Ok, marginResult.Error);
        var marginRect = GetImageRect(marginOutput);
        Assert.InRange(marginRect.Left, 50 - 0.01, 50 + 0.01);
        Assert.InRange(marginRect.Right, A4Height - 50 - 0.01, A4Height - 50 + 0.01);
        Assert.InRange(marginRect.Width, A4Height - 100 - 0.01, A4Height - 100 + 0.01);
        Assert.InRange(marginRect.Width / marginRect.Height, 2 - 0.001, 2 + 0.001);
        Assert.InRange(marginRect.CenterY, A4Width / 2 - 0.01, A4Width / 2 + 0.01);

        var upscaleOutput = temp.Combine("upscale.pdf");
        var upscaleResult = ImagePdfConverter.Convert(
            source,
            upscaleOutput,
            new ImageToPdfOptions { Margin = 0, AllowUpscale = true });
        Assert.True(upscaleResult.Ok, upscaleResult.Error);
        var upscaleRect = GetImageRect(upscaleOutput);
        Assert.InRange(upscaleRect.Left, -0.01, 0.01);
        Assert.InRange(upscaleRect.Right, A4Height - 0.01, A4Height + 0.01);
        Assert.InRange(upscaleRect.Width, A4Height - 0.01, A4Height + 0.01);
        Assert.InRange(upscaleRect.Width / upscaleRect.Height, 2 - 0.001, 2 + 0.001);
        Assert.InRange(upscaleRect.CenterY, A4Width / 2 - 0.01, A4Width / 2 + 0.01);
        AssertSinglePageA4(marginOutput, "landscape", 2000, 1000, "/FlateDecode");
        AssertSinglePageA4(upscaleOutput, "landscape", 2000, 1000, "/FlateDecode");
    }

    [Fact]
    public void Explicit_portrait_page_keeps_landscape_png_centered_and_uncropped()
    {
        using var temp = new TempDirectory();
        var source = CopyFixture("quadrants_400x200.png", temp);
        var output = temp.Combine("landscape-on-portrait.pdf");

        var result = ImagePdfConverter.Convert(
            source,
            output,
            new ImageToPdfOptions { Orientation = "portrait" });

        Assert.True(result.Ok, result.Error);
        Assert.Equal("portrait", result.Orientation);
        var rect = GetImageRect(output);
        Assert.InRange(rect.PageWidth, A4Width - 0.01, A4Width + 0.01);
        Assert.InRange(rect.PageHeight, A4Height - 0.01, A4Height + 0.01);
        Assert.InRange(rect.Width, 400 - 0.01, 400 + 0.01);
        Assert.InRange(rect.Height, 200 - 0.01, 200 + 0.01);
        Assert.InRange(rect.Left, (A4Width - 400) / 2 - 0.01, (A4Width - 400) / 2 + 0.01);
        Assert.InRange(rect.Top, (A4Height - 200) / 2 - 0.01, (A4Height - 200) / 2 + 0.01);
        Assert.InRange(rect.CenterX, A4Width / 2 - 0.01, A4Width / 2 + 0.01);
        Assert.InRange(rect.CenterY, A4Height / 2 - 0.01, A4Height / 2 + 0.01);
        AssertSinglePageA4(output, "portrait", 400, 200, "/FlateDecode");
        AssertImagePixelsPlacedByExifOrientation(output, 400, 200, 1);
    }

    [Fact]
    public void Nested_output_directories_are_created_and_result_contains_full_path()
    {
        using var temp = new TempDirectory();
        var source = CopyFixture("quadrants_400x200.png", temp);
        var output = Path.Combine(temp.Path, "nested", "deeper", "out.pdf");

        var result = ImagePdfConverter.Convert(source, output);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(Path.GetFullPath(output), result.OutputPath);
        Assert.True(File.Exists(output));
        AssertSinglePageA4(output, "landscape", 400, 200, "/FlateDecode");
        AssertNoTempFiles(temp);
    }

    [Fact]
    public void Invalid_input_and_output_paths_return_readable_failures_without_output()
    {
        using var temp = new TempDirectory();
        var validImage = CopyFixture("quadrants_400x200.png", temp, "source.png");
        var directory = temp.Combine("a-directory");
        Directory.CreateDirectory(directory);
        var output = temp.Combine("should-not-exist.pdf");

        var cases = new (string Label, Func<ImageToPdfResult> Run, string ErrorFragment)[]
        {
            ("空图片路径", () => ImagePdfConverter.Convert("", output), "图片路径"),
            ("空白图片路径", () => ImagePdfConverter.Convert("   ", output), "图片路径"),
            ("null 图片路径", () => ImagePdfConverter.Convert(null!, output), "图片路径"),
            ("不存在的图片", () => ImagePdfConverter.Convert(temp.Combine("missing.png"), output), "不存在"),
            ("目录当作图片", () => ImagePdfConverter.Convert(directory, output), "目录"),
            ("空输出路径", () => ImagePdfConverter.Convert(validImage, ""), "输出"),
            ("空白输出路径", () => ImagePdfConverter.Convert(validImage, "   "), "输出"),
            ("输出路径是目录", () => ImagePdfConverter.Convert(validImage, directory), "目录"),
        };

        foreach (var (label, run, errorFragment) in cases)
        {
            var result = run();
            Assert.False(result.Ok, label);
            Assert.False(string.IsNullOrWhiteSpace(result.Error), label);
            Assert.Contains(errorFragment, result.Error!, StringComparison.Ordinal);
            Assert.Null(result.OutputPath);
            Assert.Equal(0, result.PageCount);
            Assert.Null(result.Orientation);
            Assert.False(File.Exists(output), label);
        }

        AssertNoTempFiles(temp);
    }

    [Fact]
    public void Corrupt_empty_and_unsupported_images_fail_cleanly_without_output_or_temp_files()
    {
        using var temp = new TempDirectory();
        var pngBytes = File.ReadAllBytes(FixturePath("quadrants_400x200.png"));
        var jpegBytes = File.ReadAllBytes(FixturePath("quadrants_400x200_no_exif.jpg"));
        var cases = new (string FileName, byte[] Bytes, string ErrorFragment, bool DecodeFailure)[]
        {
            ("empty.png", [], "为空", false),
            ("text.png", Encoding.UTF8.GetBytes("这不是一张图片，只是文本。"), "不支持", false),
            ("truncated.png", pngBytes[..64], "解码", true),
            ("truncated.jpg", jpegBytes[..20], "解码", true),
            ("header-only.jpg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00], "解码", true),
            ("animated.gif", "GIF89a"u8.ToArray(), "不支持", false),
            ("scan.tiff", [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00], "不支持", false),
            ("photo.webp", "RIFF\u0000\u0000\u0000\u0000WEBPVP8 "u8.ToArray(), "不支持", false),
        };

        foreach (var (fileName, bytes, errorFragment, decodeFailure) in cases)
        {
            var source = temp.Combine(fileName);
            var output = temp.Combine(fileName + ".pdf");
            File.WriteAllBytes(source, bytes);

            var result = ImagePdfConverter.Convert(source, output);

            Assert.False(result.Ok, fileName);
            Assert.False(string.IsNullOrWhiteSpace(result.Error), fileName);
            Assert.Contains(errorFragment, result.Error!, StringComparison.Ordinal);
            Assert.Null(result.OutputPath);
            Assert.Equal(0, result.PageCount);
            Assert.Null(result.Orientation);
            Assert.False(File.Exists(output), fileName);
            if (decodeFailure)
            {
                Assert.NotNull(result.Failure);
            }
            else
            {
                Assert.Null(result.Failure);
            }
        }

        AssertNoTempFiles(temp);
    }

    [Fact]
    public void Invalid_options_and_exceeded_pixel_limit_fail_without_output_and_boundaries_are_inclusive()
    {
        using var temp = new TempDirectory();
        var source = CopyFixture("quadrants_400x200.png", temp);
        var cases = new (string Label, ImageToPdfOptions Options, string ErrorFragment)[]
        {
            ("负边距", new ImageToPdfOptions { Margin = -1 }, "页边距"),
            ("NaN 边距", new ImageToPdfOptions { Margin = double.NaN }, "页边距"),
            ("无穷边距", new ImageToPdfOptions { Margin = double.PositiveInfinity }, "页边距"),
            ("边距过大", new ImageToPdfOptions { Margin = 400 }, "页边距过大"),
            ("像素超限", new ImageToPdfOptions { MaxImagePixels = 1000 }, "分辨率过大"),
        };

        foreach (var (label, options, errorFragment) in cases)
        {
            var output = temp.Combine($"invalid-{label}.pdf");
            var result = ImagePdfConverter.Convert(source, output, options);
            Assert.False(result.Ok, label);
            Assert.False(string.IsNullOrWhiteSpace(result.Error), label);
            Assert.Contains(errorFragment, result.Error!, StringComparison.Ordinal);
            Assert.Null(result.OutputPath);
            Assert.False(File.Exists(output), label);
        }

        AssertNoTempFiles(temp);

        var exact = ImagePdfConverter.Convert(
            source,
            temp.Combine("exact-pixels.pdf"),
            new ImageToPdfOptions { MaxImagePixels = 400L * 200 });
        Assert.True(exact.Ok, exact.Error);

        var unlimited = ImagePdfConverter.Convert(
            source,
            temp.Combine("unlimited-pixels.pdf"),
            new ImageToPdfOptions { MaxImagePixels = 0 });
        Assert.True(unlimited.Ok, unlimited.Error);
    }

    [Fact]
    public void Failure_preserves_existing_output_and_leaves_no_temp_file()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("truncated.png");
        File.WriteAllBytes(source, File.ReadAllBytes(FixturePath("quadrants_400x200.png"))[..64]);
        var output = temp.Combine("existing.pdf");
        var original = Encoding.UTF8.GetBytes("previous-valid-output-must-survive");
        File.WriteAllBytes(output, original);

        var result = ImagePdfConverter.Convert(source, output);

        Assert.False(result.Ok);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Equal(original, File.ReadAllBytes(output));
        AssertNoTempFiles(temp);
    }

    [Fact]
    public void Output_path_equal_to_source_is_rejected_and_source_stays_unchanged()
    {
        using var temp = new TempDirectory();
        var source = CopyFixture("quadrants_400x200.png", temp);
        var snapshot = TakeSnapshot(source);

        var result = ImagePdfConverter.Convert(source, source);

        Assert.False(result.Ok);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Equal(snapshot.Bytes, File.ReadAllBytes(source));
        Assert.Equal(snapshot.LastWriteTimeUtc, File.GetLastWriteTimeUtc(source));
        AssertNoTempFiles(temp);
    }

    [Fact]
    public void Canceled_token_returns_failure_without_output_or_temp_files()
    {
        using var temp = new TempDirectory();
        var source = CopyFixture("quadrants_400x200.png", temp);
        var output = temp.Combine("canceled.pdf");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var result = ImagePdfConverter.Convert(source, output, ct: cancellation.Token);

        Assert.False(result.Ok);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Contains("取消", result.Error!, StringComparison.Ordinal);
        Assert.Null(result.OutputPath);
        Assert.Equal(0, result.PageCount);
        Assert.Null(result.Orientation);
        Assert.False(File.Exists(output));
        AssertNoTempFiles(temp);
    }

    [Fact]
    public void Big_endian_and_malformed_exif_are_parsed_safely_and_never_crash()
    {
        using var temp = new TempDirectory();
        var jpeg = File.ReadAllBytes(FixturePath("quadrants_400x200_no_exif.jpg"));

        var bigEndian6Source = temp.Combine("big-endian-6.jpg");
        File.WriteAllBytes(bigEndian6Source, InjectExifApp1(jpeg, BuildBigEndianTiff(6)));
        var bigEndianOutput = temp.Combine("big-endian-6.pdf");
        var bigEndian = ImagePdfConverter.Convert(bigEndian6Source, bigEndianOutput);
        Assert.True(bigEndian.Ok, bigEndian.Error);
        Assert.Equal("portrait", bigEndian.Orientation);
        AssertSinglePageA4(bigEndianOutput, "portrait", 400, 200, "/DCTDecode");
        AssertImagePixelsPlacedByExifOrientation(bigEndianOutput, 400, 200, 6);

        var invalidOrientationSource = temp.Combine("exif-9.jpg");
        File.WriteAllBytes(invalidOrientationSource, InjectExifApp1(jpeg, BuildBigEndianTiff(9)));
        var invalidOutput = temp.Combine("exif-9.pdf");
        var invalid = ImagePdfConverter.Convert(invalidOrientationSource, invalidOutput);
        Assert.True(invalid.Ok, invalid.Error);
        Assert.Equal("landscape", invalid.Orientation);
        AssertSinglePageA4(invalidOutput, "landscape", 400, 200, "/DCTDecode");
        AssertImagePixelsPlacedByExifOrientation(invalidOutput, 400, 200, 1);

        var truncatedTiffSource = temp.Combine("truncated-exif.jpg");
        File.WriteAllBytes(
            truncatedTiffSource,
            InjectExifApp1(jpeg, BuildBigEndianTiff(6)[..12]));
        var truncatedOutput = temp.Combine("truncated-exif.pdf");
        var truncated = ImagePdfConverter.Convert(truncatedTiffSource, truncatedOutput);
        Assert.True(truncated.Ok, truncated.Error);
        Assert.Equal("landscape", truncated.Orientation);
        AssertSinglePageA4(truncatedOutput, "landscape", 400, 200, "/DCTDecode");
        AssertImagePixelsPlacedByExifOrientation(truncatedOutput, 400, 200, 1);

        var badOffsetSource = temp.Combine("bad-ifd-offset.jpg");
        var badOffsetTiff = BuildBigEndianTiff(6);
        badOffsetTiff[7] = 0xFF;
        File.WriteAllBytes(badOffsetSource, InjectExifApp1(jpeg, badOffsetTiff));
        var badOffset = ImagePdfConverter.Convert(badOffsetSource, temp.Combine("bad-ifd-offset.pdf"));
        Assert.True(badOffset.Ok, badOffset.Error);
        Assert.Equal("landscape", badOffset.Orientation);

        AssertNoTempFiles(temp);
    }

    [Fact]
    public void Bmp_is_supported_and_embedded()
    {
        using var temp = new TempDirectory();
        var source = CopyFixture("quadrants_64x32.bmp", temp);
        var output = temp.Combine("bmp.pdf");
        var snapshot = TakeSnapshot(source);

        var result = ImagePdfConverter.Convert(source, output);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("landscape", result.Orientation);
        Assert.Equal(1, result.PageCount);
        AssertSinglePageA4(output, "landscape", 64, 32, null);
        AssertImagePixelsPlacedByExifOrientation(output, 64, 32, 1);
        AssertSourceUnchanged(source, snapshot);
        AssertNoTempFiles(temp);
    }

    [Fact]
    public async Task Concurrent_conversions_do_not_mix_outputs_or_orientations()
    {
        using var temp = new TempDirectory();
        var specs = new (string Fixture, string ExpectedOrientation, int RawWidth, int RawHeight, int Exif)[]
        {
            ("quadrants_400x200_exif6.jpg", "portrait", 400, 200, 6),
            ("quadrants_400x200.png", "landscape", 400, 200, 1),
            ("quadrants_400x200_exif8.jpg", "portrait", 400, 200, 8),
            ("quadrants_200x400.png", "portrait", 200, 400, 1),
            ("quadrants_400x200_exif3.jpg", "landscape", 400, 200, 3),
            ("quadrants_2000x1000.png", "landscape", 2000, 1000, 1),
            ("quadrants_400x200_exif5.jpg", "portrait", 400, 200, 5),
            ("quadrants_400x200_exif7.jpg", "portrait", 400, 200, 7),
        };

        var tasks = specs.Select((spec, index) => Task.Run(() =>
        {
            var source = CopyFixture(spec.Fixture, temp, $"concurrent-source-{index}.{Path.GetExtension(spec.Fixture).TrimStart('.')}");
            var output = temp.Combine($"concurrent-{index}.pdf");
            var result = ImagePdfConverter.Convert(source, output);
            return (Index: index, Spec: spec, OutputPath: output, Result: result);
        })).ToArray();

        var results = await Task.WhenAll(tasks);

        foreach (var item in results)
        {
            Assert.True(item.Result.Ok, $"并发任务 {item.Index} 失败：{item.Result.Error}");
            Assert.Equal(item.Spec.ExpectedOrientation, item.Result.Orientation);
            Assert.Equal(1, item.Result.PageCount);
            Assert.Equal(Path.GetFullPath(item.OutputPath), item.Result.OutputPath);
            AssertSinglePageA4(
                item.OutputPath,
                item.Spec.ExpectedOrientation,
                item.Spec.RawWidth,
                item.Spec.RawHeight,
                null);
            AssertImagePixelsPlacedByExifOrientation(
                item.OutputPath,
                item.Spec.RawWidth,
                item.Spec.RawHeight,
                item.Spec.Exif);

            using var document = PdfDocument.Open(item.OutputPath);
            var page = document.GetPage(1);
            Assert.Single(page.GetImages());
        }

        AssertNoTempFiles(temp);
    }

    private static byte[] BuildBigEndianTiff(int orientation)
    {
        // "MM" 大端 TIFF：IFD0 在偏移 8，1 个条目：0x0112 Orientation SHORT 1 = orientation。
        var tiff = new byte[26];
        tiff[0] = (byte)'M';
        tiff[1] = (byte)'M';
        tiff[2] = 0;
        tiff[3] = 42;
        tiff[7] = 8;
        tiff[9] = 1;
        tiff[10] = 0x01;
        tiff[11] = 0x12;
        tiff[12] = 0;
        tiff[13] = 3;
        tiff[17] = 1;
        tiff[18] = (byte)(orientation >> 8);
        tiff[19] = (byte)orientation;
        return tiff;
    }

    private static byte[] InjectExifApp1(byte[] jpeg, byte[] tiffPayload)
    {
        using var stream = new MemoryStream();
        stream.WriteByte(0xFF);
        stream.WriteByte(0xD8);
        stream.WriteByte(0xFF);
        stream.WriteByte(0xE1);
        var segmentLength = 2 + 6 + tiffPayload.Length;
        stream.WriteByte((byte)(segmentLength >> 8));
        stream.WriteByte((byte)segmentLength);
        stream.Write("Exif\0\0"u8);
        stream.Write(tiffPayload);
        stream.Write(jpeg, 2, jpeg.Length - 2);
        return stream.ToArray();
    }
}
