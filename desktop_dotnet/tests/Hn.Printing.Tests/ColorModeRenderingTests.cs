using System.Numerics;
using System.Runtime.InteropServices;
using Hn.Core.Printing;
using Hn.Printing.Win32;
using Hn.Raster;

namespace Hn.Printing.Tests;

public class ColorModeRenderingTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static byte[] ReadFrame(RenderedPrintFrame frame)
    {
        var bytes = new byte[frame.Stride * frame.Height];
        Marshal.Copy(frame.PixelPointer, bytes, 0, bytes.Length);
        return bytes;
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
    public void Color_device_grayscale_is_achromatic_bw_is_mono1_and_color_has_chromatic_pixels()
    {
        var settings = new PrintRasterSettings
        {
            Dpi = 100,
            PrintableWidth = 2000,
            PrintableHeight = 3000,
            MonochromeDevice = false,
        };
        Assert.Equal(ColorModes.Grayscale, settings.ColorMode);
        using var source = new RasterFrameSource(Fixture("color_text.pdf"), settings);

        // grayscale on color device：BGRA32 容器但所有像素 R=G=B（无彩）。
        using (var grayFrame = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0, ColorMode = ColorModes.Grayscale }))
        {
            Assert.NotNull(grayFrame);
            Assert.Equal(PrintBitmapFormat.Bgra32, grayFrame!.Format);
            Assert.Equal(32, grayFrame.BitsPerPixel);
            var bytes = ReadFrame(grayFrame);
            var nonWhite = 0;
            for (var i = 0; i < bytes.Length; i += 4)
            {
                Assert.Equal(bytes[i], bytes[i + 1]);
                Assert.Equal(bytes[i + 1], bytes[i + 2]);
                if (bytes[i] < 250) nonWhite++;
            }

            Assert.True(nonWhite > 10, "红色文字转灰度后仍应有非白像素");
        }

        // color on color device：BGRA32 且存在有彩像素（R/G/B 不全相等）。
        using (var colorFrame = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0, ColorMode = ColorModes.Color }))
        {
            Assert.NotNull(colorFrame);
            Assert.Equal(PrintBitmapFormat.Bgra32, colorFrame!.Format);
            Assert.Equal(32, colorFrame.BitsPerPixel);
            var bytes = ReadFrame(colorFrame);
            var chromatic = 0;
            for (var i = 0; i < bytes.Length; i += 4)
            {
                if (Math.Abs(bytes[i] - bytes[i + 1]) > 20 || Math.Abs(bytes[i + 1] - bytes[i + 2]) > 20) chromatic++;
            }

            Assert.True(chromatic > 10, "红色文字 RGB 渲染应存在彩色像素");
        }

        // bw on color device：强制硬阈值 1bit Mono1。
        using (var bwFrame = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0, ColorMode = ColorModes.Bw }))
        {
            Assert.NotNull(bwFrame);
            Assert.Equal(PrintBitmapFormat.Mono1, bwFrame!.Format);
            Assert.Equal(1, bwFrame.BitsPerPixel);
            Assert.Equal(PdfiumGraySurface.Mono1Stride(bwFrame.Width), bwFrame.Stride);
            Assert.True(CountBlackBits(ReadFrame(bwFrame), bwFrame.Width, bwFrame.Height) > 0);
        }
    }

    [Fact]
    public void Mono_device_bw_is_forced_hard_threshold_while_grayscale_adapts_with_dither()
    {
        var settings = new PrintRasterSettings
        {
            Dpi = 72,
            PrintableWidth = 2000,
            PrintableHeight = 3000,
            MonochromeDevice = true,
        };
        using var source = new RasterFrameSource(Fixture("gray_table.pdf"), settings);

        long BlackRate(string? colorMode)
        {
            using var frame = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0, ColorMode = colorMode ?? string.Empty });
            Assert.NotNull(frame);
            Assert.Equal(PrintBitmapFormat.Mono1, frame!.Format);
            Assert.Equal(1, frame.BitsPerPixel);
            return CountBlackBits(ReadFrame(frame), frame.Width, frame.Height);
        }

        var total = 0L;
        using (var probe = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0 }))
        {
            total = (long)probe!.Width * probe.Height;
        }

        // 默认 grayscale：NeedsDither 内容自适应 → 灰底纹走抖动，黑率显著高于纯硬阈值。
        var grayBlack = BlackRate(ColorModes.Grayscale);
        var bwBlack = BlackRate(ColorModes.Bw);
        var colorOnMonoBlack = BlackRate(ColorModes.Color);
        Assert.InRange((double)grayBlack / total, 0.015, 0.040);
        Assert.True(bwBlack > 0, "纯黑文字仍应为黑");
        Assert.True((double)bwBlack / total < 0.010, $"bw 应强制硬阈值去灰底纹，实际黑率 {(double)bwBlack / total:P2}");
        Assert.True(bwBlack < grayBlack / 2, $"bw={bwBlack} 应远小于 grayscale 抖动={grayBlack}");
        Assert.Equal(grayBlack, colorOnMonoBlack); // 黑白机上 color 安全降级为抖动 1bit
    }

    [Fact]
    public void Per_side_color_mode_overrides_settings_and_legacy_monochrome_resolution_holds()
    {
        var colorDevice = new PrintRasterSettings
        {
            Dpi = 100,
            PrintableWidth = 2000,
            PrintableHeight = 3000,
            MonochromeDevice = false,
            ColorMode = ColorModes.Grayscale,
        };
        using var source = new RasterFrameSource(Fixture("color_text.pdf"), colorDevice);
        using (var sideColor = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0, ColorMode = ColorModes.Color }))
        {
            Assert.Equal(PrintBitmapFormat.Bgra32, sideColor!.Format);
            var bytes = ReadFrame(sideColor);
            var chromatic = 0;
            for (var i = 0; i < bytes.Length; i += 4)
            {
                if (Math.Abs(bytes[i] - bytes[i + 1]) > 20 || Math.Abs(bytes[i + 1] - bytes[i + 2]) > 20) chromatic++;
            }

            Assert.True(chromatic > 10);
        }

        using (var sideBw = source.Render(new PrintSide { PageNumber = 1, SheetIndex = 0, ColorMode = ColorModes.Bw }))
        {
            Assert.Equal(PrintBitmapFormat.Mono1, sideBw!.Format);
            Assert.Equal(1, sideBw.BitsPerPixel);
        }

        // 默认 PrintJobSpec：grayscale + Monochrome=true；旧调用 Monochrome=false 兼容为 color。
        Assert.Equal(ColorModes.Grayscale, new PrintJobSpec().ColorMode);
        Assert.Equal(ColorModes.Grayscale, new PrintJobSpec().EffectiveColorMode);
        Assert.Equal(ColorModes.Color, new PrintJobSpec { Monochrome = false }.EffectiveColorMode);
        Assert.Equal(ColorModes.Color, new PrintJobSpec { ColorMode = ColorModes.Color, Monochrome = true }.EffectiveColorMode);
        Assert.Equal(ColorModes.Bw, new PrintJobSpec { ColorMode = ColorModes.Bw, Monochrome = false }.EffectiveColorMode);
        Assert.Equal(ColorModes.Color, new PrintJobSpec { ColorMode = ColorModes.Grayscale, Monochrome = false }.EffectiveColorMode);
        Assert.Equal(ColorModes.Color, new PrintSequenceOptions { Monochrome = false }.EffectiveColorMode);
        Assert.Equal(ColorModes.Bw, new PrintSequenceOptions { ColorMode = ColorModes.Bw }.EffectiveColorMode);

        // RasterPlanner 三态枚举映射保持通过。
        Assert.Equal(MonochromeRenderChoice.GrayscaleRgb, RasterPlanner.ChooseColorMode(false, false, ColorModes.Grayscale));
        Assert.Equal(MonochromeRenderChoice.ColorRgb, RasterPlanner.ChooseColorMode(false, true, ColorModes.Color));
        Assert.Equal(MonochromeRenderChoice.GrayHardMono1, RasterPlanner.ChooseColorMode(false, true, ColorModes.Bw));
        Assert.Equal(MonochromeRenderChoice.GrayHardMono1, RasterPlanner.ChooseColorMode(true, true, ColorModes.Bw));
        Assert.Equal(MonochromeRenderChoice.GrayDitherMono1, RasterPlanner.ChooseColorMode(true, false, ColorModes.Color));
    }

    [Fact]
    public void Orchestrator_fallback_format_and_command_color_mode_follow_three_states()
    {
        var backend = new RecordingBackend();
        var job = new PrintJobSpec
        {
            JobName = "fallback-color",
            PrinterName = "fake",
            SplitAllowed = false,
            ChunkPauseMs = 0,
            ColorMode = ColorModes.Color,
            Monochrome = true,
        };
        var sides = new[]
        {
            new PrintSide { PageNumber = 1, SheetIndex = 0, ColorMode = ColorModes.Color, Monochrome = false },
            new PrintSide { PageNumber = 1, SheetIndex = 1, ColorMode = ColorModes.Bw, Monochrome = false },
            new PrintSide { PageNumber = 1, SheetIndex = 2, ColorMode = ColorModes.Grayscale, Monochrome = true },
            new PrintSide { PageNumber = 1, SheetIndex = 3, ColorMode = ColorModes.Grayscale, Monochrome = false },
            new PrintSide { PageNumber = 1, SheetIndex = 4, ColorMode = "", Monochrome = true },
        };
        ChunkedPrintOrchestrator.Execute(backend, job, sides);
        Assert.Equal(5, backend.Commands.Count);
        Assert.Equal((PrintBitmapFormat.Bgra32, 32, ColorModes.Color), (backend.Commands[0].BitmapFormat, backend.Commands[0].BitsPerPixel, backend.Commands[0].ColorMode));
        Assert.Equal((PrintBitmapFormat.Mono1, 1, ColorModes.Bw), (backend.Commands[1].BitmapFormat, backend.Commands[1].BitsPerPixel, backend.Commands[1].ColorMode));
        Assert.Equal((PrintBitmapFormat.Mono1, 1, ColorModes.Grayscale), (backend.Commands[2].BitmapFormat, backend.Commands[2].BitsPerPixel, backend.Commands[2].ColorMode));
        Assert.Equal((PrintBitmapFormat.Gray8, 8, ColorModes.Grayscale), (backend.Commands[3].BitmapFormat, backend.Commands[3].BitsPerPixel, backend.Commands[3].ColorMode));
        Assert.Equal((PrintBitmapFormat.Bgra32, 32, ColorModes.Color), (backend.Commands[4].BitmapFormat, backend.Commands[4].BitsPerPixel, backend.Commands[4].ColorMode));
    }

    [Theory]
    [InlineData("color", true, (short)DevModeConstants.DMCOLOR_COLOR)]
    [InlineData("color", false, (short)DevModeConstants.DMCOLOR_COLOR)]
    [InlineData("grayscale", false, (short)DevModeConstants.DMCOLOR_MONOCHROME)]
    [InlineData("grayscale", true, (short)DevModeConstants.DMCOLOR_MONOCHROME)]
    [InlineData("bw", false, (short)DevModeConstants.DMCOLOR_MONOCHROME)]
    [InlineData("bw", true, (short)DevModeConstants.DMCOLOR_MONOCHROME)]
    public void DevMode_color_mode_overrides_legacy_bool_and_unknown_keeps_bool(string colorMode, bool monochrome, short expected)
    {
        var dm = DevModeW.Create();
        dm.dmColor = expected == DevModeConstants.DMCOLOR_COLOR ? DevModeConstants.DMCOLOR_MONOCHROME : DevModeConstants.DMCOLOR_COLOR;
        var applied = DevModePlanner.Apply(dm, duplexOn: false, "", 1, monochrome, colorMode: colorMode);
        Assert.Equal(expected, applied.dmColor);
        Assert.True((applied.dmFields & DevModeConstants.DM_COLOR) != 0);

        // 空 colorMode 沿用旧 bool 入参（向后兼容）。
        var legacyMono = DevModePlanner.Apply(DevModeW.Create(), false, "", 1, true);
        Assert.Equal(DevModeConstants.DMCOLOR_MONOCHROME, legacyMono.dmColor);
        var legacyColor = DevModePlanner.Apply(DevModeW.Create(), false, "", 1, false);
        Assert.Equal(DevModeConstants.DMCOLOR_COLOR, legacyColor.dmColor);
        var unknown = DevModePlanner.Apply(DevModeW.Create(), false, "", 1, monochrome, colorMode: "unknown-mode");
        Assert.Equal(DevModeConstants.DMCOLOR_MONOCHROME, unknown.dmColor); // unknown-mode 归一为 grayscale ⇒ MONOCHROME
    }

    private sealed class RecordingBackend : IPrintBackend
    {
        public string Name => "recording";
        public bool RecordOnly => false;
        public List<PrintPageCommand> Commands { get; } = new();

        public void BeginJob(PrintJobSpec job) { }
        public void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job) { }
        public void PrintPage(PrintPageCommand page, PrintJobSpec job) => Commands.Add(page);
        public void EndChunk(PrintChunkPlan chunk, PrintJobSpec job) { }
        public DrainResult WaitChunkDrained(PrintChunkPlan chunk, PrintJobSpec job, CancellationToken cancellationToken) => DrainResult.DrainedNow();
        public void EndJob(PrintJobSpec job) { }
        public void AbortJob(PrintJobSpec job, string reason) { }
        public void Dispose() { }
    }
}
