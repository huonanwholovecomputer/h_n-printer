using Hn.Documents.External;
using Hn.Documents.Generation;
using Hn.Core.Presentation;
using Hn.Documents.Presentation;
using UglyToad.PdfPig;

namespace Hn.Documents.Conversion;

public sealed record DocumentConversionOptions
{
    /// <summary>图片方向 auto/landscape/portrait，透传 <see cref="ImageToPdfOptions.Orientation"/>。</summary>
    public string ImageOrientation { get; init; } = "auto";

    public PdfTextOptions? TextOptions { get; init; }

    public PdfCsvOptions? CsvOptions { get; init; }

    public string? LibreOfficePath { get; init; }

    public string? WkhtmltopdfPath { get; init; }

    /// <summary>Markdown 引擎：auto（默认；含公式走无头浏览器+KaTeX，否则 wkhtmltopdf）/ wkhtmltopdf / browser。</summary>
    public string MarkdownEngine { get; init; } = "auto";

    public string? BrowserPath { get; init; }

    /// <summary>Excel 表格版式（来自主窗口右侧「表格版式」，仅 .xls/.xlsx 等表格走 COM 转换时应用；null = 保持工作簿原样）。</summary>
    public XlsxLayoutOptions? XlsxLayout { get; init; }

    public string? PandocPath { get; init; }

    /// <summary>来源标记（S1-04 预留）：true=云端顾客文件，Office 默认禁止 COM 只走 LibreOffice。</summary>
    public bool FromCloud { get; init; }

    /// <summary>管理员上传文件的显式 COM 放行位（预留；默认 false）。</summary>
    public bool AllowCloudCom { get; init; }

    /// <summary>显式 Office 转换引擎偏好（空/auto=默认；word/wps/libreoffice/excel/wps-excel）。</summary>
    public string OfficeEngine { get; init; } = "";

    /// <summary>演示文稿版式（.ppt/.pptx/.dps/.odp；null = 默认每页 1 张幻灯片）。</summary>
    public PptLayoutOptions? PptLayout { get; init; }

    /// <summary>PPT 转换缓存目录（非空才启用缓存；key = md5 + 方向 + 引擎 + 版式签名）。</summary>
    public string? ConversionCacheDirectory { get; init; }

    /// <summary>测试注入点：覆盖 PptPrinter 的探测/COM runner/外部进程 runner。</summary>
    internal PptPrinterBackend? PptBackend { get; init; }
}

/// <summary>主窗口表格版式面板保存到 FileRow.AgentXlsxOptionsJson 的字段（paper_size/orientation/fit/print_range/center_h/header/footer/sheet）。</summary>
public sealed record XlsxLayoutOptions
{
    public string PaperSize { get; init; } = "A4";
    public string Orientation { get; init; } = "";
    public string Fit { get; init; } = "none";
    public string PrintRange { get; init; } = "active";
    public bool CenterH { get; init; }
    public string Header { get; init; } = "";
    public string Footer { get; init; } = "";
    public string Sheet { get; init; } = "";
}

/// <summary>统一转换结果：Engine = text/csv/image/markdown/powerpoint/wps/libreoffice/none；失败带可读中文 Error 与稳定 Code。</summary>
public sealed record DocumentConversionResult(
    bool Ok,
    string? Error,
    string OutputPath,
    string Engine,
    string? Code = null,
    Exception? Failure = null,
    int PageCount = 0,
    int RemovedRemoteRefs = 0,
    bool OptionsHonored = true,
    string? Warning = null,
    bool CacheHit = false);

/// <summary>
/// 文档转换门面（P1-03）：按扩展名路由到纯 C# 转换器或外部工具适配器，对齐 Python UniversalConverter.CONVERSION_MAP：
///   · .txt/.csv → PdfGenerator（UTF-8/UTF-16/UTF-32 BOM 自动识别；GBK 暂不自动回退，明确报 TEXT_DECODE_FAILED）；
///   · .png/.jpg/.jpeg/.bmp → ImagePdfConverter（EXIF 摆正、方向/等比居中）；
///   · .md → MarkdownToPdfConverter（含公式明确 MARKDOWN_MATH_UNSUPPORTED）；
///   · .doc/.docx/.xls/.xlsx/.wps/.rtf/.et → Office 编排（.docx 先剥离外部引用）；
///   · .ppt/.pptx/.dps/.odp → PptPrinter（PowerPoint COM → WPS 演示 COM → LibreOffice + 版式选项 + 缓存隔离）；
///   · .html/.htm → 按 D-2 永久拒绝直接转换（HTML_FILE_REJECTED），只能经 Markdown 内部管线；
///   · 其余（含 GIF/TIFF/WebP 图片，C# 版暂未实现）→ UNSUPPORTED_FORMAT。
/// 注意：旧 Office 编排的 Word/WPS COM 默认仅在 HN_OFFICE_COM=1 时启用；表格版式由 XlsxLayout 驱动。
/// </summary>
public static class DocumentConversionService
{
    private static readonly HashSet<string> OfficeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".xls", ".xlsx", ".wps", ".rtf", ".et",
    };

    private static readonly HashSet<string> PresentationExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ppt", ".pptx", ".dps", ".odp",
    };

    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp",
    };

    private static readonly HashSet<string> HtmlExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm",
    };

    private static readonly HashSet<string> ExternalImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".gif", ".webp", ".tif", ".tiff",
    };

    /// <summary>主窗口可先转换再打印的输入扩展名（HTML 仍永久拒绝；演示文稿支持 .ppt/.pptx/.dps/.odp；.txt/.csv/图片/Markdown 走既有管线）。</summary>
    public static bool IsPrintableSource(string? path)
    {
        var ext = Path.GetExtension(path ?? "");
        return ext is ".pdf" or ".txt" or ".csv" or ".png" or ".jpg" or ".jpeg" or ".bmp" or ".md" or ".gif" or ".webp" or ".tif" or ".tiff"
            || OfficeExtensions.Contains(ext)
            || PresentationExtensions.Contains(ext);
    }

    public static async Task<DocumentConversionResult> ConvertFileAsync(
        string inputPath,
        string outputPdfPath,
        DocumentConversionOptions? options = null,
        IExternalProcessRunner? runner = null,
        CancellationToken cancellationToken = default)
    {
        var opt = options ?? new DocumentConversionOptions();
        if (!string.IsNullOrWhiteSpace(inputPath) && Directory.Exists(inputPath))
        {
            return Fail("BAD_INPUT", $"输入路径是目录而不是文件：{inputPath}", outputPdfPath, "none");
        }

        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
        {
            return Fail("DOCUMENT_NOT_FOUND", $"要转换的文件不存在：{inputPath}", outputPdfPath, "none");
        }

        if (string.IsNullOrWhiteSpace(outputPdfPath))
        {
            return Fail("BAD_OUTPUT", "输出 PDF 路径不能为空", outputPdfPath, "none");
        }

        var inputFull = Path.GetFullPath(inputPath);
        var outputFull = Path.GetFullPath(outputPdfPath);
        if (string.Equals(inputFull, outputFull, StringComparison.OrdinalIgnoreCase))
        {
            return Fail("BAD_OUTPUT", "输出路径不能与输入文件相同", outputFull, "none");
        }

        var ext = Path.GetExtension(inputFull);
        try
        {
            if (string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase))
            {
                return await ConvertTextAsync(inputFull, outputFull, opt, cancellationToken).ConfigureAwait(false);
            }

            if (string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase))
            {
                var generated = PdfGenerator.CreateFromCsv(inputFull, outputFull, opt.CsvOptions);
                return FromPdfGeneration(generated, outputFull, "csv");
            }

            if (SupportedImageExtensions.Contains(ext))
            {
                var converted = ImagePdfConverter.Convert(inputFull, outputFull, new ImageToPdfOptions
                {
                    Orientation = opt.ImageOrientation,
                }, cancellationToken);
                return converted.Ok
                    ? new DocumentConversionResult(true, null, converted.OutputPath ?? outputFull, "image", PageCount: converted.PageCount)
                    : new DocumentConversionResult(false, converted.Error, outputFull, "image", "CONVERT_FAILED", converted.Failure, 0);
            }

            if (string.Equals(ext, ".md", StringComparison.OrdinalIgnoreCase))
            {
                var result = await MarkdownToPdfConverter.ConvertFileAsync(
                    inputFull,
                    outputFull,
                    runner,
                    opt.WkhtmltopdfPath,
                    cancellationToken,
                    opt.MarkdownEngine,
                    opt.BrowserPath,
                    opt.PandocPath).ConfigureAwait(false);
                var pages = result.Ok ? TryCountPdfPages(result.OutputPath) : 0;
                return new DocumentConversionResult(result.Ok, result.Error, result.OutputPath, "markdown", result.Code, result.Failure, pages, result.RemovedRemoteRefs);
            }

            if (ExternalImageExtensions.Contains(ext))
            {
                // GIF / WebP / TIFF（含多帧 TIFF）只走本机 LibreOffice，不经过 Office COM 编排（避免误喂 Word/WPS 文字）。
                // 不套用 ImageOrientation（仅纯 C# PNG/JPEG/BMP 路径支持）。
                var result = await LibreOfficeConverter.ConvertAsync(
                    inputFull,
                    outputFull,
                    runner,
                    opt.LibreOfficePath,
                    cancellationToken).ConfigureAwait(false);
                var pages = result.Ok ? TryCountPdfPages(result.OutputPath) : 0;
                return new DocumentConversionResult(result.Ok, result.Error, result.OutputPath, "libreoffice", result.Code, result.Failure, pages);
            }

            if (PresentationExtensions.Contains(ext))
            {
                var backend = opt.PptBackend ?? PptPrinterBackend.Default;
                if (runner is not null)
                {
                    backend = backend with { ExternalRunner = runner };
                }

                var result = await PptPrinter.ExportToPdfAsync(
                    backend,
                    inputFull,
                    outputFull,
                    opt.PptLayout,
                    opt.FromCloud,
                    opt.AllowCloudCom,
                    opt.OfficeEngine,
                    opt.ConversionCacheDirectory,
                    opt.ImageOrientation,
                    opt.LibreOfficePath,
                    cancellationToken).ConfigureAwait(false);
                var pages = result.Ok ? TryCountPdfPages(result.PdfPath) : 0;
                return new DocumentConversionResult(
                    result.Ok,
                    result.Error,
                    result.Ok ? result.PdfPath : outputFull,
                    string.IsNullOrEmpty(result.Engine) ? "none" : result.Engine,
                    result.Code,
                    result.Failure,
                    pages,
                    0,
                    result.OptionsHonored,
                    result.Warning,
                    result.CacheHit);
            }

            if (OfficeExtensions.Contains(ext))
            {
                var orchestrator = OfficeConversionOrchestrator.CreateDefault(
                    opt.LibreOfficePath,
                    runner,
                    new OfficeConversionOptions(opt.FromCloud, opt.AllowCloudCom)
                    {
                        XlsxLayout = opt.XlsxLayout,
                        PreferredEngine = opt.OfficeEngine,
                    });
                var result = await orchestrator.ConvertAsync(inputFull, outputFull, cancellationToken).ConfigureAwait(false);
                var pages = result.Ok ? TryCountPdfPages(result.OutputPath) : 0;
                return new DocumentConversionResult(result.Ok, result.Error, result.OutputPath, result.Engine ?? "libreoffice", result.Code, result.Failure, pages);
            }

            if (HtmlExtensions.Contains(ext))
            {
                return Fail(
                    "HTML_FILE_REJECTED",
                    "按 D-2 决议永久拒绝直接转换 HTML 文件（.html/.htm）；请另存为 PDF/DOCX，或改传 Markdown (.md)。",
                    outputFull,
                    "none");
            }

            var extText = string.IsNullOrEmpty(ext) ? "无扩展名" : ext;
            return Fail("UNSUPPORTED_FORMAT", $"不支持的文件类型：{extText}", outputFull, "none");
        }
        catch (OperationCanceledException exception)
        {
            return new DocumentConversionResult(false, "转换已取消", outputFull, EngineForExtension(ext), "CANCELLED", exception);
        }
    }

    private static async Task<DocumentConversionResult> ConvertTextAsync(
        string inputFull,
        string outputFull,
        DocumentConversionOptions opt,
        CancellationToken cancellationToken)
    {
        string text;
        try
        {
            // BOM（UTF-16/32/UTF-8）→ 无 BOM UTF-16 嗅探 → UTF-8 → GBK → Latin-1 兜底；换行归一化（对齐 Python _read_text_auto）。
            cancellationToken.ThrowIfCancellationRequested();
            text = TextFileDecoder.ReadTextAuto(inputFull);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new DocumentConversionResult(false, $"读取文本文件失败：{exception.Message}", outputFull, "text", "READ_FAILED", exception);
        }

        var generated = PdfGenerator.CreateFromText(text, outputFull, opt.TextOptions);
        return FromPdfGeneration(generated, outputFull, "text");
    }

    private static DocumentConversionResult FromPdfGeneration(PdfGenerationResult generated, string outputFull, string engine) =>
        generated.Ok
            ? new DocumentConversionResult(true, null, generated.OutputPath ?? outputFull, engine, PageCount: generated.PageCount)
            : new DocumentConversionResult(false, generated.Error, outputFull, engine, "CONVERT_FAILED", generated.Failure, 0);

    private static string EngineForExtension(string ext)
    {
        if (string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase)) return "text";
        if (string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase)) return "csv";
        if (SupportedImageExtensions.Contains(ext)) return "image";
        if (ExternalImageExtensions.Contains(ext)) return "libreoffice";
        if (string.Equals(ext, ".md", StringComparison.OrdinalIgnoreCase)) return "markdown";
        if (PresentationExtensions.Contains(ext)) return "none";
        if (OfficeExtensions.Contains(ext)) return "libreoffice";
        return "none";
    }

    /// <summary>外部工具产物页数回填（markdown/LibreOffice）；PdfPig 打不开时退回 0，不改变转换已成功的结论。</summary>
    private static int TryCountPdfPages(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return 0;
        }

        try
        {
            using var document = PdfDocument.Open(path);
            return document.NumberOfPages;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static DocumentConversionResult Fail(string code, string error, string? outputPath, string engine) =>
        new(false, error, outputPath ?? string.Empty, engine, code);
}
