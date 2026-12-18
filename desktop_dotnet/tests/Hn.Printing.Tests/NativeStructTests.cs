using System.Runtime.InteropServices;
using Hn.Printing.Win32;

namespace Hn.Printing.Tests;

/// <summary>P/Invoke 结构体大小/偏移/常量断言；不调用任何真实打印机 API。</summary>
public class NativeStructTests
{
    [Fact]
    public void DevModeW_matches_windows_x64_layout()
    {
        Assert.True(Environment.Is64BitProcess, "本机 x64 断言");
        Assert.Equal(220, Marshal.SizeOf<DevModeW>());
        Assert.Equal(68, (int)Marshal.OffsetOf<DevModeW>("dmSize"));
        Assert.Equal(72, (int)Marshal.OffsetOf<DevModeW>("dmFields"));
        Assert.Equal(76, (int)Marshal.OffsetOf<DevModeW>("u"));
        Assert.Equal(92, (int)Marshal.OffsetOf<DevModeW>("dmColor"));
        Assert.Equal(94, (int)Marshal.OffsetOf<DevModeW>("dmDuplex"));
        Assert.Equal(102, (int)Marshal.OffsetOf<DevModeW>("dmFormName"));
        Assert.Equal(166, (int)Marshal.OffsetOf<DevModeW>("dmLogPixels"));
        Assert.Equal(168, (int)Marshal.OffsetOf<DevModeW>("dmBitsPerPel"));
        Assert.Equal(16, Marshal.SizeOf<DevModeUnion>());
        Assert.Equal(16, Marshal.SizeOf<DevModePrintInfo>());
        var dm = DevModeW.Create();
        Assert.Equal(220, dm.dmSize);
    }

    [Fact]
    public void Gdi_and_winspool_structs_and_constants_match_headers()
    {
        Assert.Equal(40, Marshal.SizeOf<BitmapInfoHeader>());
        Assert.Equal(4, Marshal.SizeOf<RgbQuad>());
        Assert.Equal(40, Marshal.SizeOf<DocInfoW>());
        Assert.Equal(136, Marshal.SizeOf<PrinterInfo2W>());
        Assert.Equal(0x00001000u, DevModeConstants.DM_DUPLEX);
        Assert.Equal(0x00000100u, DevModeConstants.DM_COPIES);
        Assert.Equal(0x00000800u, DevModeConstants.DM_COLOR);
        Assert.Equal(2u, DevModeConstants.DM_OUT_BUFFER);
        Assert.Equal(8u, DevModeConstants.DM_IN_BUFFER);
        Assert.Equal(0x00CC0020u, GdiNative.SRCCOPY);
        Assert.Equal(0u, GdiNative.DIB_RGB_COLORS);
        Assert.Equal(-1, GdiNative.GDI_ERROR);
    }

    [Fact]
    public void Structured_error_codes_map_to_legacy_markers()
    {
        Assert.Equal("[部分出纸] ", PrintErrorCodes.LegacyMarkerText(PrintErrorCodes.PartialMarker));
        Assert.Equal("[双面不可用] ", PrintErrorCodes.LegacyMarkerText(PrintErrorCodes.DuplexUnsupportedMarker));
        Assert.Equal("[打印机不可用] ", PrintErrorCodes.LegacyMarkerText(PrintErrorCodes.PrinterUnhealthyMarker));
        Assert.True(PrintErrorCodes.IsHardStop(PrintErrorCodes.PartialMarker));
        Assert.True(PrintErrorCodes.IsHardStop(PrintErrorCodes.DuplexUnsupportedMarker));
        Assert.True(PrintErrorCodes.IsHardStop(PrintErrorCodes.PrinterUnhealthyMarker));
        Assert.False(PrintErrorCodes.IsHardStop(PrintErrorCodes.PrintFailed));
        Assert.Equal(string.Empty, PrintErrorCodes.LegacyMarkerText(PrintErrorCodes.PrintFailed));
    }

    [Fact]
    public void WinGdi_backend_requires_explicit_environment_switch()
    {
        var original = Environment.GetEnvironmentVariable(WinGdiPrintBackend.BackendSwitchEnv);
        try
        {
            Environment.SetEnvironmentVariable(WinGdiPrintBackend.BackendSwitchEnv, null);
            Assert.Null(WinGdiPrintBackend.TryCreateFromEnvironment());
            Environment.SetEnvironmentVariable(WinGdiPrintBackend.BackendSwitchEnv, "record-only");
            Assert.Null(WinGdiPrintBackend.TryCreateFromEnvironment());
            Environment.SetEnvironmentVariable(WinGdiPrintBackend.BackendSwitchEnv, "win-gdi-fake");
            Assert.Null(WinGdiPrintBackend.TryCreateFromEnvironment());
            // 不设置 win-gdi：Phase 1 不实例化真机后端、不调用任何打印 API。
        }
        finally
        {
            Environment.SetEnvironmentVariable(WinGdiPrintBackend.BackendSwitchEnv, original);
        }
    }
}
