using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Hn.Raster;

namespace Hn.Printing.Tests;

/// <summary>P1-02b 原生渲染帧：规划 → PDFium 直接渲染/量化到非托管缓冲 → 交录单/模拟 DC，不生成 PNG、不跨页持有。</summary>
public class RasterFrameSourceTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static readonly PrintRasterSettings Settings100 = new()
    {
        Dpi = 100,
        PrintableWidth = 2000,
        PrintableHeight = 3000,
        MonochromeDevice = true,
    };

    [Fact]
    public void Monochrome_frame_matches_raster_plan_and_disposes_nonmanaged_buffer()
    {
        using var source = new RasterFrameSource(Fixture("mixed_sizes.pdf"), Settings100);
        Assert.Equal(3, source.PageCount);
        using var frame = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0, Label = "mixed_sizes.pdf" });
        Assert.NotNull(frame);
        var expected = RasterPlanner.PlanPageDraw(595.276, 841.89, 100, 100, 2000, 3000);
        Assert.Equal((expected.RenderWidth, expected.RenderHeight), (frame!.Width, frame.Height));
        Assert.Equal((expected.DrawWidth, expected.DrawHeight), (frame.DrawWidth, frame.DrawHeight));
        Assert.Equal(827, frame.Width); // round(595.276×100/72) 规划口径
        Assert.Equal(1169, frame.Height);
        Assert.Equal(PrintBitmapFormat.Mono1, frame.Format);
        Assert.Equal(1, frame.BitsPerPixel);
        Assert.Equal(PdfiumGraySurface.Mono1Stride(frame.Width), frame.Stride);
        Assert.NotEqual(IntPtr.Zero, frame.PixelPointer);
        Assert.False(frame.IsDisposed);
        var buffer = new byte[frame.Stride * frame.Height];
        Marshal.Copy(frame.PixelPointer, buffer, 0, buffer.Length);
        var black = CountBlackBits(buffer, frame.Width, frame.Height);
        Assert.True(black > 0, "第 1 页有文字，单色位图应有黑像素");

        var ptr = frame.PixelPointer;
        frame.Dispose();
        Assert.True(frame.IsDisposed);
        Assert.Equal(IntPtr.Zero, frame.PixelPointer);
        frame.Dispose(); // 幂等

        // 空白占位页：不渲染、不分配
        Assert.Null(source.Render(new PrintSide { PageNumber = null, SheetIndex = 1, Label = "mixed_sizes.pdf" }));

        // 横页 + 竖纸且 landscape_fill=true：规划器转 90°，最终位图仍是竖版尺寸
        using var landscape = source.Render(new PrintSide { PageNumber = 2, SheetIndex = 0, Label = "mixed_sizes.pdf" });
        Assert.NotNull(landscape);
        var expectedLandscape = RasterPlanner.PlanPageDraw(841.89, 595.276, 100, 100, 2000, 3000, landscapeFill: true);
        Assert.Equal(90, expectedLandscape.Angle);
        Assert.Equal((expectedLandscape.RenderWidth, expectedLandscape.RenderHeight), (landscape!.Width, landscape.Height));
        Assert.Equal((827, 1169), (landscape.Width, landscape.Height));
        Assert.Equal((827, 1169), (landscape.DrawWidth, landscape.DrawHeight));
    }

    [Fact]
    public void Landscape_fill_disabled_keeps_landscape_page_untransposed()
    {
        var settings = Settings100 with { LandscapeFill = false };
        using var source = new RasterFrameSource(Fixture("mixed_sizes.pdf"), settings);
        using var frame = source.Render(new PrintSide { PageNumber = 2, SheetIndex = 0, Label = "mixed_sizes.pdf" });
        Assert.NotNull(frame);
        var expected = RasterPlanner.PlanPageDraw(841.89, 595.276, 100, 100, 2000, 3000, landscapeFill: false);
        Assert.Equal((expected.RenderWidth, expected.RenderHeight), (frame!.Width, frame.Height));
        Assert.Equal((1169, 827), (frame.Width, frame.Height));
    }

    [Fact]
    public void Frame_reports_coverage_measured_before_rotation_and_matches_unrotated_gray_surface()
    {
        var settings = new PrintRasterSettings
        {
            Dpi = 100,
            PrintableWidth = 2000,
            PrintableHeight = 3000,
            MonochromeDevice = true,
        };
        using var source = new RasterFrameSource(Fixture("mixed_sizes.pdf"), settings);
        using var frame = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0 });
        Assert.NotNull(frame);
        using var document = new PdfiumGrayDocument(Fixture("mixed_sizes.pdf"));
        using var upright = new PdfiumGraySurface(frame!.Width, frame.Height);
        document.RenderPage(0, upright, 0);
        Assert.Equal(upright.CoverageMilli(), frame.CoverageMilli);
        Assert.True(frame.CoverageMilli > 0);

        // 横页 + 竖纸：angle=90，最终竖版表面；覆盖率应等于旋转前横版位图（1169×827）的覆盖率。
        using var landscapeFrame = source.Render(new PrintSide { PageNumber = 2, SheetIndex = 0 });
        Assert.NotNull(landscapeFrame);
        Assert.Equal((827, 1169), (landscapeFrame!.Width, landscapeFrame.Height));
        using var landscapeSource = new PdfiumGraySurface(1169, 827);
        document.RenderPage(1, landscapeSource, 0);
        Assert.Equal(landscapeSource.CoverageMilli(), landscapeFrame.CoverageMilli);
        Assert.True(landscapeFrame.CoverageMilli > 0);

        // 第二趟 180° 旋转只改方向，不应改变旋转前覆盖率。
        using var rotated180 = source.Render(new PrintSide { PageNumber = 2, SheetIndex = 0, Rotation = PrintRotation.Rotate180 });
        Assert.Equal(landscapeFrame.CoverageMilli, rotated180!.CoverageMilli);
    }

    [Fact]
    public void Oversized_page_coverage_only_counts_visible_center_crop_box()
    {
        var settings = new PrintRasterSettings
        {
            Dpi = 100,
            PrintableWidth = 400,
            PrintableHeight = 600,
            MonochromeDevice = true,
            ScaleMode = RasterPlanner.ScalePercent,
            ScalePercent = 200,
        };
        using var source = new RasterFrameSource(Fixture("mixed_sizes.pdf"), settings);
        using var frame = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0 });
        Assert.NotNull(frame);
        Assert.Equal((1654, 2339), (frame!.Width, frame.Height));
        var box = InkCoverage.VisibleImageBox(frame.Width, frame.Height, frame.DrawWidth, frame.DrawHeight,
            settings.PrintableWidth, settings.PrintableHeight, rotated: false);
        Assert.Equal((627, 870, 1027, 1470), box);
        using var document = new PdfiumGrayDocument(Fixture("mixed_sizes.pdf"));
        using var full = new PdfiumGraySurface(1654, 2339);
        document.RenderPage(0, full, 0);
        Assert.Equal(full.CoverageMilliCore(box!.Value.Left, box.Value.Top, box.Value.Right, box.Value.Bottom), frame.CoverageMilli);
        Assert.NotEqual(full.CoverageMilli(), frame.CoverageMilli);
    }

    [Fact]
    public void Color_frame_coverage_matches_bgra_luminance_on_crop()
    {
        var settings = new PrintRasterSettings
        {
            Dpi = 100,
            PrintableWidth = 400,
            PrintableHeight = 600,
            MonochromeDevice = false,
            ScaleMode = RasterPlanner.ScalePercent,
            ScalePercent = 200,
        };
        using var source = new RasterFrameSource(Fixture("gray_table.pdf"), settings);
        using var frame = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0 });
        Assert.NotNull(frame);
        using var document = new PdfiumGrayDocument(Fixture("gray_table.pdf"));
        using var full = new PdfiumBgraSurface(frame!.Width, frame.Height);
        document.RenderPage(0, full, 0);
        var box = InkCoverage.VisibleImageBox(frame.Width, frame.Height, frame.DrawWidth, frame.DrawHeight,
            settings.PrintableWidth, settings.PrintableHeight, rotated: false)!.Value;
        Assert.Equal(full.CoverageMilliCore(box.Left, box.Top, box.Right, box.Bottom), frame.CoverageMilli);
        Assert.True(frame.CoverageMilli > 0);
    }

    [Fact]
    public void Rotated180_oversized_page_coverage_matches_pre_rotation_visible_crop()
    {
        var settings = new PrintRasterSettings
        {
            Dpi = 100,
            PrintableWidth = 400,
            PrintableHeight = 600,
            MonochromeDevice = true,
            ScaleMode = RasterPlanner.ScalePercent,
            ScalePercent = 200,
        };
        using var source = new RasterFrameSource(Fixture("gray_table.pdf"), settings);
        using var rotated = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0, Rotation = PrintRotation.Rotate180 });
        Assert.NotNull(rotated);
        var box = InkCoverage.VisibleImageBox(rotated!.Width, rotated.Height, rotated.DrawWidth, rotated.DrawHeight,
            settings.PrintableWidth, settings.PrintableHeight, rotated: false)!.Value;
        using var document = new PdfiumGrayDocument(Fixture("gray_table.pdf"));
        using var upright = new PdfiumGraySurface(rotated.Width, rotated.Height);
        document.RenderPage(0, upright, 0);
        var expected = upright.CoverageMilliCore(box.Left, box.Top, box.Right, box.Bottom);
        // PDFium 直接按 180° 渲染与“先渲染再转置”在抗锯齿边界可有最多 1‰ 舍入差。
        Assert.InRange(rotated.CoverageMilli!.Value, expected - 1, expected + 1);
        Assert.True(rotated.CoverageMilli > 0);
    }

    [Fact]
    public void Monochrome_gray_table_frame_uses_dithered_1bit_output_and_rotation_180_changes_bits()
    {
        var settings = new PrintRasterSettings
        {
            Dpi = 72,
            PrintableWidth = 2000,
            PrintableHeight = 3000,
            MonochromeDevice = true,
        };
        using var source = new RasterFrameSource(Fixture("mixed_sizes.pdf"), settings);
        using var upright = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0 });
        using var rotated = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0, Rotation = PrintRotation.Rotate180 });
        Assert.NotNull(upright);
        Assert.NotNull(rotated);
        Assert.Equal((upright!.Width, upright.Height), (rotated!.Width, rotated.Height));
        var a = new byte[upright.Stride * upright.Height];
        var b = new byte[rotated.Stride * rotated.Height];
        Marshal.Copy(upright.PixelPointer, a, 0, a.Length);
        Marshal.Copy(rotated.PixelPointer, b, 0, b.Length);
        Assert.NotEqual(SHA256.HashData(a), SHA256.HashData(b));
        Assert.NotEqual(IntPtr.Zero, rotated.PixelPointer);

        using var graySource = new RasterFrameSource(Fixture("gray_table.pdf"), settings);
        using var dithered = graySource.Render(new PrintSide { PageNumber = 1, SheetIndex = 0 });
        var bytes = new byte[dithered!.Stride * dithered.Height];
        Marshal.Copy(dithered.PixelPointer, bytes, 0, bytes.Length);
        var total = (long)dithered.Width * dithered.Height;
        var blackRate = (double)CountBlackBits(bytes, dithered.Width, dithered.Height) / total;
        Assert.InRange(blackRate, 0.015, 0.040); // 抖动保留灰底纹（硬阈值只有 ~0.4%）
    }

    [Fact]
    public void Color_device_renders_bgra_surface_with_white_background_and_alpha()
    {
        var settings = Settings100 with { MonochromeDevice = false };
        using var source = new RasterFrameSource(Fixture("mixed_sizes.pdf"), settings);
        using var frame = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0 });
        Assert.NotNull(frame);
        Assert.Equal(PrintBitmapFormat.Bgra32, frame!.Format);
        Assert.Equal(32, frame.BitsPerPixel);
        Assert.Equal(frame.Width * 4, frame.Stride);
        var bytes = new byte[frame.Stride * frame.Height];
        Marshal.Copy(frame.PixelPointer, bytes, 0, bytes.Length);
        Assert.Contains((byte)0xFF, bytes);
        Assert.Contains(bytes, x => x != 0xFF); // 有内容
        // 角落白底不透明（BGRA = FF FF FF FF）
        Assert.Equal(0xFF, bytes[3]);
        Assert.Equal(0xFF, bytes[2]);
        Assert.Equal(0xFF, bytes[1]);
        Assert.Equal(0xFF, bytes[0]);
        var ptr = frame.PixelPointer;
        frame.Dispose();
        Assert.Equal(IntPtr.Zero, frame.PixelPointer);
        Assert.True(frame.IsDisposed);
    }

    [Fact]
    public void Orchestrator_with_frame_provider_hands_native_pointer_to_backend_and_disposes_each_frame()
    {
        var settings = new PrintRasterSettings
        {
            Dpi = 72,
            PrintableWidth = 2000,
            PrintableHeight = 3000,
            MonochromeDevice = true,
        };
        using var source = new RasterFrameSource(Fixture("mixed_sizes.pdf"), settings);
        var created = new List<RenderedPrintFrame>();
        var backend = new CapturingBackend();
        var job = new PrintJobSpec { JobName = "native-frame-job", PrinterName = "fake", SplitAllowed = false, ChunkPauseMs = 0 };
        var sides = new[]
        {
            new PrintSide { PageNumber = 1, SheetIndex = 0, Label = "mixed_sizes.pdf" },
            new PrintSide { PageNumber = null, SheetIndex = 1, Label = "mixed_sizes.pdf" },
            new PrintSide { PageNumber = 2, SheetIndex = 2, Label = "mixed_sizes.pdf" },
        };
        var result = ChunkedPrintOrchestrator.Execute(backend, job, sides, side =>
        {
            var frame = source.Render(side);
            if (frame is not null)
            {
                created.Add(frame);
            }

            return frame;
        });
        Assert.Equal(3, result.PagesSent);
        Assert.Equal(2, created.Count);
        Assert.All(created, f => Assert.True(f.IsDisposed));
        Assert.Equal(3, backend.Commands.Count);
        Assert.NotEqual(IntPtr.Zero, backend.Commands[0].PixelPointer);
        Assert.Equal(IntPtr.Zero, backend.Commands[1].PixelPointer);
        Assert.True(backend.Commands[1].Side.BlankPlaceholder);
        Assert.NotEqual(IntPtr.Zero, backend.Commands[2].PixelPointer);
        Assert.Equal(PrintBitmapFormat.Mono1, backend.Commands[0].BitmapFormat);
        Assert.Equal(76, backend.Commands[0].Stride); // Mono1Stride(595) = ((595+31)/32)*4
        Assert.Equal(595, backend.Commands[0].DrawWidth);
        Assert.Equal(842, backend.Commands[0].DrawHeight);
        Assert.Equal(595, backend.Commands[0].Side.PixelWidth);
        Assert.Equal(842, backend.Commands[0].Side.PixelHeight);
        Assert.Equal(842, backend.Commands[2].Side.PixelHeight); // 横页转 90° 后仍 595×842
        Assert.Equal(new[] { true, false, true }, backend.PixelReadable); // 空白占位页无位图，由后端 StartPage/EndPage 占槽
        Assert.Equal(0, backend.AbortCount);
        Assert.Equal(created[0].CoverageMilli, backend.Commands[0].Side.CoverageMilli);
        Assert.Equal(created[1].CoverageMilli, backend.Commands[2].Side.CoverageMilli);
        Assert.NotNull(backend.Commands[0].Side.CoverageMilli);
    }

    [Fact]
    public void Missing_or_disposed_frame_fails_closed_before_printing_that_side()
    {
        var backend = new CapturingBackend();
        var job = new PrintJobSpec { JobName = "missing-frame", PrinterName = "fake", SplitAllowed = false };
        var sides = new[] { new PrintSide { PageNumber = 1, SheetIndex = 0, Label = "x.pdf" } };
        var ex = Assert.Throws<PrintBackendException>(() =>
            ChunkedPrintOrchestrator.Execute(backend, job, sides, _ => null));
        Assert.Equal(PrintErrorCodes.RenderFailed, ex.Code);
        Assert.Empty(backend.Commands);
        Assert.Equal(1, backend.AbortCount);

        var disposedFrame = new RenderedPrintFrame((IntPtr)1, 10, 10, 8, 1, PrintBitmapFormat.Mono1, 10, 10);
        disposedFrame.Dispose();
        var ex2 = Assert.Throws<PrintBackendException>(() =>
            ChunkedPrintOrchestrator.Execute(new CapturingBackend(), job, sides, _ => disposedFrame));
        Assert.Equal(PrintErrorCodes.RenderFailed, ex2.Code);
    }

    [Fact]
    public void Invalid_settings_pages_rotation_and_disposed_source_fail_explicitly()
    {
        Assert.Throws<FileNotFoundException>(() => new RasterFrameSource(Fixture("missing.pdf")));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RasterFrameSource(Fixture("mixed_sizes.pdf"), Settings100 with { Dpi = 10 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RasterFrameSource(Fixture("mixed_sizes.pdf"), Settings100 with { PrintableWidth = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RasterFrameSource(Fixture("mixed_sizes.pdf"), Settings100 with { DpiCap = -1 }));
        var source = new RasterFrameSource(Fixture("mixed_sizes.pdf"), Settings100);
        var range = Assert.Throws<PrintBackendException>(() => source.Render(new PrintSide { PageNumber = 4, SheetIndex = 0 }));
        Assert.Equal(PrintErrorCodes.RenderFailed, range.Code);
        var rotation = Assert.Throws<PrintBackendException>(() =>
            source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0, Rotation = PrintRotation.Rotate90 }));
        Assert.Equal(PrintErrorCodes.RenderFailed, rotation.Code);
        source.Dispose();
        Assert.Throws<ObjectDisposedException>(() => source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0 }));
    }

    private static long CountBlackBits(byte[] mono, int width, int height)
    {
        long whiteBits = 0;
        foreach (var b in mono)
        {
            whiteBits += BitOperations.PopCount(b);
        }

        var stride = PdfiumGraySurface.Mono1Stride(width);
        var paddingPerRow = stride * 8 - width;
        var whiteInPixels = whiteBits - (long)paddingPerRow * height;
        return (long)width * height - whiteInPixels;
    }

    [Fact]
    public void Hundred_pages_600dpi_releases_every_frame_and_keeps_managed_heap_flat()
    {
        var settings = new PrintRasterSettings
        {
            Dpi = 600,
            PrintableWidth = 4960,
            PrintableHeight = 7015,
            MonochromeDevice = true,
        };
        using var source = new RasterFrameSource(Fixture("hundred_pages.pdf"), settings);
        Assert.Equal(100, source.PageCount);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var baseline = GC.GetTotalMemory(true);
        var maxManaged = baseline;
        for (var page = 1; page <= 100; page++)
        {
            var frame = source.Render(new PrintSide { PageNumber = page, SheetIndex = (page - 1) / 2, Label = "hundred_pages.pdf" });
            Assert.NotNull(frame);
            using (frame)
            {
                Assert.Equal(PrintBitmapFormat.Mono1, frame!.Format);
                Assert.Equal(1, frame.BitsPerPixel);
                Assert.Equal(PdfiumGraySurface.Mono1Stride(frame.Width), frame.Stride);
                Assert.InRange(frame.Width, 1, 4960);
                Assert.InRange(frame.Height, 1, 7015);
                Assert.NotEqual(IntPtr.Zero, frame.PixelPointer);
                if (page == 1 || page == 100)
                {
                    _ = Marshal.ReadByte(frame.PixelPointer);
                }
            }

            Assert.True(frame!.IsDisposed);
            Assert.Equal(IntPtr.Zero, frame.PixelPointer);
            if (page % 10 == 0)
            {
                maxManaged = Math.Max(maxManaged, GC.GetTotalMemory(false));
            }
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var end = GC.GetTotalMemory(true);
        Assert.True(end - baseline < 8L * 1024 * 1024, $"100 页后托管堆增长 {end - baseline} 字节");
        Assert.True(maxManaged - baseline < 16L * 1024 * 1024, $"过程中托管堆峰值增长 {maxManaged - baseline} 字节");
    }

    private sealed class CapturingBackend : IPrintBackend
    {
        public string Name => "capturing";
        public bool RecordOnly => false;
        public List<PrintPageCommand> Commands { get; } = new();
        public List<bool> PixelReadable { get; } = new();
        public int AbortCount { get; private set; }

        public void BeginJob(PrintJobSpec job) { }
        public void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job) { }

        public void PrintPage(PrintPageCommand page, PrintJobSpec job)
        {
            var readable = false;
            if (page.PixelPointer != IntPtr.Zero)
            {
                _ = Marshal.ReadByte(page.PixelPointer);
                readable = true;
            }

            Commands.Add(page);
            PixelReadable.Add(readable);
        }

        public void EndChunk(PrintChunkPlan chunk, PrintJobSpec job) { }
        public DrainResult WaitChunkDrained(PrintChunkPlan chunk, PrintJobSpec job, CancellationToken cancellationToken) => DrainResult.DrainedNow();
        public void EndJob(PrintJobSpec job) { }
        public void AbortJob(PrintJobSpec job, string reason) => AbortCount++;
        public void Dispose() { }
    }
}
