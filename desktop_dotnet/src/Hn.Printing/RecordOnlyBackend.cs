namespace Hn.Printing;

public enum PrintRecordKind
{
    BeginJob,
    BeginChunk,
    PrintPage,
    EndChunk,
    WaitDrained,
    EndJob,
    AbortJob,
}

/// <summary>RecordOnlyBackend 的一条审计记录（只含元数据；不持有像素缓冲）。</summary>
public sealed record PrintRecordEvent(
    int Sequence,
    PrintRecordKind Kind,
    int ChunkIndex,
    int TotalChunks,
    int? PageNumber,
    int SheetIndex,
    int Pass,
    PrintRotation Rotation,
    bool Monochrome,
    bool NeedsDither,
    bool BlankPlaceholder,
    int PixelWidth,
    int PixelHeight,
    double Dpi,
    int? CoverageMilli,
    string Label,
    string Detail);

/// <summary>
/// 只记录后端（P1-02）：不调用 winspool/gdi/任何驱动 API，把所有命令按顺序记成可审计事件流。
/// 用于 Phase 1 影子对照与单元测试；每次页/槽/旋转/纸数/计划/覆盖率都在事件里。
/// </summary>
public sealed class RecordOnlyBackend : IPrintBackend
{
    private readonly List<PrintRecordEvent> _events = new();
    private int _sequence;
    private bool _inJob;
    private bool _inChunk;
    private string _currentJob = string.Empty;

    public string Name => "record-only";
    public bool RecordOnly => true;
    public IReadOnlyList<PrintRecordEvent> Events => _events;
    public int EventCount => _events.Count;
    public int PagesRecorded => _events.Count(e => e.Kind == PrintRecordKind.PrintPage);

    private void Add(
        PrintRecordKind kind,
        int chunkIndex = -1,
        int totalChunks = 0,
        PrintSide? side = null,
        string detail = "",
        int? overrideGlobalSide = null)
    {
        var s = side ?? new PrintSide();
        _events.Add(new PrintRecordEvent(
            _sequence++,
            kind,
            chunkIndex,
            totalChunks,
            s.PageNumber,
            s.SheetIndex,
            s.Pass,
            s.Rotation,
            s.Monochrome,
            s.NeedsDither,
            s.BlankPlaceholder,
            s.PixelWidth,
            s.PixelHeight,
            s.Dpi,
            s.CoverageMilli,
            s.Label,
            detail));
    }

    public void BeginJob(PrintJobSpec job)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (_inJob)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "RecordOnlyBackend: BeginJob 前一个作业尚未结束");
        }

        _inJob = true;
        _currentJob = job.JobName;
        Add(PrintRecordKind.BeginJob,
            detail: $"job={job.JobName};printer={job.PrinterName};duplex={job.Duplex};copies={job.Copies};splitAllowed={job.SplitAllowed};chunkSides={job.ChunkSides};threshold={job.ChunkThreshold}");
    }

    public void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job)
    {
        if (!_inJob)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "RecordOnlyBackend: BeginChunk 前没有 BeginJob");
        }

        if (_inChunk)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "RecordOnlyBackend: 上一块尚未 EndChunk");
        }

        _inChunk = true;
        Add(PrintRecordKind.BeginChunk, chunk.Index, chunk.TotalChunks,
            detail: $"startSide={chunk.StartSide};endSide={chunk.EndSide};sides={chunk.Sides}");
    }

    public void PrintPage(PrintPageCommand page, PrintJobSpec job)
    {
        if (!_inChunk)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "RecordOnlyBackend: PrintPage 前没有 BeginChunk");
        }

        Add(PrintRecordKind.PrintPage, page.ChunkIndex, page.TotalChunks, page.Side,
            detail: $"sideInChunk={page.SideIndexInChunk};globalSide={page.GlobalSideIndex};format={page.BitmapFormat};bpp={page.BitsPerPixel};stride={page.Stride};pixels={(page.PixelBytes?.Length ?? 0)};native={(page.PixelPointer != IntPtr.Zero)};draw={page.DrawWidth}x{page.DrawHeight}");
    }

    public void EndChunk(PrintChunkPlan chunk, PrintJobSpec job)
    {
        if (!_inChunk)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "RecordOnlyBackend: EndChunk 前没有 BeginChunk");
        }

        _inChunk = false;
        Add(PrintRecordKind.EndChunk, chunk.Index, chunk.TotalChunks, detail: $"sides={chunk.Sides}");
    }

    public DrainResult WaitChunkDrained(PrintChunkPlan chunk, PrintJobSpec job, CancellationToken cancellationToken)
    {
        if (!_inJob || _inChunk)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "RecordOnlyBackend: WaitChunkDrained 必须在块之间调用");
        }

        Add(PrintRecordKind.WaitDrained, chunk.Index, chunk.TotalChunks, detail: "record-only:drained=true");
        return DrainResult.DrainedNow();
    }

    public void EndJob(PrintJobSpec job)
    {
        if (!_inJob || _inChunk)
        {
            throw new PrintBackendException(PrintErrorCodes.InvalidState, "RecordOnlyBackend: EndJob 时作业状态非法");
        }

        _inJob = false;
        Add(PrintRecordKind.EndJob, detail: $"job={job.JobName}");
    }

    public void AbortJob(PrintJobSpec job, string reason)
    {
        _inChunk = false;
        _inJob = false;
        Add(PrintRecordKind.AbortJob, detail: $"reason={reason}");
    }

    public void Dispose()
    {
        _inChunk = false;
        _inJob = false;
    }
}
