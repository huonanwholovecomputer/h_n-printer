using System.Runtime.InteropServices;
using Hn.Printing.Capabilities;
using Hn.Printing.Win32;

namespace Hn.Printing.Tests;

public class WinGdiPrintBackendTests
{
    private sealed record StretchCall(
        int XDest, int YDest, int DestWidth, int DestHeight,
        int XSrc, int YSrc, int SrcWidth, int SrcHeight,
        int BiWidth, int BiHeight, ushort BitCount, uint ClrUsed, uint SizeImage,
        int Palette0, int Palette1, byte FirstByte);

    private sealed class FakeWinGdiApi : IWinGdiNativeApi
    {
        public List<string> Calls { get; } = new();
        public bool OpenPrinterResult { get; set; } = true;
        public bool DuplexAccepted { get; set; } = true;
        public bool Virtual { get; set; }
        public IntPtr CreateDcResult { get; set; } = (IntPtr)0x5000;
        public int PrintableWidth { get; set; } = 2480;
        public int PrintableHeight { get; set; } = 3508;
        public int DpiX { get; set; } = 600;
        public int DpiY { get; set; } = 600;
        public DevModeW? CapturedInitDevMode { get; private set; }
        public List<int> DocumentPropertiesModes { get; } = new();
        public List<StretchCall> Stretches { get; } = new();

        public IntPtr CreateDC(string driver, string device, string? output, IntPtr devMode)
        {
            Calls.Add("CreateDC");
            if (devMode != IntPtr.Zero)
            {
                CapturedInitDevMode = Marshal.PtrToStructure<DevModeW>(devMode);
            }

            return CreateDcResult;
        }

        public bool DeleteDC(IntPtr hdc)
        {
            Calls.Add("DeleteDC");
            return true;
        }

        public int StartDoc(IntPtr hdc, ref DocInfoW docInfo)
        {
            Calls.Add("StartDoc");
            return 1;
        }

        public int StartPage(IntPtr hdc)
        {
            Calls.Add("StartPage");
            return 1;
        }

        public int EndPage(IntPtr hdc)
        {
            Calls.Add("EndPage");
            return 1;
        }

        public int EndDoc(IntPtr hdc)
        {
            Calls.Add("EndDoc");
            return 1;
        }

        public int AbortDoc(IntPtr hdc)
        {
            Calls.Add("AbortDoc");
            return 1;
        }

        public int StretchDIBits(IntPtr hdc, int xDest, int yDest, int destWidth, int destHeight,
            int xSrc, int ySrc, int srcWidth, int srcHeight, IntPtr bits, IntPtr bitmapInfo, uint usage, uint rop)
        {
            Calls.Add("StretchDIBits");
            var header = Marshal.PtrToStructure<BitmapInfoHeader>(bitmapInfo);
            var paletteOffset = Marshal.SizeOf<BitmapInfoHeader>();
            var palette0 = Marshal.ReadInt32(bitmapInfo, paletteOffset);
            var palette1 = Marshal.ReadInt32(bitmapInfo, paletteOffset + 4);
            Stretches.Add(new StretchCall(xDest, yDest, destWidth, destHeight, xSrc, ySrc, srcWidth, srcHeight,
                header.biWidth, header.biHeight, header.biBitCount, header.biClrUsed, header.biSizeImage, palette0, palette1,
                bits == IntPtr.Zero ? (byte)0 : Marshal.ReadByte(bits)));
            return srcHeight;
        }

        public int GetDeviceCaps(IntPtr hdc, int index)
        {
            Calls.Add("GetDeviceCaps:" + index);
            return index switch
            {
                GdiNative.HORZRES => PrintableWidth,
                GdiNative.VERTRES => PrintableHeight,
                GdiNative.LOGPIXELSX => DpiX,
                GdiNative.LOGPIXELSY => DpiY,
                _ => 0,
            };
        }

        public bool OpenPrinter(string name, out IntPtr hPrinter, IntPtr defaults)
        {
            Calls.Add("OpenPrinter");
            hPrinter = OpenPrinterResult ? (IntPtr)0x777 : IntPtr.Zero;
            return OpenPrinterResult;
        }

        public bool ClosePrinter(IntPtr hPrinter)
        {
            Calls.Add("ClosePrinter");
            return true;
        }

        public int DocumentProperties(IntPtr hwnd, IntPtr hPrinter, string? name, IntPtr output, IntPtr input, uint mode)
        {
            DocumentPropertiesModes.Add((int)mode);
            if (mode == 0)
            {
                return Marshal.SizeOf<DevModeW>();
            }

            if (output == IntPtr.Zero)
            {
                return -1;
            }

            if (mode == DevModeConstants.DM_OUT_BUFFER)
            {
                var defaults = DevModeW.Create();
                defaults.dmDuplex = DevModeConstants.DMDUP_SIMPLEX;
                defaults.dmColor = DevModeConstants.DMCOLOR_COLOR;
                defaults.u.Print.Copies = 1;
                defaults.u.Print.PaperSize = 0;
                defaults.u.Print.Orientation = 1;
                Marshal.StructureToPtr(defaults, output, false);
                return 1;
            }

            if (mode == (DevModeConstants.DM_IN_BUFFER | DevModeConstants.DM_OUT_BUFFER))
            {
                var dm = Marshal.PtrToStructure<DevModeW>(input);
                if (!DuplexAccepted && dm.dmDuplex != DevModeConstants.DMDUP_SIMPLEX)
                {
                    dm.dmDuplex = DevModeConstants.DMDUP_SIMPLEX;
                }

                Marshal.StructureToPtr(dm, output, false);
                return 1;
            }

            return -1;
        }

        public bool EnumJobs(IntPtr hPrinter, uint firstJob, uint noJobs, uint level, IntPtr jobs, uint bufferSize, out uint needed, out uint returned)
        {
            needed = 0;
            returned = 0;
            return true;
        }

        public bool IsVirtualPrinter(string printerName) => Virtual;

        public PrinterStatusVerdict QueryStatus(string printerName)
        {
            Calls.Add("QueryStatus");
            return new PrinterStatusVerdict(true, Array.Empty<string>(), Array.Empty<string>());
        }
    }

    private static PrintJobSpec Job(string duplex = "off", int copies = 1, bool mono = true, string paper = "A4", string orientation = "portrait") => new()
    {
        JobName = "win-gdi-test",
        PrinterName = "Fake Queue",
        Duplex = duplex,
        DuplexMode = "long-edge",
        Copies = copies,
        Monochrome = mono,
        Paper = paper,
        Orientation = orientation,
        SplitAllowed = false,
        ChunkPauseMs = 0,
    };

    private static PrintChunkPlan Chunk() => new(0, 1, 0, 2);

    [Fact]
    public void BeginJob_merges_devmode_with_one_copy_and_printpage_centers_top_down_mono1()
    {
        var fake = new FakeWinGdiApi();
        using var backend = new WinGdiPrintBackend(fake);
        backend.BeginJob(Job(copies: 3, mono: true));

        var init = fake.CapturedInitDevMode!.Value;
        Assert.Equal(DevModeConstants.DMDUP_SIMPLEX, init.dmDuplex);
        Assert.Equal(1, init.u.Print.Copies); // sides 已展开 copies，DEVMODE 不能再乘份数
        Assert.True((init.dmFields & DevModeConstants.DM_COPIES) != 0);
        Assert.True((init.dmFields & DevModeConstants.DM_DUPLEX) != 0);
        Assert.True((init.dmFields & DevModeConstants.DM_PAPERSIZE) != 0);
        Assert.True((init.dmFields & DevModeConstants.DM_ORIENTATION) != 0);
        Assert.Equal((short)DevModeConstants.DMPAPER_A4, init.u.Print.PaperSize);
        Assert.Equal((short)DevModeConstants.DMORIENT_PORTRAIT, init.u.Print.Orientation);
        Assert.Equal(DevModeConstants.DMCOLOR_MONOCHROME, init.dmColor);
        Assert.Contains((int)(DevModeConstants.DM_IN_BUFFER | DevModeConstants.DM_OUT_BUFFER), fake.DocumentPropertiesModes);
        Assert.Equal(2480, backend.PrintableWidth);
        Assert.Equal(3508, backend.PrintableHeight);
        Assert.Equal(600, backend.NativeDpiX);
        Assert.Equal(600, backend.NativeDpiY);

        backend.BeginChunk(Chunk(), Job(copies: 3));
        var bits = new byte[188 * 2500];
        backend.PrintPage(new PrintPageCommand
        {
            ChunkIndex = 0,
            TotalChunks = 1,
            SideIndexInChunk = 0,
            GlobalSideIndex = 0,
            Side = new PrintSide { PageNumber = 1, SheetIndex = 0, PixelWidth = 1500, PixelHeight = 2500 },
            BitmapFormat = PrintBitmapFormat.Mono1,
            PixelBytes = bits,
            DrawWidth = 1200,
            DrawHeight = 2000,
        }, Job(copies: 3));
        backend.EndChunk(Chunk(), Job(copies: 3));
        backend.EndJob(Job(copies: 3));

        var stretch = Assert.Single(fake.Stretches);
        Assert.Equal((640, 754), (stretch.XDest, stretch.YDest)); // (2480-1200)/2, (3508-2000)/2
        Assert.Equal((1200, 2000), (stretch.DestWidth, stretch.DestHeight));
        Assert.Equal((1500, 2500), (stretch.SrcWidth, stretch.SrcHeight));
        Assert.Equal(1500, stretch.BiWidth);
        Assert.Equal(-2500, stretch.BiHeight); // top-down，防止 PDFium 位图上下倒置
        Assert.Equal(1, stretch.BitCount);
        Assert.Equal(2u, stretch.ClrUsed);
        Assert.Equal((uint)(188 * 2500), stretch.SizeImage);
        Assert.Equal(0, stretch.Palette0);
        Assert.Equal(0x00FFFFFF, stretch.Palette1);
        Assert.True(fake.Calls.IndexOf("GetDeviceCaps:88") >= 0);
        Assert.True(fake.Calls.IndexOf("GetDeviceCaps:90") >= 0);
        Assert.True(fake.Calls.IndexOf("DeleteDC") > fake.Calls.IndexOf("EndDoc"));
    }

    [Fact]
    public void Duplex_on_is_verified_by_driver_readback_and_rejection_throws_DuplexUnsupportedMarker_before_StartDoc()
    {
        var rejected = new FakeWinGdiApi { DuplexAccepted = false };
        using (var backend = new WinGdiPrintBackend(rejected))
        {
            var ex = Assert.Throws<PrintBackendException>(() => backend.BeginJob(Job(duplex: "on")));
            Assert.Equal(PrintErrorCodes.DuplexUnsupportedMarker, ex.Code);
            Assert.True(ex.IsHardStop);
            Assert.Equal(0, ex.PagesEmitted);
            Assert.DoesNotContain("CreateDC", rejected.Calls);
            Assert.DoesNotContain("StartDoc", rejected.Calls);
            Assert.Contains("ClosePrinter", rejected.Calls);
        }

        var accepted = new FakeWinGdiApi { DuplexAccepted = true };
        using (var backend = new WinGdiPrintBackend(accepted))
        {
            backend.BeginJob(Job(duplex: "on"));
            Assert.Equal(DevModeConstants.DMDUP_VERTICAL, accepted.CapturedInitDevMode!.Value.dmDuplex);
            backend.AbortJob(Job(duplex: "on"), "test cleanup");
            Assert.Contains("AbortDoc", accepted.Calls);
            Assert.Contains("DeleteDC", accepted.Calls);
        }

        var missingPrinter = new FakeWinGdiApi { OpenPrinterResult = false };
        using (var backend = new WinGdiPrintBackend(missingPrinter))
        {
            var ex = Assert.Throws<PrintBackendException>(() => backend.BeginJob(Job(duplex: "on")));
            Assert.Equal(PrintErrorCodes.DuplexUnsupportedMarker, ex.Code);
            Assert.DoesNotContain("CreateDC", missingPrinter.Calls);
        }
    }

    [Fact]
    public void Virtual_printer_duplex_rejection_is_empty_operation_and_allowed()
    {
        var fake = new FakeWinGdiApi { DuplexAccepted = false, Virtual = true };
        using var backend = new WinGdiPrintBackend(fake);
        backend.BeginJob(Job(duplex: "on"));
        Assert.Equal(DevModeConstants.DMDUP_SIMPLEX, fake.CapturedInitDevMode!.Value.dmDuplex);
        backend.EndJob(Job(duplex: "on"));
        Assert.Contains("CreateDC", fake.Calls);
    }

    [Fact]
    public void AbortJob_during_active_chunk_uses_AbortDoc_not_EndDoc()
    {
        var fake = new FakeWinGdiApi();
        using var backend = new WinGdiPrintBackend(fake);
        var job = Job();
        backend.BeginJob(job);
        backend.BeginChunk(Chunk(), job);
        backend.AbortJob(job, "printer jam after page start");

        Assert.Equal(1, fake.Calls.Count(c => c == "AbortDoc"));
        Assert.Equal(0, fake.Calls.Count(c => c == "EndDoc"));
        Assert.Equal(1, fake.Calls.Count(c => c == "DeleteDC"));
        backend.Dispose();
        Assert.Equal(1, fake.Calls.Count(c => c == "DeleteDC"));
    }

    [Fact]
    public void Gray8_and_bgra_bitmap_headers_are_top_down_with_correct_depth_and_stride_image()
    {
        var fake = new FakeWinGdiApi();
        using var backend = new WinGdiPrintBackend(fake);
        var job = Job();
        backend.BeginJob(job);
        backend.BeginChunk(Chunk(), job);
        backend.PrintPage(new PrintPageCommand
        {
            Side = new PrintSide { PageNumber = 1, PixelWidth = 10, PixelHeight = 7 },
            BitmapFormat = PrintBitmapFormat.Gray8,
            PixelBytes = new byte[12 * 7],
            DrawWidth = 10,
            DrawHeight = 7,
        }, job);
        backend.PrintPage(new PrintPageCommand
        {
            Side = new PrintSide { PageNumber = 2, PixelWidth = 10, PixelHeight = 7 },
            BitmapFormat = PrintBitmapFormat.Bgra32,
            PixelBytes = new byte[40 * 7],
            DrawWidth = 10,
            DrawHeight = 7,
        }, job);
        backend.EndChunk(Chunk(), job);
        backend.EndJob(job);

        Assert.Equal(2, fake.Stretches.Count);
        Assert.Equal((8, -7, 256u, (uint)(12 * 7)), (fake.Stretches[0].BitCount, fake.Stretches[0].BiHeight, fake.Stretches[0].ClrUsed, fake.Stretches[0].SizeImage));
        Assert.Equal((32, -7, 0u, (uint)(40 * 7)), (fake.Stretches[1].BitCount, fake.Stretches[1].BiHeight, fake.Stretches[1].ClrUsed, fake.Stretches[1].SizeImage));
    }

    [Fact]
    public void Blank_placeholder_paints_white_8x8_dib_over_entire_printable_area()
    {
        var fake = new FakeWinGdiApi();
        using var backend = new WinGdiPrintBackend(fake);
        var job = Job();
        backend.BeginJob(job);
        backend.BeginChunk(Chunk(), job);
        backend.PrintPage(new PrintPageCommand
        {
            Side = new PrintSide { PageNumber = null, Label = "blank-placeholder" },
            BitmapFormat = PrintBitmapFormat.Gray8,
        }, job);
        backend.EndChunk(Chunk(), job);
        backend.EndJob(job);

        var stretch = Assert.Single(fake.Stretches);
        Assert.Equal((0, 0, 2480, 3508), (stretch.XDest, stretch.YDest, stretch.DestWidth, stretch.DestHeight));
        Assert.Equal((0, 0, 8, 8), (stretch.XSrc, stretch.YSrc, stretch.SrcWidth, stretch.SrcHeight));
        Assert.Equal((8, -8, (ushort)8, 256u), (stretch.BiWidth, stretch.BiHeight, stretch.BitCount, stretch.ClrUsed));
        Assert.Equal((uint)64, stretch.SizeImage);
        Assert.Equal((byte)0xFF, stretch.FirstByte);
    }

    [Fact]
    public void Second_chunk_reopens_dc_with_devmode_after_previous_end_doc()
    {
        var fake = new FakeWinGdiApi();
        using var backend = new WinGdiPrintBackend(fake);
        var job = Job(paper: "A3", orientation: "landscape");
        var first = new PrintChunkPlan(0, 2, 0, 1);
        var second = new PrintChunkPlan(1, 2, 1, 2);
        backend.BeginJob(job);
        Assert.Equal((short)DevModeConstants.DMPAPER_A3, fake.CapturedInitDevMode!.Value.u.Print.PaperSize);
        Assert.Equal((short)DevModeConstants.DMORIENT_LANDSCAPE, fake.CapturedInitDevMode.Value.u.Print.Orientation);
        backend.BeginChunk(first, job);
        backend.EndChunk(first, job);
        Assert.Equal(1, fake.Calls.Count(c => c == "CreateDC"));
        Assert.Equal(1, fake.Calls.Count(c => c == "DeleteDC"));

        backend.BeginChunk(second, job);
        Assert.Equal(2, fake.Calls.Count(c => c == "CreateDC"));
        Assert.True(fake.Calls.LastIndexOf("CreateDC") < fake.Calls.LastIndexOf("StartDoc"));
        backend.EndChunk(second, job);
        backend.EndJob(job);
        Assert.Equal(2, fake.Calls.Count(c => c == "StartDoc"));
        Assert.Equal(2, fake.Calls.Count(c => c == "EndDoc"));
        Assert.Equal(2, fake.Calls.Count(c => c == "DeleteDC"));
    }
}
