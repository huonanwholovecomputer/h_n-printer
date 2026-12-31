using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace Hn.Desktop.Settings;

/// <summary>
/// 目标打印队列是否支持彩色输出：true=彩色 / false=黑白 / null=未知。
/// 对齐 Python <c>pdf_printer.probe_printer_color_support</c>：
///   ① Win32 <c>DeviceCapabilities(DC_COLORDEVICE=32)</c> 返回 0/1（0=单色、1=彩色、-1=失败）；
///   ② 失败时回退驱动默认 DEVMODE 的 <c>dmColor</c>（1=DMCOLOR_MONOCHROME、2=DMCOLOR_COLOR）；
///   ③ 无真实队列/调用失败一律 null（未知，不阻塞）。
/// 只读查询，不创建打印作业、不出纸；结果按队列名缓存，可通过 <see cref="ResetCache"/> 清空。
/// </summary>
internal static class PrinterColorProbe
{
    private const int DcColorDevice = 32;
    private const int DmOutBuffer = 2;
    private const int DevModeColorOffset = 92; // DEVMODEW：dmDeviceName[32]+版本/大小/字段+16 字节 union 之后

    private static readonly ConcurrentDictionary<string, bool?> Cache = new(StringComparer.OrdinalIgnoreCase);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "DeviceCapabilitiesW")]
    private static extern int DeviceCapabilities(string pDevice, string pPort, short fwCapability, IntPtr pOutput, IntPtr pDevMode);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "OpenPrinterW")]
    private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "DocumentPropertiesW")]
    private static extern int DocumentProperties(IntPtr hwnd, IntPtr hPrinter, string pDeviceName, IntPtr pDevModeOutput, IntPtr pDevModeInput, int fMode);

    internal static void ResetCache() => Cache.Clear();

    internal static void Remember(string printerName, bool? value)
    {
        var name = (printerName ?? string.Empty).Trim();
        if (name.Length > 0) Cache[name] = value;
    }

    internal static bool? Probe(string? printerName, bool useCache = true)
    {
        var name = (printerName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            try
            {
                var settings = new System.Drawing.Printing.PrinterSettings();
                name = settings.IsValid ? (settings.PrinterName ?? string.Empty).Trim() : string.Empty;
            }
            catch (Exception)
            {
                name = string.Empty;
            }
        }

        if (name.Length == 0) return null;
        if (useCache && Cache.TryGetValue(name, out var cached)) return cached;
        var result = ProbeUncached(name);
        Cache[name] = result;
        return result;
    }

    private static bool? ProbeUncached(string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var result = DeviceCapabilities(name, string.Empty, DcColorDevice, IntPtr.Zero, IntPtr.Zero);
            if (result is 0 or 1)
            {
                return result == 1;
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or ExternalException)
        {
        }

        IntPtr handle = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!OpenPrinter(name, out handle, IntPtr.Zero) || handle == IntPtr.Zero)
            {
                return null;
            }

            var size = DocumentProperties(IntPtr.Zero, handle, name, IntPtr.Zero, IntPtr.Zero, 0);
            if (size <= 0 || size < DevModeColorOffset + 2) return null;
            buffer = Marshal.AllocHGlobal(size);
            for (var i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
            var written = DocumentProperties(IntPtr.Zero, handle, name, buffer, IntPtr.Zero, DmOutBuffer);
            if (written < 0) return null;
            var color = Marshal.ReadInt16(buffer, DevModeColorOffset);
            if (color == 1) return false;
            if (color == 2) return true;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or ExternalException or ArgumentException)
        {
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (handle != IntPtr.Zero) ClosePrinter(handle);
        }

        return null;
    }
}
