using System.Globalization;
using System.Runtime.InteropServices;
using Hn.PrintWatch;

namespace Hn.PrintWatch;

/// <summary>只读 spooler 作业快照（来自 EnumJobs level 2；绝不写/暂停/删除任何作业）。</summary>
public sealed record SpoolerJobInfo
{
    public string Printer { get; init; } = "";
    public int JobId { get; init; }
    public string Document { get; init; } = "";
    public string User { get; init; } = "";
    public int TotalPages { get; init; }
    public int PagesPrinted { get; init; }
    public long SubmittedUnix { get; init; }
    public long SizeBytes { get; init; }
    public uint Status { get; init; }
    public int DevModeDuplex { get; init; } // 0 未知 / 1 simplex / 2,3 duplex
    public int DevModeColor { get; init; }  // 0 未知 / 1 mono / 2 color
    public int DevModeCopies { get; init; }
}

public interface ISpoolerReader
{
    IReadOnlyList<string> ListPrinters();
    IReadOnlyList<SpoolerJobInfo> ListJobs(string printer);
}

public sealed class SpoolerRpcException : Exception
{
    public SpoolerRpcException(string message, int win32Error, Exception? inner = null) : base(message + $"（win32={win32Error}）", inner)
    {
        Win32Error = win32Error;
    }

    public int Win32Error { get; }
}

/// <summary>
/// 真实 WinSpool 只读轮询源：
///   · EnumPrintersW(PRINTER_ENUM_LOCAL|PRINTER_ENUM_CONNECTIONS, level 4) 列本机 + 连接队列；
///   · 每个队列 OpenPrinterW → EnumJobsW(level 2) 读取 JOB_INFO_2W（含 DEVMODE 指针）；
///   · 只调用这三个只读 API + ClosePrinter；绝不 AddJob/StartDoc/Abort/Pause/Delete；
///   · SYSTEMTIME 按 UTC 转 Unix 秒（spooler 文档约定），DEVMODE 偏移按 dmSize 边界校验，解析失败退未知。
/// </summary>
public sealed class WinSpoolReader : ISpoolerReader
{
    public IReadOnlyList<string> ListPrinters()
    {
        const uint flags = 0x2 | 0x4; // PRINTER_ENUM_LOCAL | PRINTER_ENUM_CONNECTIONS
        const uint level = 4;
        uint needed = 0, returned = 0;
        Native.EnumPrintersW(flags, null, level, IntPtr.Zero, 0, out needed, out returned);
        var err = Marshal.GetLastWin32Error();
        if (needed == 0)
        {
            if (err is 0 or 122) return Array.Empty<string>();
            throw new SpoolerRpcException("EnumPrinters 探长失败", err);
        }

        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!Native.EnumPrintersW(flags, null, level, buffer, needed, out needed, out returned))
            {
                throw new SpoolerRpcException("EnumPrinters 失败", Marshal.GetLastWin32Error());
            }

            var names = new List<string>((int)returned);
            var rowSize = Marshal.SizeOf<PrinterInfo4W>();
            for (var i = 0; i < returned; i++)
            {
                var row = Marshal.PtrToStructure<PrinterInfo4W>(buffer + i * rowSize);
                var name = Marshal.PtrToStringUni(row.PrinterName) ?? "";
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            }

            return names;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public IReadOnlyList<SpoolerJobInfo> ListJobs(string printer)
    {
        if (string.IsNullOrWhiteSpace(printer)) return Array.Empty<SpoolerJobInfo>();
        if (!Native.OpenPrinterW(printer, out var handle, IntPtr.Zero))
        {
            var err = Marshal.GetLastWin32Error();
            throw new SpoolerRpcException("OpenPrinter 失败：" + printer, err);
        }

        try
        {
            uint needed = 0, returned = 0;
            Native.EnumJobsW(handle, 0, 99, 2, IntPtr.Zero, 0, out needed, out returned);
            var err = Marshal.GetLastWin32Error();
            if (needed == 0)
            {
                if (err is 0 or 122) return Array.Empty<SpoolerJobInfo>();
                throw new SpoolerRpcException("EnumJobs 探长失败：" + printer, err);
            }

            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!Native.EnumJobsW(handle, 0, 99, 2, buffer, needed, out needed, out returned))
                {
                    throw new SpoolerRpcException("EnumJobs 失败：" + printer, Marshal.GetLastWin32Error());
                }

                var jobs = new List<SpoolerJobInfo>((int)returned);
                var rowSize = Marshal.SizeOf<JobInfo2W>();
                for (var i = 0; i < returned; i++)
                {
                    var row = Marshal.PtrToStructure<JobInfo2W>(buffer + i * rowSize);
                    var (duplex, color, copies) = ReadDevMode(row.DevMode);
                    jobs.Add(new SpoolerJobInfo
                    {
                        Printer = Marshal.PtrToStringUni(row.PrinterName) is { Length: > 0 } pn ? pn : printer,
                        JobId = unchecked((int)row.JobId),
                        Document = Marshal.PtrToStringUni(row.Document) ?? "",
                        User = Marshal.PtrToStringUni(row.UserName) ?? "",
                        TotalPages = unchecked((int)row.TotalPages),
                        PagesPrinted = unchecked((int)row.PagesPrinted),
                        SubmittedUnix = SystemTimeToUnix(row.Submitted),
                        SizeBytes = unchecked((long)row.Size),
                        Status = row.Status,
                        DevModeDuplex = duplex,
                        DevModeColor = color,
                        DevModeCopies = copies,
                    });
                }

                return jobs;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            Native.ClosePrinter(handle);
        }
    }

    private static (int Duplex, int Color, int Copies) ReadDevMode(IntPtr devMode)
    {
        if (devMode == IntPtr.Zero) return (0, 0, 0);
        try
        {
            var size = (int)Marshal.ReadInt16(devMode, 68); // dmSize
            if (size < 98) return (0, 0, 0);
            var fields = Marshal.ReadInt32(devMode, 72); // dmFields
            var duplex = (fields & 0x1000) != 0 ? Marshal.ReadInt16(devMode, 94) : 0; // DM_DUPLEX
            var color = (fields & 0x800) != 0 ? Marshal.ReadInt16(devMode, 92) : 0; // DM_COLOR
            var copies = (fields & 0x100) != 0 ? Marshal.ReadInt16(devMode, 86) : 0; // DM_COPIES
            return (duplex, color, copies);
        }
        catch (Exception exception) when (exception is ArgumentException or AccessViolationException)
        {
            return (0, 0, 0);
        }
    }

    private static long SystemTimeToUnix(SystemTimeW time)
    {
        try
        {
            if (time.Year is < 1970 or > 9999 || time.Month is < 1 or > 12 || time.Day is < 1 or > 31) return 0;
            var utc = new DateTime(time.Year, time.Month, time.Day, time.Hour, time.Minute, time.Second, DateTimeKind.Utc);
            return new DateTimeOffset(utc).ToUnixTimeSeconds();
        }
        catch (ArgumentOutOfRangeException)
        {
            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PrinterInfo4W
    {
        public IntPtr PrinterName;
        public IntPtr ServerName;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTimeW
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    /// <summary>供单元测试验证 Win32 JOB_INFO_2W 结构体大小（x64 下必须为 160 字节，对齐 winspool.h）。</summary>
    public static int JobInfo2WStructSize => Marshal.SizeOf<JobInfo2W>();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct JobInfo2W
    {
        public uint JobId;
        public IntPtr PrinterName;
        public IntPtr MachineName;
        public IntPtr UserName;
        public IntPtr Document;
        public IntPtr NotifyName;
        public IntPtr Datatype;
        public IntPtr PrintProcessor;
        public IntPtr Parameters;
        public IntPtr DriverName;
        public IntPtr DevMode;
        public IntPtr StatusText;
        public IntPtr SecurityDescriptor;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint StartTime;
        public uint UntilTime;
        public uint TotalPages;
        public uint Size;
        public SystemTimeW Submitted;
        public uint Time;
        public uint PagesPrinted;
    }

    private static class Native
    {
        [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool EnumPrintersW(uint flags, string? name, uint level, IntPtr buffer, uint cbBuf, out uint needed, out uint returned);

        [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool OpenPrinterW(string printer, out IntPtr handle, IntPtr defaults);

        [DllImport("winspool.drv", SetLastError = true)]
        public static extern bool ClosePrinter(IntPtr handle);

        [DllImport("winspool.drv", EntryPoint = "EnumJobsW", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool EnumJobsW(IntPtr printer, uint firstJob, uint numJobs, uint level, IntPtr jobs, uint cbBuf, out uint needed, out uint returned);
    }
}
