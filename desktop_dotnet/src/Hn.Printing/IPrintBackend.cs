namespace Hn.Printing;

/// <summary>
/// 打印后端抽象（不引用 WPF）。Phase 1 只允许 <see cref="RecordOnlyBackend"/> 作为默认；
/// <see cref="WinGdiPrintBackend"/> 必须显式开关，且 Phase 1 不接真实出纸默认路径。
/// </summary>
public interface IPrintBackend : IDisposable
{
    string Name { get; }

    /// <summary>true = 只记录、不调用任何驱动/打印 API（Phase 1 影子默认）。</summary>
    bool RecordOnly { get; }

    void BeginJob(PrintJobSpec job);

    /// <summary>开始一块：真实后端 = StartDoc（一块一个作业）。</summary>
    void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job);

    /// <summary>送一面：真实后端 = StartPage/StretchDIBits/EndPage；空白占位页无像素但同样占槽。</summary>
    void PrintPage(PrintPageCommand page, PrintJobSpec job);

    /// <summary>结束一块：真实后端 = EndDoc。</summary>
    void EndChunk(PrintChunkPlan chunk, PrintJobSpec job);

    /// <summary>块间等上一块真正出完纸（EnumJobs 只读轮询）。timeout/unknown fail-open，由编排层记录。</summary>
    DrainResult WaitChunkDrained(PrintChunkPlan chunk, PrintJobSpec job, CancellationToken cancellationToken);

    void EndJob(PrintJobSpec job);

    void AbortJob(PrintJobSpec job, string reason);
}
