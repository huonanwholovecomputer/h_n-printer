using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Hn.Core.Presentation;
using Hn.Documents.External;

namespace Hn.Documents.Presentation;

/// <summary>
/// 演示文稿（.ppt/.pptx/.dps/.odp）PDF 转换入口（Python ppt_printer.py 的 C# 实现）。
///   · 引擎链：PowerPoint COM → WPS 演示 COM → LibreOffice（.dps 跳过 PowerPoint；
///     .odp 同样走三级链；云端 FromCloud 且未 AllowCloudCom 强制只用 LibreOffice）；
///   · 完整版式选项（PptLayoutOptions）：幻灯片/讲义/备注/大纲、张数、顺序、方向、加框、隐藏页；
///   · PPT 转换缓存隔离（PptConversionCache）：按引擎 + 版式签名 + 方向分 key，只写实际成功引擎 key；
///   · 源文件只读：实际转换前复制到临时副本，结束后清理，源字节不变。
/// </summary>
public static partial class PptPrinter
{
    private static readonly string[] EngineOrder =
    {
        PptOptions.EnginePowerPoint,
        PptOptions.EngineWps,
        PptOptions.EngineLibreOffice,
    };

    private static readonly object ProbeGate = new();
    private static PptEngineAvailability? _probeCache;

    /// <summary>探测本机可用引擎（缓存；COM 只查注册表 ProgID，不启动 Office；LO 查可执行文件）。</summary>
    public static PptEngineAvailability GetAvailability()
    {
        if (ProbeEnvironmentOverrideActive())
        {
            return ProbeCore();
        }

        lock (ProbeGate)
        {
            return _probeCache ??= ProbeCore();
        }
    }

    /// <summary>强制重新探测本机引擎可用性并更新缓存（测试/设置页刷新用）。</summary>
    public static PptEngineAvailability ProbeEngines()
    {
        var result = ProbeCore();
        if (!ProbeEnvironmentOverrideActive())
        {
            lock (ProbeGate)
            {
                _probeCache = result;
            }
        }

        return result;
    }

    /// <summary>清空探测缓存（测试用）。</summary>
    public static void ResetProbeCache()
    {
        lock (ProbeGate)
        {
            _probeCache = null;
        }
    }

    /// <summary>可用引擎（按固定优先级 PowerPoint → WPS → LibreOffice 过滤）。</summary>
    public static IReadOnlyList<string> GetLiveEngines()
    {
        var availability = GetAvailability();
        return EngineOrder.Where(engine => availability.IsAvailable(engine)).ToList();
    }

    /// <summary>作者引擎检测（对齐 Python author_engine）：powerpoint / wps / ""。</summary>
    public static string AuthorEngine(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".dps")
        {
            return PptOptions.EngineWps;
        }

        if (ext == ".pptx")
        {
            return PptxAuthorEngine(path);
        }

        if (ext == ".ppt")
        {
            return ReadPptLastEditor(path);
        }

        return string.Empty;
    }

    /// <summary>演示文稿预检（空/加密/格式）；失败抛 <see cref="PptExportException"/>。</summary>
    public static void Validate(string? path) => PptSourceValidator.Validate(path);

    /// <summary>演示文稿预检（不抛出版本）。</summary>
    public static PptValidationResult ValidateSource(string? path) => PptSourceValidator.Check(path);

    /// <summary>
    /// 演示文稿 → PDF（同步入口，等价于 <see cref="ExportToPdfAsync(PptPrinterBackend, string, string, PptLayoutOptions?, bool, bool, string?, string?, string, string?, CancellationToken)"/>）。
    /// </summary>
    public static PptExportResult ExportToPdf(
        string inputPath,
        string outputPdfPath,
        PptLayoutOptions? options = null,
        bool fromCloud = false,
        bool allowCloudCom = false,
        string? preferredEngine = null,
        string? cacheDirectory = null,
        string imageOrientation = "auto",
        string? libreOfficePath = null,
        CancellationToken cancellationToken = default) =>
        ExportToPdfAsync(
            PptPrinterBackend.Default,
            inputPath,
            outputPdfPath,
            options,
            fromCloud,
            allowCloudCom,
            preferredEngine,
            cacheDirectory,
            imageOrientation,
            libreOfficePath,
            cancellationToken).GetAwaiter().GetResult();

    /// <summary>演示文稿 → PDF（异步入口，供 DocumentConversionService 调用）。</summary>
    public static Task<PptExportResult> ExportToPdfAsync(
        string inputPath,
        string outputPdfPath,
        PptLayoutOptions? options = null,
        bool fromCloud = false,
        bool allowCloudCom = false,
        string? preferredEngine = null,
        string? cacheDirectory = null,
        string imageOrientation = "auto",
        string? libreOfficePath = null,
        CancellationToken cancellationToken = default) =>
        ExportToPdfAsync(
            PptPrinterBackend.Default,
            inputPath,
            outputPdfPath,
            options,
            fromCloud,
            allowCloudCom,
            preferredEngine,
            cacheDirectory,
            imageOrientation,
            libreOfficePath,
            cancellationToken);

    internal static Task<PptExportResult> ExportToPdfAsync(
        PptPrinterBackend backend,
        string inputPath,
        string outputPdfPath,
        PptLayoutOptions? options = null,
        bool fromCloud = false,
        bool allowCloudCom = false,
        string? preferredEngine = null,
        string? cacheDirectory = null,
        string imageOrientation = "auto",
        string? libreOfficePath = null,
        CancellationToken cancellationToken = default) =>
        PptExportPipeline.ExportAsync(
            backend,
            inputPath,
            outputPdfPath,
            options,
            fromCloud,
            allowCloudCom,
            preferredEngine,
            cacheDirectory,
            imageOrientation,
            libreOfficePath,
            cancellationToken);

    internal static string NormalizeEngineName(string? raw)
    {
        var text = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return text switch
        {
            "powerpoint" or "pp" or "ppt" or "mspowerpoint" or "powerpnt" => PptOptions.EnginePowerPoint,
            "wps" or "wpp" or "kwpp" or "wps-ppt" or "wps演示" => PptOptions.EngineWps,
            "libreoffice" or "lo" or "soffice" => PptOptions.EngineLibreOffice,
            _ => string.Empty,
        };
    }

    /// <summary>PpPrintOutputType 映射：slides=1；handouts 1→10/2→2/3→3/4→8/6→4/9→9；notes=5；outline=6。</summary>
    internal static int OutputTypeCode(string? layout, int slidesPerPage)
    {
        return (layout ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            PptOptions.LayoutSlides => 1,
            PptOptions.LayoutHandouts => slidesPerPage switch
            {
                1 => 10,
                2 => 2,
                3 => 3,
                4 => 8,
                6 => 4,
                9 => 9,
                _ => 8,
            },
            PptOptions.LayoutNotes => 5,
            _ => 6,
        };
    }

    /// <summary>PpPrintHandoutOrder：horizontal=2，vertical=1。</summary>
    internal static int HandoutOrderCode(string? order) =>
        (order ?? string.Empty).Trim().ToLowerInvariant() == PptOptions.OrderHorizontal ? 2 : 1;

    /// <summary>按扩展名 / 首选引擎 / 云端策略给出候选引擎顺序（尚未按可用性过滤）。</summary>
    internal static IReadOnlyList<string> BuildEngineOrder(
        string extension,
        string? preferredEngine,
        bool fromCloud,
        bool allowCloudCom)
    {
        if (fromCloud && !allowCloudCom)
        {
            return new[] { PptOptions.EngineLibreOffice };
        }

        var prefer = NormalizeEngineName(preferredEngine);
        if (extension.Equals(".dps", StringComparison.OrdinalIgnoreCase))
        {
            return prefer == PptOptions.EngineLibreOffice
                ? new[] { PptOptions.EngineLibreOffice, PptOptions.EngineWps }
                : new[] { PptOptions.EngineWps, PptOptions.EngineLibreOffice };
        }

        if (prefer.Length == 0)
        {
            return EngineOrder.ToArray();
        }

        var order = new List<string> { prefer };
        order.AddRange(EngineOrder.Where(engine => !string.Equals(engine, prefer, StringComparison.Ordinal)));
        return order;
    }

    internal static PptEngineAvailability ProbeCore() => ProbeCore(libreOfficePath: null);

    internal static PptEngineAvailability ProbeWithLibreOfficePath(string? explicitPath) => ProbeCore(explicitPath);

    private static PptEngineAvailability ProbeCore(string? libreOfficePath)
    {
        if (IsTruthy(Environment.GetEnvironmentVariable("HN_NO_ENGINE_PROBE")))
        {
            return PptEngineAvailability.None;
        }

        var comEnabled = ComEnabledByEnvironment();
        var powerpoint = comEnabled && IsProgIdRegistered("PowerPoint.Application");
        var wps = comEnabled && IsProgIdRegistered("KWPP.Application");
        var libreOffice = ExternalToolLocator.FindLibreOffice(libreOfficePath) is not null;
        return new PptEngineAvailability(powerpoint, wps, libreOffice);
    }

    internal static bool ComEnabledByEnvironment()
    {
        var raw = Environment.GetEnvironmentVariable("HN_OFFICE_COM");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        return IsTruthy(raw);
    }

    private static bool ProbeEnvironmentOverrideActive() =>
        IsTruthy(Environment.GetEnvironmentVariable("HN_NO_ENGINE_PROBE"))
        || (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HN_OFFICE_COM"))
            && !ComEnabledByEnvironment());

    private static bool IsProgIdRegistered(string progId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            return Type.GetTypeFromProgID(progId) is not null;
        }
        catch (Exception exception) when (exception is PlatformNotSupportedException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    private static bool IsTruthy(string? raw)
    {
        var text = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return text is "1" or "true" or "yes" or "on";
    }

    private static string PptxAuthorEngine(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.GetEntry("docProps/app.xml");
            if (entry is null)
            {
                return string.Empty;
            }

            using var stream = entry.Open();
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
            };
            using var reader = XmlReader.Create(stream, settings);
            var document = XDocument.Load(reader);
            var application = document.Descendants()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "Application", StringComparison.Ordinal));
            var text = (application?.Value ?? string.Empty).Trim().ToLowerInvariant();
            if (text.Length == 0)
            {
                return string.Empty;
            }

            if (text.Contains("wps", StringComparison.Ordinal) || text.Contains("kingsoft", StringComparison.Ordinal))
            {
                return PptOptions.EngineWps;
            }

            if (text.Contains("powerpoint", StringComparison.Ordinal) || text.Contains("microsoft office", StringComparison.Ordinal))
            {
                return PptOptions.EnginePowerPoint;
            }

            return string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or ArgumentException)
        {
            return string.Empty;
        }
    }

    private static string ReadPptLastEditor(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length <= 0)
            {
                return string.Empty;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }

        var wpsPatterns = new List<byte[]>();
        foreach (var marker in new[] { "WPS Office", "Kingsoft" })
        {
            wpsPatterns.AddRange(Variants(marker));
        }

        // 2026-12 实测：WPS 保存的 .ppt 不一定写 WPS/Kingsoft，但会有 UTF-16LE 的 "WPP" 痕迹；
        // ASCII "WPP" 太短容易误判，只认 UTF-16LE。WPP 优先于通用词 PowerPoint（WPS 也会写后者）。
        wpsPatterns.Add(Encoding.Unicode.GetBytes("WPP"));
        var pptPatterns = new List<byte[]>();
        foreach (var marker in new[] { "Microsoft PowerPoint", "Microsoft Office PowerPoint", "PowerPoint" })
        {
            pptPatterns.AddRange(Variants(marker));
        }

        var maxLength = wpsPatterns.Concat(pptPatterns).Max(pattern => pattern.Length);
        var overlap = maxLength + 2;
        var foundWps = false;
        var foundPpt = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var chunk = new byte[1 << 20];
            var tail = Array.Empty<byte>();
            while (true)
            {
                var read = stream.Read(chunk, 0, chunk.Length);
                if (read <= 0)
                {
                    break;
                }

                var buffer = new byte[tail.Length + read];
                Buffer.BlockCopy(tail, 0, buffer, 0, tail.Length);
                Buffer.BlockCopy(chunk, 0, buffer, tail.Length, read);
                if (!foundPpt && pptPatterns.Any(pattern => buffer.AsSpan().IndexOf(pattern) >= 0))
                {
                    foundPpt = true;
                }

                if (!foundWps && wpsPatterns.Any(pattern => buffer.AsSpan().IndexOf(pattern) >= 0))
                {
                    foundWps = true;
                }

                if (foundWps)
                {
                    break;
                }

                if (buffer.Length > overlap)
                {
                    var next = new byte[overlap];
                    Buffer.BlockCopy(buffer, buffer.Length - overlap, next, 0, overlap);
                    tail = next;
                }
                else
                {
                    tail = buffer;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }

        if (foundWps)
        {
            return PptOptions.EngineWps;
        }

        return foundPpt ? PptOptions.EnginePowerPoint : string.Empty;
    }

    private static IEnumerable<byte[]> Variants(string marker)
    {
        var seen = new List<byte[]>();
        foreach (var form in new[] { marker, marker.ToLowerInvariant(), marker.ToUpperInvariant() })
        {
            foreach (var bytes in new[] { Encoding.ASCII.GetBytes(form), Encoding.Unicode.GetBytes(form) })
            {
                if (!seen.Any(existing => existing.AsSpan().SequenceEqual(bytes)))
                {
                    seen.Add(bytes);
                    yield return bytes;
                }
            }
        }
    }
}
