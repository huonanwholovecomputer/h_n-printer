using System.Runtime.InteropServices;
using Hn.Printing.Capabilities;

namespace Hn.Printing.Win32;

/// <summary>WinGdiPrintBackend 的 OS 边界（默认走 gdi32/winspool；测试注入假实现，绝不触发真实打印）。</summary>
internal interface IWinGdiNativeApi
{
    IntPtr CreateDC(string driver, string device, string? output, IntPtr devMode);
    bool DeleteDC(IntPtr hdc);
    int StartDoc(IntPtr hdc, ref DocInfoW docInfo);
    int StartPage(IntPtr hdc);
    int EndPage(IntPtr hdc);
    int EndDoc(IntPtr hdc);
    int AbortDoc(IntPtr hdc);
    int StretchDIBits(IntPtr hdc, int xDest, int yDest, int destWidth, int destHeight,
        int xSrc, int ySrc, int srcWidth, int srcHeight, IntPtr bits, IntPtr bitmapInfo, uint usage, uint rop);
    int GetDeviceCaps(IntPtr hdc, int index);
    bool OpenPrinter(string name, out IntPtr hPrinter, IntPtr defaults);
    bool ClosePrinter(IntPtr hPrinter);
    int DocumentProperties(IntPtr hwnd, IntPtr hPrinter, string? name, IntPtr output, IntPtr input, uint mode);
    bool EnumJobs(IntPtr hPrinter, uint firstJob, uint noJobs, uint level, IntPtr jobs, uint bufferSize, out uint needed, out uint returned);
    bool IsVirtualPrinter(string printerName);
    PrinterStatusVerdict QueryStatus(string printerName);
}

internal sealed class RealWinGdiNativeApi : IWinGdiNativeApi
{
    public static readonly RealWinGdiNativeApi Instance = new();

    public IntPtr CreateDC(string driver, string device, string? output, IntPtr devMode) =>
        GdiNative.CreateDC(driver, device, output, devMode);

    public bool DeleteDC(IntPtr hdc) => GdiNative.DeleteDC(hdc);

    public int StartDoc(IntPtr hdc, ref DocInfoW docInfo) => GdiNative.StartDoc(hdc, ref docInfo);

    public int StartPage(IntPtr hdc) => GdiNative.StartPage(hdc);

    public int EndPage(IntPtr hdc) => GdiNative.EndPage(hdc);

    public int EndDoc(IntPtr hdc) => GdiNative.EndDoc(hdc);

    public int AbortDoc(IntPtr hdc) => GdiNative.AbortDoc(hdc);

    public int StretchDIBits(IntPtr hdc, int xDest, int yDest, int destWidth, int destHeight,
        int xSrc, int ySrc, int srcWidth, int srcHeight, IntPtr bits, IntPtr bitmapInfo, uint usage, uint rop) =>
        GdiNative.StretchDIBits(hdc, xDest, yDest, destWidth, destHeight, xSrc, ySrc, srcWidth, srcHeight, bits, bitmapInfo, usage, rop);

    public int GetDeviceCaps(IntPtr hdc, int index) => GdiNative.GetDeviceCaps(hdc, index);

    public bool OpenPrinter(string name, out IntPtr hPrinter, IntPtr defaults) =>
        WinSpoolNative.OpenPrinter(name, out hPrinter, defaults);

    public bool ClosePrinter(IntPtr hPrinter) => WinSpoolNative.ClosePrinter(hPrinter);

    public int DocumentProperties(IntPtr hwnd, IntPtr hPrinter, string? name, IntPtr output, IntPtr input, uint mode) =>
        WinSpoolNative.DocumentProperties(hwnd, hPrinter, name, output, input, mode);

    public bool EnumJobs(IntPtr hPrinter, uint firstJob, uint noJobs, uint level, IntPtr jobs, uint bufferSize, out uint needed, out uint returned) =>
        WinSpoolNative.EnumJobs(hPrinter, firstJob, noJobs, level, jobs, bufferSize, out needed, out returned);

    public bool IsVirtualPrinter(string printerName) => CapabilityResolver.IsVirtualPrinter(printerName);

    public PrinterStatusVerdict QueryStatus(string printerName) => WinPrinterProbe.QueryStatus(printerName);
}
