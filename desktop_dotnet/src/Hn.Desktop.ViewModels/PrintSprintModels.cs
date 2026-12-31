using Hn.Printing;
using Hn.Persistence;

namespace Hn.Desktop.ViewModels;

/// <summary>主窗口打印后端：默认 RecordOnly（只录单不出纸）；WinGdi 必须同时 PhysicalPrintConfirmed=true。</summary>
public enum PrintExecutionBackend
{
    RecordOnly,
    WinGdi,
}

public sealed record PrintSafetyGate(
    PrintExecutionBackend Backend = PrintExecutionBackend.RecordOnly,
    bool PhysicalPrintConfirmed = false,
    string PrinterName = "")
{
    public bool IsPhysical => Backend == PrintExecutionBackend.WinGdi;
    public bool PhysicalAllowed => IsPhysical && PhysicalPrintConfirmed && !string.IsNullOrWhiteSpace(PrinterName);
}

public enum PrintJobPhase
{
    Pending,
    Running,
    AwaitingOperator,
    ReadyForPass2,
    Completed,
    Skipped,
    Failed,
    Queued,
}

/// <summary>一个主窗口打印任务的纯数据描述（不依赖 WPF/Engine DTO；本地单与云任务共用）。</summary>
public sealed record PrintSprintJob
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string SourcePath { get; init; } = "";
    public string StagedPath { get; init; } = "";
    /// <summary>order_files.file_name / 列表展示名；本地单缩略图键只能用它（硬规矩 16）。</summary>
    public string DisplayName { get; init; } = "";
    public string? OrderNumber { get; init; }
    public int? CloudTaskId { get; init; }
    public string? CloudFileId { get; init; }
    public string? OwnerName { get; init; }
    public bool IsAdminPrint { get; init; }
    public string PageRange { get; init; } = "";
    public IReadOnlyList<int> Pages { get; init; } = Array.Empty<int>();
    public int Copies { get; init; } = 1;
    public PrintSequenceMode Mode { get; init; } = PrintSequenceMode.Simplex;
    public string First { get; init; } = "odd";
    public bool ReverseSecond { get; init; } = true;
    public bool SecondRotate180 { get; init; } = true;
    public string PrinterName { get; init; } = "";
    public string Paper { get; init; } = "A4";
    public string Orientation { get; init; } = "portrait";
    public string DuplexMode { get; init; } = "";
    public bool Monochrome { get; init; } = true;
    /// <summary>颜色模式：grayscale(默认)/bw/color；有效值见 <see cref="EffectiveColorMode"/>（兼容旧 Monochrome）。</summary>
    public string ColorMode { get; init; } = Hn.Core.Printing.ColorModes.Default;
    /// <summary>每版页数 N-up（1/2/4/6/8/16；仅 NupLayout.Applies 的格式生效）。</summary>
    public int PagesPerSheet { get; init; } = 1;
    /// <summary>多份对照（true=逐份 1,2 1,2；false=逐页/逐张连续）。</summary>
    public bool Collate { get; init; } = true;
    /// <summary>订单/文件原始总页数（云端回执 page_count 用；0=未知，由调用方回退 Pages.Count）。</summary>
    public int SourcePageCount { get; init; }
    /// <summary>有效颜色：显式 bw/color 优先；grayscale + Monochrome=false ⇒ color；否则 grayscale。</summary>
    public string EffectiveColorMode => PrintColorResolver.Effective(ColorMode, Monochrome);
    public int ChunkSides { get; init; } = 40;
    public int ChunkThreshold { get; init; } = 60;
    public int ChunkPauseMs { get; init; } = 400;
    public int DrainTimeoutSeconds { get; init; } = 180;
    public bool HealthGate { get; init; } = true;
    public int? RetentionHours { get; init; }
    /// <summary>捆绑集合分组 ID（空 = 未捆绑；空白拆单时整组视为不可拆块）。</summary>
    public string BundleId { get; init; } = "";
    /// <summary>单面页多段规格（空 = 无；如 "1" 或 "1,16-23"，供空白率统计与拆单识别）。</summary>
    public string SimplexPages { get; init; } = "";
    /// <summary>Markdown 引擎（空=未指定/按全局；仅影响 .md 转换与预览缓存隔离）。</summary>
    public string MdEngine { get; init; } = "";

    /// <summary>全局打印缩放模式（fit/actual/percent；来自 print_config.json，渲染到打印帧时生效）。</summary>
    public string ScaleMode { get; init; } = "fit";

    /// <summary>全局打印缩放百分比（percent 模式；其余模式忽略）。</summary>
    public double ScalePercent { get; init; } = 100;

    /// <summary>渲染 DPI 上限（0=设备原生；来自逐文件 DPI 或顶栏全局 DPI；作为 RasterFrameSource 的 DpiCap，不改变设备物理出纸尺寸）。</summary>
    public int RenderDpi { get; init; }
}

public sealed record PrintSprintSnapshot(
    PrintJobPhase Phase,
    string? JobId,
    string? Label,
    bool IsManualDuplex,
    bool ContinueEnabled,
    bool Skipped,
    string? Error,
    string? RemedyId,
    int PagesSent,
    int QueueId,
    PrintSequencePlan? Plan,
    PrintJobRunResult? LastResult)
{
    public bool IsTerminal => Phase is PrintJobPhase.Completed or PrintJobPhase.Skipped or PrintJobPhase.Failed or PrintJobPhase.Queued;
}

public enum PrintSprintEventKind
{
    Printed,
    Failed,
    Skipped,
    Queued,
    RemedyAbandoned,
    RemedyReprintCompleted,
}

public sealed record PrintSprintEvent(
    PrintSprintEventKind Kind,
    PrintSprintJob Job,
    PrintSprintSnapshot Snapshot,
    PrintSequencePlan? Plan = null,
    PrintJobRunResult? Result = null,
    byte[]? ThumbnailPng = null,
    string? Error = null,
    string? RemedyId = null,
    int QueueId = 0,
    DuplexRemedyRecord? Remedy = null);

/// <summary>打印结果接收者：主窗口实现接云端回执/缩略图上传；测试用假实现记录事件。</summary>
public interface IPrintSprintSink
{
    Task HandleAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken = default);
}
