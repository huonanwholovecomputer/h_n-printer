using System.Security.Cryptography;
using Hn.Printing.ShadowRun;

namespace Hn.Printing.Tests;

public class ShadowRunTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    [Fact]
    public void Manual_two_pass_records_slots_rotation_renders_and_never_prints()
    {
        var pdf = Fixture("mixed_sizes.pdf");
        var beforeBytes = File.ReadAllBytes(pdf);
        var beforeMtime = File.GetLastWriteTimeUtc(pdf);
        var manifest = RecordOnlyShadowRunner.Run(new ShadowRunOptions
        {
            PdfPath = pdf,
            Pages = new[] { 1, 2, 3 },
            Copies = 2,
            Dpi = 100,
            Mode = ShadowPrintMode.ManualTwoPass,
        });

        Assert.Equal(3, manifest.PageCount);
        Assert.Equal(4, manifest.SheetCount);
        Assert.Equal(8, manifest.Slots.Count);
        Assert.Equal(0, manifest.BlankSlotsFirst);
        Assert.Equal(2, manifest.BlankSlotsSecond);
        Assert.Equal(new[] { 1, 3, 1, 3 }, manifest.Slots.Take(4).Select(s => s.Page ?? -1));
        Assert.Equal(new int?[] { null, 2, null, 2 }, manifest.Slots.Skip(4).Select(s => s.Page));
        Assert.Equal(new[] { 0, 1, 2, 3 }, manifest.Slots.Take(4).Select(s => s.Sheet));
        Assert.Equal(new[] { 3, 2, 1, 0 }, manifest.Slots.Skip(4).Select(s => s.Sheet));
        Assert.Equal(new[] { 1, 1, 1, 1, 2, 2, 2, 2 }, manifest.Slots.Select(s => s.Pass));
        Assert.All(manifest.Slots.Take(4), s => Assert.False(s.Rotated));
        Assert.All(manifest.Slots.Skip(4), s => Assert.True(s.Rotated));
        Assert.Equal(new[] { 0, 0, 0, 0, 180, 180, 180, 180 }, manifest.Slots.Select(s => s.RotationDegrees));
        Assert.Equal(6, manifest.RenderedFiles);
        Assert.Equal(3, manifest.UniquePagesRendered);
        Assert.False(manifest.PrintAttempted);
        Assert.Equal("record-only", manifest.Backend);
        Assert.Equal("manual", manifest.Mode);
        Assert.Single(manifest.Chunks);
        Assert.Equal((0, 8), (manifest.Chunks[0].StartSide, manifest.Chunks[0].EndSide));

        var first = manifest.Slots[0];
        Assert.Equal(826, first.PixelWidth); // floor(595.276 × 100 / 72)
        Assert.Equal(1169, first.PixelHeight);
        Assert.NotNull(first.CoverageMilli);
        Assert.True(first.CoverageMilli >= 0);
        Assert.NotNull(first.Sha256);
        Assert.Equal(64, first.Sha256!.Length);
        var landscape = manifest.Slots.First(s => s.Page == 2);
        Assert.Equal(1169, landscape.PixelWidth); // floor(841.89 × 100 / 72)
        Assert.Equal(826, landscape.PixelHeight);
        var small = manifest.Slots.First(s => s.Page == 3);
        Assert.Equal(555, small.PixelWidth); // floor(400 × 100 / 72)
        Assert.Equal(833, small.PixelHeight);
        // 重复份复用同页渲染度量
        Assert.Equal(first.Sha256, manifest.Slots[2].Sha256);
        Assert.Equal(first.CoverageMilli, manifest.Slots[2].CoverageMilli);
        // 空白占位不计覆盖率也不渲染
        foreach (var blank in manifest.Slots.Where(s => s.Page is null))
        {
            Assert.Null(blank.PixelWidth);
            Assert.Null(blank.CoverageMilli);
            Assert.Null(blank.Sha256);
            Assert.Null(blank.NeedsDither);
            Assert.Null(blank.ColorMode);
            Assert.Null(blank.File);
        }

        Assert.Equal(beforeBytes, File.ReadAllBytes(pdf));
        Assert.Equal(beforeMtime, File.GetLastWriteTimeUtc(pdf));
    }

    [Fact]
    public void Manual_even_first_no_reverse_no_rotate_matches_plan_order()
    {
        var manifest = RecordOnlyShadowRunner.Run(new ShadowRunOptions
        {
            PdfPath = Fixture("mixed_sizes.pdf"),
            Pages = new[] { 1, 2, 3 },
            Dpi = 72,
            First = "even",
            ReverseSecond = false,
            SecondRotate180 = false,
            Mode = ShadowPrintMode.ManualTwoPass,
        });
        Assert.Equal(2, manifest.SheetCount);
        Assert.Equal(4, manifest.Slots.Count);
        Assert.Equal(new int?[] { 2, null }, manifest.Slots.Take(2).Select(s => s.Page));
        Assert.Equal(new int?[] { 1, 3 }, manifest.Slots.Skip(2).Select(s => s.Page));
        Assert.Equal(1, manifest.BlankSlotsFirst);
        Assert.Equal(0, manifest.BlankSlotsSecond);
        Assert.All(manifest.Slots, s => Assert.False(s.Rotated));
        Assert.Equal("even", manifest.First);
        Assert.False(manifest.ReverseSecond);
        Assert.False(manifest.SecondRotate180);
        Assert.Equal(3, manifest.UniquePagesRendered);
    }

    [Fact]
    public void Gray_table_measurement_reports_dither_choice_and_color_device_uses_rgb()
    {
        var mono = RecordOnlyShadowRunner.MeasurePages(Fixture("gray_table.pdf"), new[] { 1 }, 150, monochromeDevice: true);
        var single = Assert.Single(mono);
        Assert.True(single.NeedsDither);
        Assert.Equal(nameof(MonochromeRenderChoice.GrayDitherMono1), single.ColorMode);
        Assert.InRange(single.CoverageMilli, 20, 35);
        Assert.Equal(64, single.Sha256.Length);
        Assert.Equal(1240, single.Width); // floor(595.276*150/72)
        Assert.Equal(1753, single.Height);

        var color = Assert.Single(RecordOnlyShadowRunner.MeasurePages(Fixture("gray_table.pdf"), new[] { 1 }, 150, monochromeDevice: false));
        Assert.Equal(nameof(MonochromeRenderChoice.ColorRgb), color.ColorMode);
        Assert.Equal(single.Sha256, color.Sha256); // 灰度度量与设备颜色无关

        // 纯黑文字页：夹具 hundred_pages 第 1 页不抖动
        var plain = Assert.Single(RecordOnlyShadowRunner.MeasurePages(Fixture("hundred_pages.pdf"), new[] { 1 }, 100, monochromeDevice: true));
        Assert.False(plain.NeedsDither);
        Assert.Equal(nameof(MonochromeRenderChoice.GrayHardMono1), plain.ColorMode);
    }

    [Fact]
    public void Auto_duplex_61_sides_splits_into_two_chunks_and_records_every_side()
    {
        var manifest = RecordOnlyShadowRunner.Run(new ShadowRunOptions
        {
            PdfPath = Fixture("hundred_pages.pdf"),
            Pages = Enumerable.Range(1, 61).ToArray(),
            Copies = 1,
            Dpi = 50,
            Mode = ShadowPrintMode.AutoDuplex,
            MonochromeDevice = true,
        });
        Assert.Equal(61, manifest.Slots.Count);
        Assert.Equal(31, manifest.SheetCount);
        Assert.Equal(61, manifest.RenderedFiles);
        Assert.Equal(61, manifest.UniquePagesRendered);
        Assert.Equal(2, manifest.Chunks.Count);
        Assert.Equal((0, 40), (manifest.Chunks[0].StartSide, manifest.Chunks[0].EndSide));
        Assert.Equal((40, 61), (manifest.Chunks[1].StartSide, manifest.Chunks[1].EndSide));
        Assert.All(manifest.Slots, s => Assert.Equal(1, s.Pass));
        Assert.All(manifest.Slots, s => Assert.False(s.Rotated));
        Assert.Equal(0, manifest.Slots[0].Sheet);
        Assert.Equal(30, manifest.Slots[60].Sheet);
        Assert.Equal("auto", manifest.Mode);
        Assert.False(manifest.PrintAttempted);
    }

    [Fact]
    public void Auto_duplex_copies_with_odd_pages_inserts_blank_separator_between_copies_only()
    {
        var manifest = RecordOnlyShadowRunner.Run(new ShadowRunOptions
        {
            PdfPath = Fixture("mixed_sizes.pdf"),
            Pages = new[] { 1, 2, 3 },
            Copies = 2,
            Dpi = 40,
            Mode = ShadowPrintMode.AutoDuplex,
        });
        Assert.Equal(new int?[] { 1, 2, 3, null, 1, 2, 3 }, manifest.Slots.Select(s => s.Page));
        Assert.Equal(new[] { 0, 0, 1, 1, 2, 2, 3 }, manifest.Slots.Select(s => s.Sheet));
        Assert.Equal(4, manifest.SheetCount);
        Assert.Equal(1, manifest.BlankSlotsFirst);
        Assert.Equal(6, manifest.RenderedFiles);
        Assert.Equal(3, manifest.UniquePagesRendered);
        Assert.Null(manifest.Slots[3].Sha256);
        Assert.Equal(0, manifest.Slots[4].RotationDegrees);
    }

    [Fact]
    public void Simplex_records_one_sheet_per_page_per_copy_without_separator()
    {
        var manifest = RecordOnlyShadowRunner.Run(new ShadowRunOptions
        {
            PdfPath = Fixture("mixed_sizes.pdf"),
            Pages = new[] { 1, 3 },
            Copies = 2,
            Dpi = 40,
            Mode = ShadowPrintMode.Simplex,
            SplitAllowed = false,
        });
        Assert.Equal(new int?[] { 1, 3, 1, 3 }, manifest.Slots.Select(s => s.Page));
        Assert.Equal(new[] { 0, 1, 2, 3 }, manifest.Slots.Select(s => s.Sheet));
        Assert.Equal(4, manifest.SheetCount);
        Assert.Equal(0, manifest.BlankSlotsFirst);
        Assert.Equal(4, manifest.RenderedFiles);
        Assert.Equal(2, manifest.UniquePagesRendered);
        Assert.Equal("simplex", manifest.Mode);
        Assert.All(manifest.Slots, s => Assert.Equal(1, s.Pass));
    }

    [Fact]
    public void Invalid_inputs_fail_fast_without_touching_printer()
    {
        var pdf = Fixture("mixed_sizes.pdf");
        Assert.Throws<FileNotFoundException>(() => RecordOnlyShadowRunner.Run(new ShadowRunOptions { PdfPath = pdf + ".missing" }));
        Assert.ThrowsAny<ArgumentException>(() => RecordOnlyShadowRunner.Run(new ShadowRunOptions { PdfPath = pdf, Pages = Array.Empty<int>() }));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordOnlyShadowRunner.Run(new ShadowRunOptions { PdfPath = pdf, Pages = new[] { 0 } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordOnlyShadowRunner.Run(new ShadowRunOptions { PdfPath = pdf, Pages = new[] { 4 } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordOnlyShadowRunner.Run(new ShadowRunOptions { PdfPath = pdf, Pages = new[] { 1 }, Dpi = 10 }));
        Assert.Throws<ArgumentException>(() => RecordOnlyShadowRunner.Run(new ShadowRunOptions
        {
            PdfPath = pdf, Pages = new[] { 1 }, Mode = ShadowPrintMode.ManualTwoPass, First = "sideways",
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordOnlyShadowRunner.Run(new ShadowRunOptions
        {
            PdfPath = pdf, Pages = new[] { 1 }, ChunkSides = -1,
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordOnlyShadowRunner.Run(new ShadowRunOptions
        {
            PdfPath = pdf, Pages = new[] { 1 }, Copies = 0,
        }));
    }
}
