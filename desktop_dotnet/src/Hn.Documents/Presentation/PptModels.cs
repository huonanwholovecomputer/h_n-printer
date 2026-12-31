using Hn.Core.Presentation;

namespace Hn.Documents.Presentation;

/// <summary>演示文稿转换引擎探测结果（只查注册表/可执行文件，绝不启动 Office）。</summary>
public sealed record PptEngineAvailability(bool PowerPoint, bool Wps, bool LibreOffice)
{
    public static PptEngineAvailability None { get; } = new(false, false, false);

    public bool Any => PowerPoint || Wps || LibreOffice;

    public bool IsAvailable(string? engine) => (engine ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        PptOptions.EnginePowerPoint => PowerPoint,
        PptOptions.EngineWps => Wps,
        PptOptions.EngineLibreOffice => LibreOffice,
        _ => false,
    };
}

/// <summary>演示文稿导出的稳定错误码（与结果 Code 一致）。</summary>
public static class PptErrorCodes
{
    public const string BadInput = "BAD_INPUT";
    public const string DocumentNotFound = "DOCUMENT_NOT_FOUND";
    public const string UnsupportedFormat = "UNSUPPORTED_FORMAT";
    public const string EmptyFile = "EMPTY_FILE";
    public const string Encrypted = "ENCRYPTED";
    public const string InvalidFormat = "INVALID_FORMAT";
    public const string CorruptFile = "CORRUPT_FILE";
    public const string BadOutput = "BAD_OUTPUT";
    public const string WriteFailed = "WRITE_FAILED";
    public const string Cancelled = "CANCELLED";
    public const string Timeout = "TIMEOUT";
    public const string ComUnsupported = "COM_UNSUPPORTED";
    public const string ComNotInstalled = "COM_NOT_INSTALLED";
    public const string ComBusy = "COM_BUSY";
    public const string ComHardeningFailed = "COM_HARDENING_FAILED";
    public const string ComFailed = "COM_FAILED";
    public const string ConvertFailed = "CONVERT_FAILED";
    public const string WpsNotesUnsupported = "WPS_NOTES_UNSUPPORTED";
    public const string NoEngineAvailable = "NO_ENGINE_AVAILABLE";
    public const string AllEnginesFailed = "ALL_ENGINES_FAILED";
    public const string ToolNotFound = "TOOL_NOT_FOUND";
}

/// <summary>演示文稿预检失败（Code 为稳定错误码，Message 为中文可读说明）。</summary>
public sealed class PptExportException : Exception
{
    public PptExportException(string code, string message, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>预检结果（非抛出版本）。</summary>
public sealed record PptValidationResult(bool Ok, string? Code, string? Error, string Extension)
{
    public static PptValidationResult Success(string extension) => new(true, null, null, extension);
}

/// <summary>
/// 演示文稿 → PDF 转换结果。Engine = powerpoint / wps / libreoffice / none；
/// OptionsHonored = 用户要求的版式选项是否全部生效；Warning 为中文降级说明；
/// CacheHit = 命中转换缓存（未调用引擎）；Fallback = 走了 LibreOffice 兜底。
/// </summary>
public sealed record PptExportResult(
    bool Ok,
    string? Error,
    string? Code,
    string Engine,
    string Layout,
    string PdfPath,
    string? Warning = null,
    bool OptionsHonored = true,
    bool CacheHit = false,
    bool Fallback = false,
    int SlideCount = 0,
    double ElapsedSeconds = 0,
    IReadOnlyDictionary<string, bool>? OptionsApplied = null,
    IReadOnlyDictionary<string, bool>? Hardened = null,
    Exception? Failure = null,
    string? AuthorEngine = null)
{
    public string EngineLabel => PptOptions.EngineLabel(Engine);

    public static PptExportResult Fail(
        string code,
        string error,
        string outputPath,
        string engine = "none",
        string layout = "slides",
        string? warning = null,
        Exception? failure = null,
        double elapsedSeconds = 0,
        IReadOnlyDictionary<string, bool>? optionsApplied = null,
        IReadOnlyDictionary<string, bool>? hardened = null) =>
        new(
            Ok: false,
            Error: error,
            Code: code,
            Engine: engine,
            Layout: layout,
            PdfPath: outputPath ?? string.Empty,
            Warning: warning,
            OptionsHonored: true,
            CacheHit: false,
            Fallback: false,
            SlideCount: 0,
            ElapsedSeconds: elapsedSeconds,
            OptionsApplied: optionsApplied,
            Hardened: hardened,
            Failure: failure);
}

/// <summary>缓存索引中每个 key 的元数据（engine/options/hash/time 等）。</summary>
public sealed record PptCacheMetadata
{
    public string Engine { get; init; } = string.Empty;
    public string Layout { get; init; } = PptOptions.LayoutSlides;
    public string SourceMd5 { get; init; } = string.Empty;
    public string ImageOrientation { get; init; } = PptOptions.OrientationAuto;
    public string OptionsSignature { get; init; } = string.Empty;
    public string? OptionsJson { get; init; }
    public bool OptionsHonored { get; init; } = true;
    public string? Warning { get; init; }
    public int SlideCount { get; init; }
    public bool Fallback { get; init; }
    public string? PdfSha256 { get; init; }
    public long PdfBytes { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>缓存命中信息。</summary>
public sealed record PptCacheHit(string PdfPath, string Key, string Engine, PptCacheMetadata Metadata);
