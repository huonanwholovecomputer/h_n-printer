using System.ComponentModel;
using System.Runtime.InteropServices;
using Hn.Persistence;
using Hn.Printing.Win32;

namespace Hn.Printing.Capabilities;

/// <summary>纯函数判定：GetPrinter.Status 位 → 阻断项/仅警告（端口类型决定 OFFLINE/NOT_AVAILABLE 是否可信）。</summary>
public sealed record PrinterStatusVerdict(bool Ok, IReadOnlyList<string> Blocking, IReadOnlyList<string> Warnings)
{
    public string Detail => Ok ? "正常" : string.Join("；", Blocking);
}

public sealed record NativeProbeVerdict(bool? AutoDuplex, string Confidence, string Detail);

public sealed record PrinterProbeResult(
    string Printer,
    string Driver,
    string Port,
    bool Virtual,
    int? DcDuplex,
    bool? DevModeAccepted,
    bool? AutoDuplex,
    string Confidence,
    string Detail,
    uint Status,
    bool StatusOk,
    IReadOnlyList<string> Blocking,
    IReadOnlyList<string> Warnings,
    string? Error);

/// <summary>
/// 自动能力探测决策（对齐 Python pdf_printer.get_printer_duplex_support / describe_status_bits）：
///   · DC_DUPLEX=0 且驱动拒绝 ⇒ 不支持/high；DC_DUPLEX=0 其他 ⇒ 不支持/medium；
///   · DC_DUPLEX=1 且驱动接受 ⇒ 支持/medium（1018/1020 类手动双面机也可能虚报，须人工盖章）；
///   · DC_DUPLEX=1 且驱动拒绝 ⇒ 不支持/high；DC_DUPLEX=1 未验证 ⇒ 支持/low；
///   · 虚拟打印机：结论照给，但语义是「双面为空操作」——调用方不得把它当能力不足拦截。
/// </summary>
public static class PrinterCapabilityClassifier
{
    private static readonly (string Key, uint Bit, string Label)[] StatusBits =
    {
        ("ERROR", 0x00000002, "错误"),
        ("PAPER_JAM", 0x00000008, "卡纸"),
        ("PAPER_OUT", 0x00000010, "缺纸"),
        ("PAPER_PROBLEM", 0x00000040, "纸张问题"),
        ("OFFLINE", 0x00000080, "离线"),
        ("OUTPUT_BIN_FULL", 0x00000800, "出纸槽满"),
        ("NOT_AVAILABLE", 0x00001000, "不可用"),
        ("NO_TONER", 0x00040000, "缺墨粉"),
        ("PAGE_PUNT", 0x00080000, "页面过于复杂（设备放弃该页）"),
        ("USER_INTERVENTION", 0x00100000, "需要人工干预"),
        ("OUT_OF_MEMORY", 0x00200000, "内存不足"),
        ("DOOR_OPEN", 0x00400000, "门/盖未关"),
    };

    private static readonly HashSet<string> BlockingStatus = new(StringComparer.Ordinal)
    {
        "ERROR", "PAPER_JAM", "PAPER_OUT", "PAPER_PROBLEM", "OFFLINE",
        "OUTPUT_BIN_FULL", "NOT_AVAILABLE", "NO_TONER",
        "USER_INTERVENTION", "OUT_OF_MEMORY", "DOOR_OPEN",
    };

    private static readonly string[] LocalPortPrefixes = { "usb", "lpt", "com", "dot4", "dusb" };

    public static bool IsLocalPort(string? port)
    {
        var s = (port ?? string.Empty).Trim().ToLowerInvariant();
        return s.Length > 0 && LocalPortPrefixes.Any(prefix => s.StartsWith(prefix, StringComparison.Ordinal));
    }

    public static PrinterStatusVerdict DescribeStatusBits(uint status, string? port)
    {
        var local = IsLocalPort(port);
        var blocking = new List<string>();
        var warnings = new List<string>();
        foreach (var (key, bit, label) in StatusBits)
        {
            if ((status & bit) == 0)
            {
                continue;
            }

            if (key is "OFFLINE" or "NOT_AVAILABLE" && !local)
            {
                warnings.Add(label); // 网络端口常因 SNMP 关闭恒报离线/不可用，只提示不拒打
                continue;
            }

            if (BlockingStatus.Contains(key))
            {
                blocking.Add(label);
            }
            else
            {
                warnings.Add(label);
            }
        }

        return new PrinterStatusVerdict(blocking.Count == 0, blocking, warnings);
    }

    public static NativeProbeVerdict ClassifyDuplex(int? dcDuplex, bool? devModeAccepted, bool virtualPrinter)
    {
        NativeProbeVerdict verdict;
        if (dcDuplex == 0 && devModeAccepted == false)
        {
            verdict = new NativeProbeVerdict(false, "high", "无自动双面（能力位=0 且驱动把 Duplex 改回单面）");
        }
        else if (dcDuplex == 0)
        {
            verdict = new NativeProbeVerdict(false, "medium", "无自动双面（能力位=0）");
        }
        else if (dcDuplex == 1 && devModeAccepted == true)
        {
            verdict = new NativeProbeVerdict(true, "medium",
                "驱动声明支持双面且未拒绝设置；注意 HP 1018/1020/1022 这类只有手动双面的机型也会这样报，需用校准页实机确认");
        }
        else if (dcDuplex == 1 && devModeAccepted == false)
        {
            verdict = new NativeProbeVerdict(false, "high", "驱动声明支持双面但拒绝 Duplex 设置 —— 实际不可用，按不支持处理");
        }
        else if (dcDuplex == 1)
        {
            verdict = new NativeProbeVerdict(true, "low", "驱动声明支持双面，但未能验证 DEVMODE（无法确认，需实机/人工确认）");
        }
        else
        {
            verdict = new NativeProbeVerdict(null, "low", $"判不出来（能力位={(dcDuplex?.ToString() ?? "null")}, 驱动接受={(devModeAccepted?.ToString() ?? "null")}）");
        }

        if (virtualPrinter)
        {
            verdict = verdict with { Detail = verdict.Detail + "；虚拟打印机（无纸输出）⇒ 双面为空操作，按请求放行" };
        }

        return verdict;
    }

    /// <summary>
    /// 把探测结果写入档案：virtual 不落能力章；人工章（source=manual）永不被探测覆盖（CapabilityResolver.ApplyProbe 返回 false）。
    /// </summary>
    public static bool ApplyProbeToProfile(PrinterProfile profile, PrinterProbeResult result)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(result);
        if (result.Virtual)
        {
            return false;
        }

        return CapabilityResolver.ApplyProbe(profile, result.AutoDuplex, result.Detail);
    }
}

/// <summary>
/// winspool 原生只读探测/健康检查（P1-02/02a；仅在用户显式调用时访问打印机 API，测试只用纯分类器）：
/// OpenPrinter + GetPrinter(2) 取驱动/端口/状态位；DeviceCapabilities(DC_DUPLEX) 取能力位；
/// DocumentProperties(DM_IN_BUFFER|DM_OUT_BUFFER) 在内存 DEVMODE 上验证驱动是否接受 Duplex=2（不写回默认设置）。
/// 任何查询失败按 Python 口径 fail-open/unknown，不因探测失败阻止启动或丢作业。
/// </summary>
public static class WinPrinterProbe
{
    public const ushort DcDuplex = 7;

    public static PrinterProbeResult Probe(string printerName, bool refresh = false)
    {
        _ = refresh; // 需要缓存时由调用方负责；本方法每次现场只读探测
        var printer = (printerName ?? string.Empty).Trim();
        string driver = string.Empty, port = string.Empty;
        int? dcDuplex = null;
        bool? accepted = null;
        uint status = 0;
        string? error = null;
        var virtualPrinter = CapabilityResolver.IsVirtualPrinter(printer);
        var statusVerdict = new PrinterStatusVerdict(true, Array.Empty<string>(), Array.Empty<string>());

        var opened = WinSpoolNative.OpenPrinter(printer, out var hPrinter, IntPtr.Zero);
        if (!opened)
        {
            error = $"OpenPrinter 失败（Win32 {Marshal.GetLastWin32Error()}：{new Win32Exception(Marshal.GetLastWin32Error()).Message}）";
        }
        else
        {
            try
            {
                if (TryReadPrinterInfo2(hPrinter, out var info, out var infoBuffer, out var infoError))
                {
                    try
                    {
                        driver = ReadUnicodeString(info.pDriverName);
                        port = ReadUnicodeString(info.pPortName);
                        status = info.Status;
                        virtualPrinter = CapabilityResolver.IsVirtualPrinter(printer, driver, port);
                        statusVerdict = PrinterCapabilityClassifier.DescribeStatusBits(status, port);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(infoBuffer);
                    }
                }
                else
                {
                    error = infoError;
                }

                var cap = WinSpoolNative.DeviceCapabilities(printer, port, DcDuplex, IntPtr.Zero, IntPtr.Zero);
                if (cap >= 0)
                {
                    dcDuplex = cap;
                }

                accepted = TryProbeDevModeDuplex(hPrinter, printer, out var dmError);
                if (dmError is not null && error is null)
                {
                    error = dmError;
                }
            }
            finally
            {
                WinSpoolNative.ClosePrinter(hPrinter);
            }
        }

        var verdict = PrinterCapabilityClassifier.ClassifyDuplex(dcDuplex, accepted, virtualPrinter);
        return new PrinterProbeResult(
            printer, driver, port, virtualPrinter, dcDuplex, accepted,
            verdict.AutoDuplex, verdict.Confidence, verdict.Detail,
            status, statusVerdict.Ok, statusVerdict.Blocking, statusVerdict.Warnings, error);
    }

    /// <summary>只读健康检查（P1-02c 硬闸门）：查不到/虚拟打印机 ⇒ 放行；读到阻断位 ⇒ Ok=false。</summary>
    public static PrinterStatusVerdict QueryStatus(string printerName)
    {
        var printer = (printerName ?? string.Empty).Trim();
        if (printer.Length == 0 || CapabilityResolver.IsVirtualPrinter(printer))
        {
            return new PrinterStatusVerdict(true, Array.Empty<string>(), Array.Empty<string>());
        }

        if (!WinSpoolNative.OpenPrinter(printer, out var hPrinter, IntPtr.Zero))
        {
            return new PrinterStatusVerdict(true, Array.Empty<string>(), Array.Empty<string>());
        }

        try
        {
            if (!TryReadPrinterInfo2(hPrinter, out var info, out var buffer, out _))
            {
                return new PrinterStatusVerdict(true, Array.Empty<string>(), Array.Empty<string>());
            }

            try
            {
                var port = ReadUnicodeString(info.pPortName);
                if (CapabilityResolver.IsVirtualPrinter(string.Empty, ReadUnicodeString(info.pDriverName), port))
                {
                    return new PrinterStatusVerdict(true, Array.Empty<string>(), Array.Empty<string>());
                }

                return PrinterCapabilityClassifier.DescribeStatusBits(info.Status, port);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            WinSpoolNative.ClosePrinter(hPrinter);
        }
    }

    private static bool TryReadPrinterInfo2(IntPtr hPrinter, out PrinterInfo2W info, out IntPtr buffer, out string? error)
    {
        info = default;
        buffer = IntPtr.Zero;
        error = null;
        WinSpoolNative.GetPrinter(hPrinter, 2, IntPtr.Zero, 0, out var needed);
        if (needed == 0)
        {
            error = $"GetPrinter 取长度失败（Win32 {Marshal.GetLastWin32Error()}）";
            return false;
        }

        buffer = Marshal.AllocHGlobal((int)needed);
        if (!WinSpoolNative.GetPrinter(hPrinter, 2, buffer, needed, out _))
        {
            error = $"GetPrinter 失败（Win32 {Marshal.GetLastWin32Error()}）";
            Marshal.FreeHGlobal(buffer);
            buffer = IntPtr.Zero;
            return false;
        }

        info = Marshal.PtrToStructure<PrinterInfo2W>(buffer);
        return true;
    }

    private static string ReadUnicodeString(IntPtr pointer) =>
        pointer == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(pointer) ?? string.Empty;

    internal static bool? TryProbeDevModeDuplex(
        IntPtr hPrinter,
        string printer,
        out string? error,
        Func<IntPtr, IntPtr, string?, IntPtr, IntPtr, uint, int>? documentProperties = null)
    {
        error = null;
        var call = documentProperties
                   ?? ((hwnd, hp, name, outputPtr, inputPtr, mode) =>
                       WinSpoolNative.DocumentProperties(hwnd, hp, name, outputPtr, inputPtr, mode));
        var size = call(IntPtr.Zero, hPrinter, printer, IntPtr.Zero, IntPtr.Zero, 0);
        if (size <= 0 || size < Marshal.SizeOf<DevModeW>())
        {
            error = "DocumentProperties 取 DEVMODE 长度失败";
            return null;
        }

        var output = Marshal.AllocHGlobal(size);
        var input = Marshal.AllocHGlobal(size);
        try
        {
            if (call(IntPtr.Zero, hPrinter, printer, output, IntPtr.Zero, DevModeConstants.DM_OUT_BUFFER) < 0)
            {
                error = "DocumentProperties 读取默认 DEVMODE 失败";
                return null;
            }

            // 驱动私有区（dmDriverExtra 之后直到完整 size）必须从默认 DEVMODE 原样拷贝，
            // 不能把 AllocHGlobal 的未初始化内存传给驱动。
            unsafe
            {
                Buffer.MemoryCopy((void*)output, (void*)input, size, size);
            }

            var dm = Marshal.PtrToStructure<DevModeW>(output);
            dm.dmFields |= DevModeConstants.DM_DUPLEX;
            dm.dmDuplex = DevModeConstants.DMDUP_VERTICAL;
            Marshal.StructureToPtr(dm, input, false);
            var result = call(
                IntPtr.Zero, hPrinter, printer, output, input,
                DevModeConstants.DM_IN_BUFFER | DevModeConstants.DM_OUT_BUFFER);
            if (result < 0)
            {
                error = "DocumentProperties 合并 DEVMODE 失败";
                return null;
            }

            var readBack = Marshal.PtrToStructure<DevModeW>(output);
            return readBack.dmDuplex == DevModeConstants.DMDUP_VERTICAL;
        }
        finally
        {
            Marshal.FreeHGlobal(input);
            Marshal.FreeHGlobal(output);
        }
    }
}
