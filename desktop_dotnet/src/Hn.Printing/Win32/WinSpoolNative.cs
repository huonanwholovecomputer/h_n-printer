using System.Runtime.InteropServices;

namespace Hn.Printing.Win32;

/// <summary>winspool.drv 原生声明（仅声明 + 单元测试结构体；不主动调用）。</summary>
public static class WinSpoolNative
{
    private const string Dll = "winspool.drv";

    [DllImport(Dll, EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool ClosePrinter(IntPtr hPrinter);

    [DllImport(Dll, EntryPoint = "GetPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool GetPrinter(IntPtr hPrinter, uint level, IntPtr pPrinter, uint cbBuf, out uint pcbNeeded);

    [DllImport(Dll, EntryPoint = "DocumentPropertiesW", CharSet = CharSet.Unicode)]
    public static extern int DocumentProperties(
        IntPtr hwnd,
        IntPtr hPrinter,
        string? pDeviceName,
        IntPtr pDevModeOutput,
        IntPtr pDevModeInput,
        uint fMode);

    [DllImport(Dll, EntryPoint = "DeviceCapabilitiesW", CharSet = CharSet.Unicode)]
    public static extern int DeviceCapabilities(
        string pDevice,
        string? pPort,
        ushort fwCapability,
        IntPtr pOutput,
        IntPtr pDevMode);

    [DllImport(Dll, EntryPoint = "EnumJobsW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool EnumJobs(
        IntPtr hPrinter,
        uint firstJob,
        uint noJobs,
        uint level,
        IntPtr pJob,
        uint cbBuf,
        out uint pcbNeeded,
        out uint pcReturned);

    [DllImport(Dll, SetLastError = true)]
    public static extern bool AbortPrinter(IntPtr hPrinter);
}

/// <summary>PRINTER_INFO_2W 的托管投影（字段顺序对齐 winspool.h；只做大小/偏移断言与后续状态位读取）。</summary>
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public unsafe struct PrinterInfo2W
{
    public IntPtr pServerName;
    public IntPtr pPrinterName;
    public IntPtr pShareName;
    public IntPtr pPortName;
    public IntPtr pDriverName;
    public IntPtr pComment;
    public IntPtr pLocation;
    public IntPtr pDevMode;
    public IntPtr pSepFile;
    public IntPtr pPrintProcessor;
    public IntPtr pDatatype;
    public IntPtr pParameters;
    public IntPtr pSecurityDescriptor;
    public uint Attributes;
    public uint Priority;
    public uint DefaultPriority;
    public uint StartTime;
    public uint UntilTime;
    public uint Status;
    public uint cJobs;
    public uint AveragePPM;
}
