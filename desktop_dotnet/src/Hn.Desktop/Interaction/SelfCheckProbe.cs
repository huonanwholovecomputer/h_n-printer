using System.Drawing.Printing;
using Hn.Documents.External;

namespace Hn.Desktop.Interaction;

/// <summary>自检窗口的一行：Available=true/false=可用/不可用（状态徽标）；null=仅说明（Headline/Detail）。</summary>
public sealed record SelfCheckItem(string Label, string? SubLabel, bool? Available, string Detail, string? Headline = null);

public sealed record SelfCheckSection(string Title, IReadOnlyList<SelfCheckItem> Items);

/// <summary>
/// 自检数据采集（对齐 Python MainWindow._on_self_check）：只读探测外部工具、COM 引擎注册与系统打印机，
/// 不启动 Office、不发送打印任务、不写配置。
/// </summary>
public static class SelfCheckProbe
{
    public static IReadOnlyList<SelfCheckSection> Collect(
        Func<string?>? findLibreOffice = null,
        Func<string?>? findWkhtmltopdf = null,
        Func<string?>? findHeadlessBrowser = null,
        Func<string?>? findPandoc = null,
        Func<string, bool>? isComRegistered = null,
        Func<IReadOnlyList<string>>? listPrinters = null)
    {
        findLibreOffice ??= () => ExternalToolLocator.FindLibreOffice();
        findWkhtmltopdf ??= () => ExternalToolLocator.FindWkhtmltopdf();
        findHeadlessBrowser ??= () => ExternalToolLocator.FindHeadlessBrowser();
        findPandoc ??= () => ExternalToolLocator.FindPandoc();
        isComRegistered ??= IsComProgIdRegistered;
        listPrinters ??= ListInstalledPrinters;

        var libreOffice = SafeLocate(findLibreOffice);
        var wkhtmltopdf = SafeLocate(findWkhtmltopdf);
        var browser = SafeLocate(findHeadlessBrowser);
        var pandoc = SafeLocate(findPandoc);

        var tools = new List<SelfCheckItem>
        {
            ToolItem("LibreOffice", "Office → PDF", libreOffice),
            ToolItem("wkhtmltopdf", "HTML / Markdown → PDF", wkhtmltopdf),
            ToolItem("无头浏览器（Edge / Chrome）", "Markdown 公式 / 浏览器引擎", browser),
            ToolItem("Pandoc", "Markdown → HTML 中间格式", pandoc),
        };

        static SelfCheckItem ComItem(string label, string progId, Func<string, bool> probe)
        {
            bool ok;
            try { ok = probe(progId); }
            catch (Exception) { ok = false; }
            return new SelfCheckItem(label, null, ok, ok ? $"ProgID：{progId}（只查注册表，不启动 Office）" : $"未注册 ProgID：{progId}");
        }

        var com = new List<SelfCheckItem>
        {
            ComItem("Microsoft Word COM", "Word.Application", isComRegistered),
            ComItem("WPS Office COM", "KWps.Application", isComRegistered),
            ComItem("Microsoft PowerPoint COM", "PowerPoint.Application", isComRegistered),
            ComItem("WPS 演示 COM", "KWPP.Application", isComRegistered),
            ComItem("Microsoft Excel COM", "Excel.Application", isComRegistered),
            ComItem("WPS 表格 COM", "KET.Application", isComRegistered),
            new SelfCheckItem("LibreOffice 无头模式", null, libreOffice is not null, libreOffice ?? ""),
        };

        var cloudRules = new List<SelfCheckItem>
        {
            new("放行规则", null, null,
                "云端 .doc/.docx/.xls/.xlsx/.ppt/.pptx 一律用 LibreOffice（不执行宏）⇒ 打顾客 Office、表格、演示文稿需安装 LibreOffice",
                "顾客内容强制 LibreOffice"),
            new("管理员自打", null, null,
                "仅「订单类型=自打 且 文件由管理员上传」；COM 已禁用宏/弹窗/外链更新，Word/WPS 都不可用时自动降级 LibreOffice",
                "允许 Word/WPS COM"),
        };

        IReadOnlyList<string> printers;
        try { printers = listPrinters() ?? Array.Empty<string>(); }
        catch (Exception) { printers = Array.Empty<string>(); }
        var printerCount = printers.Count(name => !string.IsNullOrWhiteSpace(name));
        var printerItems = new List<SelfCheckItem>
        {
            new("打印机", null, printerCount > 0, $"共 {printerCount} 台"),
        };

        return new[]
        {
            new SelfCheckSection("外部工具", tools),
            new SelfCheckSection("COM 引擎", com),
            new SelfCheckSection("云端 Word 引擎", cloudRules),
            new SelfCheckSection("系统打印机", printerItems),
        };
    }

    private static string? SafeLocate(Func<string?> locate)
    {
        try
        {
            var found = locate();
            return string.IsNullOrWhiteSpace(found) ? null : found.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static SelfCheckItem ToolItem(string label, string subLabel, string? path) =>
        new(label, subLabel, path is not null, path ?? "");

    private static bool IsComProgIdRegistered(string progId)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            return Type.GetTypeFromProgID(progId) is not null;
        }
        catch (Exception exception) when (exception is PlatformNotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    private static IReadOnlyList<string> ListInstalledPrinters()
    {
        try
        {
            return PrinterSettings.InstalledPrinters.Cast<string>().ToList();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }
}
