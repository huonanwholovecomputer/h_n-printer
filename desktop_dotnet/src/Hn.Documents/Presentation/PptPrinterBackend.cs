using Hn.Documents.External;

namespace Hn.Documents.Presentation;

/// <summary>
/// 运行器接口：PowerPoint / WPS 演示的 COM 导出（真实实现 <see cref="OutOfProcessPresentationComRunner"/>，
/// 测试可注入假实现验证引擎链/降级/云端拦截而不启动真实 Office）。
/// </summary>
internal interface IPptComRunner
{
    PptComRunResult Run(
        string engine,
        string progId,
        string inputPath,
        string outputPdfPath,
        Hn.Core.Presentation.PptLayoutOptions options,
        bool fromCloud,
        TimeSpan timeout,
        CancellationToken cancellationToken);
}

internal sealed record PptComRunResult(
    bool Ok,
    string? Error,
    string? Code = null,
    bool TimedOut = false,
    bool Cancelled = false,
    int KilledProcesses = 0,
    IReadOnlyDictionary<string, bool>? OptionsApplied = null,
    IReadOnlyDictionary<string, bool>? Hardened = null,
    string? Warning = null,
    int SlideCount = 0,
    double SlideAspect = 0,
    string? Layout = null)
{
    public bool OptionsHonored =>
        OptionsApplied is null || OptionsApplied.Count == 0 || OptionsApplied.Values.All(value => value);
}

/// <summary>PptPrinter 的可注入依赖（测试用；生产默认走真实探测/COM runner/LibreOffice）。</summary>
internal sealed record PptPrinterBackend
{
    public static PptPrinterBackend Default { get; } = new();

    /// <summary>覆盖引擎探测（null = 走 PptPrinter.GetAvailability 缓存探测）。</summary>
    public Func<PptEngineAvailability>? Probe { get; init; }

    /// <summary>覆盖 COM runner（null = 真实 OutOfProcessPresentationComRunner）。</summary>
    public IPptComRunner? ComRunner { get; init; }

    /// <summary>覆盖外部进程 runner（LibreOffice 转换用）。</summary>
    public IExternalProcessRunner? ExternalRunner { get; init; }

    /// <summary>覆盖 LibreOffice 可执行文件定位（参数为显式路径，返回 null/空=未找到）。</summary>
    public Func<string?, string?>? LibreOfficeLocator { get; init; }

    /// <summary>COM 超时（默认 120 秒）。</summary>
    public TimeSpan? ComTimeout { get; init; }

    /// <summary>LibreOffice 是否可用时使用的探测覆盖（用于测试显式路径）。</summary>
    public Func<string?, PptEngineAvailability>? ProbeWithLibreOfficePath { get; init; }
}
