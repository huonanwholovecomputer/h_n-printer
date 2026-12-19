using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Hn.Raster.Tests;

/// <summary>P1-02b 原生灰度渲染/1bit/对象判定/复用表面测试（固定夹具，期望值来自 P1-00 Spike 与 PyMuPDF oracle）。</summary>
public class PdfiumGrayRendererTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public void Mixed_sizes_page0_renders_floor_pixels_and_rotates_histogram_preserving()
    {
        using var doc = new PdfiumGrayDocument(Fixture("mixed_sizes.pdf"));
        Assert.Equal(3, doc.PageCount);
        Assert.True(doc.TryGetPageSize(0, out var w, out var h));
        Assert.Equal(595.276f, w, 2);
        Assert.Equal(841.89f, h, 2);
        var width = (int)Math.Floor(w * 600.0 / 72.0);
        var height = (int)Math.Floor(h * 600.0 / 72.0);
        Assert.Equal((4960, 7015), (width, height));
        using var surface = new PdfiumGraySurface(width, height);
        Assert.Equal(4960, surface.Stride);
        Assert.Equal(34_794_400, surface.BufferBytes);
        var ms = doc.RenderPage(0, surface);
        Assert.True(ms < 10_000, $"渲染过慢：{ms}ms");
        Assert.True(surface.CoverageMilli() > 0);

        using var quad = new PdfiumGrayDocument(Fixture("rotation_quadrants.pdf"));
        using var upright = new PdfiumGraySurface(833, 833);
        using var rotated = new PdfiumGraySurface(833, 833);
        quad.RenderPage(0, upright, 0);
        quad.RenderPage(0, rotated, 180);
        // 页面 100pt 方块：左上纯黑、右下深灰；180° 后互换。
        Assert.True(upright[100, 100] < 10, $"upright top-left={upright[100, 100]}");
        Assert.True(upright[733, 733] is > 40 and < 60, $"upright bottom-right={upright[733, 733]}");
        Assert.True(rotated[733, 733] < 10, $"rotated bottom-right={rotated[733, 733]}");
        Assert.True(rotated[100, 100] is > 40 and < 60, $"rotated top-left={rotated[100, 100]}");
    }

    [Fact]
    public void Pure_black_text_page_is_hard_threshold_no_dither_and_matches_spike_metrics()
    {
        using var doc = new PdfiumGrayDocument(Fixture("hundred_pages.pdf"));
        using var surface = new PdfiumGraySurface(4960, 7015);
        doc.RenderPage(0, surface);
        var summary = doc.InspectObjects(0);
        Assert.False(summary.NeedsDither);
        Assert.Equal(13, summary.TextCount);
        Assert.Equal(0, summary.ImageCount);
        var coverage = surface.CoverageMilli();
        Assert.InRange(coverage, 20, 22); // Spike/oracle: 21
        var total = (long)surface.Width * surface.Height;
        var hardPct = 100.0 * surface.CountHardThresholdBlack() / total;
        Assert.InRange(hardPct, 2.0, 2.25); // Spike 2.128 / oracle 2.136
    }

    [Fact]
    public void Gray_table_needs_dither_and_dither_preserves_midtones_with_matching_bit_packing()
    {
        using var doc = new PdfiumGrayDocument(Fixture("gray_table.pdf"));
        using var surface = new PdfiumGraySurface(4960, 7015);
        doc.RenderPage(0, surface);
        var summary = doc.InspectObjects(0);
        Assert.True(summary.NeedsDither);
        Assert.True(summary.NonBlackText && summary.NonBlackFill && summary.NonBlackStroke);
        Assert.InRange(surface.CoverageMilli(), 26, 29); // Spike 27 / oracle 28
        var total = (long)surface.Width * surface.Height;
        var hard = surface.CountHardThresholdBlack();
        var dithered = surface.CountDitheredBlack();
        Assert.InRange(100.0 * hard / total, 0.40, 0.45);
        Assert.InRange(100.0 * dithered / total, 2.4, 2.8); // Spike 2.622
        Assert.True(dithered > hard * 4, "抖动应把灰底纹/灰字保留为黑点，而不是只留纯黑文字");

        var stride = PdfiumGraySurface.Mono1Stride(surface.Width);
        var mono = new byte[stride * surface.Height];
        var packedDither = surface.QuantizeDitherToMono1(mono);
        Assert.Equal(dithered, packedDither);
        Assert.Equal(dithered, BlackBits(mono, surface.Width, surface.Height));
        var packedHard = surface.QuantizeHardToMono1(mono);
        Assert.Equal(hard, packedHard);
        Assert.Equal(hard, BlackBits(mono, surface.Width, surface.Height));
    }

    [Fact]
    public void Color_text_and_image_pages_are_classified_non_black_and_dither_metrics_match_spike()
    {
        using var colorDoc = new PdfiumGrayDocument(Fixture("color_text.pdf"));
        using var colorSurface = new PdfiumGraySurface(4960, 7015);
        colorDoc.RenderPage(0, colorSurface);
        var colorSummary = colorDoc.InspectObjects(0);
        Assert.True(colorSummary.NeedsDither);
        Assert.True(colorSummary.NonBlackText);
        Assert.InRange(colorSurface.CoverageMilli(), 0, 2);

        using var imageDoc = new PdfiumGrayDocument(Fixture("image_page.pdf"));
        using var imageSurface = new PdfiumGraySurface(4960, 7015);
        imageDoc.RenderPage(0, imageSurface);
        var imageSummary = imageDoc.InspectObjects(0);
        Assert.True(imageSummary.NeedsDither);
        Assert.Equal(1, imageSummary.ImageCount);
        Assert.InRange(imageSurface.CoverageMilli(), 179, 183); // Spike 181
        var total = (long)imageSurface.Width * imageSurface.Height;
        Assert.InRange(100.0 * imageSurface.CountHardThresholdBlack() / total, 19.1, 19.3); // 19.195
        Assert.InRange(100.0 * imageSurface.CountDitheredBlack() / total, 17.9, 18.3); // 18.097
    }

    [Fact]
    public void Form_xobject_children_are_scanned_recursively_for_nonblack_fill()
    {
        using var doc = new PdfiumGrayDocument(Fixture("form_xobject_gray.pdf"));
        var summary = doc.InspectObjects(0);
        Assert.Equal(1, summary.Count); // 页面顶层只有 Form XObject
        Assert.True(summary.FormCount >= 1, $"应识别到 Form，实际 {summary.FormCount}");
        Assert.True(summary.PathCount >= 1, "应递归统计 Form 内路径");
        Assert.True(summary.NonBlackFill, "Form 内灰填充应被判定为非黑填充");
        Assert.True(summary.NeedsDither, "Form 内灰填充必须触发整页抖动");
    }

    [Fact]
    public void White_and_transparent_fills_do_not_trigger_dither_while_gray_fill_does()
    {
        using (var whiteDoc = new PdfiumGrayDocument(Fixture("white_transparent_fills.pdf")))
        {
            var summary = whiteDoc.InspectObjects(0);
            Assert.False(summary.NonBlackFill, "白底/透明填充不应被当成非黑填充");
            Assert.False(summary.NonBlackStroke);
            Assert.False(summary.NonBlackText);
            Assert.False(summary.NeedsDither, "仅白底/透明填充 + 黑色文字应走硬阈值，不抖动");
            using var surface = new PdfiumGraySurface(250, 333);
            whiteDoc.RenderPage(0, surface);
            Assert.True(surface.CoverageMilli() > 0, "黑色文字仍应有墨迹");
        }

        using var grayDoc = new PdfiumGrayDocument(Fixture("gray_table.pdf"));
        Assert.True(grayDoc.InspectObjects(0).NeedsDither, "真实灰填充仍必须触发抖动（对照）");
    }

    [Fact]
    public void Print_render_flags_include_fpdf_printing_and_annot()
    {
        Assert.Equal(0x800, PdfiumNative.FpdfPrinting);
        Assert.Equal(0x801, PdfiumNative.PrintRenderFlags);
        Assert.True((PdfiumNative.PrintRenderFlags & PdfiumNative.FpdfPrinting) != 0);
    }

    [Fact]
    public void Cad_zero_width_hairline_is_detected_and_renders_continuous_under_hard_threshold()
    {
        using var doc = new PdfiumGrayDocument(Fixture("cad_zero_width_lines.pdf"));
        using var surface = new PdfiumGraySurface(9921, 7015);
        doc.RenderPage(0, surface);
        var summary = doc.InspectObjects(0);
        Assert.False(summary.NeedsDither);
        Assert.Equal(1, summary.HairlineZeroWidthStrokes);
        var total = (long)surface.Width * surface.Height;
        Assert.InRange(100.0 * surface.CountHardThresholdBlack() / total, 11.1, 11.6); // Spike 11.380
        Assert.InRange(surface.CoverageMilli(), 105, 118); // Spike 111
        var rows = 0;
        var withInk = 0;
        for (var y = 334; y < 6666; y++)
        {
            rows++;
            for (var x = 322; x <= 345; x++)
            {
                if (surface[x, y] < PdfiumGraySurface.MonoThreshold)
                {
                    withInk++;
                    break;
                }
            }
        }

        Assert.Equal(1.0, (double)withInk / rows, 3);
        // 非 4 字节对齐宽度：Mono1Stride 必须 4 字节对齐
        Assert.Equal(1244, PdfiumGraySurface.Mono1Stride(9921));
    }

    [Fact]
    public void Coverage_box_clips_and_counts_only_region()
    {
        using var doc = new PdfiumGrayDocument(Fixture("mixed_sizes.pdf"));
        using var surface = new PdfiumGraySurface(4960, 7015);
        doc.RenderPage(0, surface);
        var full = surface.CoverageMilli();
        var topBand = surface.CoverageMilliCore(0, 0, 4960, 800);
        var blank = surface.CoverageMilliCore(4000, 6000, 4900, 6900);
        Assert.True(topBand > full, $"topBand={topBand} full={full}");
        Assert.Equal(0, blank);
        Assert.Equal(0, surface.CoverageMilliCore(10, 10, 5, 5));
        Assert.Equal(0, surface.CoverageMilliCore(-50, -50, -1, -1));
        // 区域裁到画布外与裁到边界等价
        Assert.Equal(topBand, surface.CoverageMilliCore(0, 0, 99999, 800));
    }

    [Fact]
    public void Hundred_pages_reuse_one_surface_without_large_managed_allocations()
    {
        using var doc = new PdfiumGrayDocument(Fixture("hundred_pages.pdf"));
        Assert.Equal(100, doc.PageCount);
        using var surface = new PdfiumGraySurface(4960, 7015);
        for (var warm = 0; warm < 3; warm++)
        {
            doc.RenderPage(warm, surface);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var before = GC.GetTotalMemory(true);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 100; i++)
        {
            doc.RenderPage(i, surface);
            _ = surface.CoverageMilliCore(0, 0, 1, 1);
        }

        sw.Stop();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var after = GC.GetTotalMemory(true);
        Assert.True(sw.ElapsedMilliseconds < 60_000, $"100 页 600dpi 太慢：{sw.ElapsedMilliseconds}ms");
        Assert.True(allocated < 4 * 1024 * 1024, $"100 页托管分配过大：{allocated} B");
        Assert.True(after - before < 8 * 1024 * 1024, $"托管堆增长过大：{after - before} B");
    }

    [Fact]
    public void Inspect_objects_and_document_close_are_per_page_and_safe_for_out_of_range()
    {
        using var doc = new PdfiumGrayDocument(Fixture("mixed_sizes.pdf"));
        Assert.ThrowsAny<Exception>(() => doc.RenderPage(-1, new PdfiumGraySurface(10, 10)));
        Assert.ThrowsAny<Exception>(() => doc.InspectObjects(3));
        using var tiny = new PdfiumGraySurface(10, 10);
        Assert.Throws<ArgumentOutOfRangeException>(() => doc.RenderPage(0, tiny, 45));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfiumGraySurface(0, 10));
    }

    private static long BlackBits(byte[] mono, int width, int height)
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
    public void Unmanaged_pointer_quantization_matches_span_path_for_hard_and_dither()
    {
        using var doc = new PdfiumGrayDocument(Fixture("gray_table.pdf"));
        using var surface = new PdfiumGraySurface(4960, 7015);
        doc.RenderPage(0, surface);
        var stride = PdfiumGraySurface.Mono1Stride(surface.Width);
        var bytes = stride * surface.Height;
        var heap = Marshal.AllocHGlobal(bytes);
        try
        {
            var hardCount = surface.QuantizeHardToMono1(heap, stride);
            Assert.Equal(surface.CountHardThresholdBlack(), hardCount);
            var managedHard = new byte[bytes];
            Assert.Equal(hardCount, surface.QuantizeHardToMono1(managedHard));
            var unmanagedHard = new byte[bytes];
            Marshal.Copy(heap, unmanagedHard, 0, bytes);
            Assert.Equal(managedHard, unmanagedHard);

            var ditherCount = surface.QuantizeDitherToMono1(heap, stride);
            Assert.Equal(surface.CountDitheredBlack(), ditherCount);
            var managedDither = new byte[bytes];
            Assert.Equal(ditherCount, surface.QuantizeDitherToMono1(managedDither));
            var unmanagedDither = new byte[bytes];
            Marshal.Copy(heap, unmanagedDither, 0, bytes);
            Assert.Equal(managedDither, unmanagedDither);
        }
        finally
        {
            Marshal.FreeHGlobal(heap);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => surface.QuantizeHardToMono1(heap, stride - 1));
        Assert.Throws<ArgumentNullException>(() => surface.QuantizeHardToMono1(IntPtr.Zero, stride));
    }
}
