namespace Hn.Core.Batching;

/// <summary>「一个打印作业」覆盖的逐面区间：[Start, End)（面序号 0-based）。</summary>
public readonly record struct ChunkSpan(int Start, int End)
{
    /// <summary>本块面数。</summary>
    public int Sides => End - Start;
}

/// <summary>
/// 大作业分块（硬规矩 19 的纯逻辑部分）：把「逐面序列」切成若干「一次打印作业」的段。
///
/// 语义唯一真相：<c>local_print_tool/pdf_printer.py</c> 的 <c>plan_job_chunks</c>。
/// 本类只回答「切成几段、每段哪几面」，**不碰打印机、不分块执行**：
///   · total ≤ 0 ⇒ 空（调用方按失败处理）；
///   · splitAllowed=false（手动双面 / 攒批第 1 趟 / 校准 / 虚拟打印机）或 total ≤ threshold
///     ⇒ 一整块（切开就破坏两趟对应关系 / 虚拟打印机会弹多次「另存为」）；
///   · duplex="on" ⇒ 块面数强制偶数（跨块才不会把正反面配错），且该调整**发生在
///     「chunk ≥ total 直接单块」判定之后**（与 Python 逐行一致）。
/// 配置越界一律夹取值域，绝不抛异常（配置被手改也不能打不出纸）。
/// </summary>
public static class JobChunker
{
    /// <summary>每块最多面数（0 = 关闭分块）。与 Python <c>BIG_JOB_CHUNK_SIDES</c> 一致。</summary>
    public const int DefaultChunkSides = 40;

    /// <summary>每块面数上限（夹取值域用）。</summary>
    public const int MaxChunkSides = 400;

    /// <summary>超过多少面才分块（不超过它的单零变化）。</summary>
    public const int DefaultThreshold = 60;

    /// <summary>分块阈值上限（夹取值域用）。</summary>
    public const int MaxThreshold = 1_000_000;

    /// <summary>
    /// 计算分块区间；返回段**首尾相接、覆盖 [0, total)**。调用方只需按段起止跑原来的逐面循环。
    /// </summary>
    public static IReadOnlyList<ChunkSpan> Plan(
        int totalSides,
        string? duplex = "off",
        int chunkSides = DefaultChunkSides,
        int threshold = DefaultThreshold,
        bool splitAllowed = true)
    {
        if (totalSides <= 0)
        {
            return Array.Empty<ChunkSpan>();
        }

        var chunk = Math.Clamp(chunkSides, 0, MaxChunkSides);
        var limit = Math.Clamp(threshold, 0, MaxThreshold);

        if (!splitAllowed || chunk <= 0 || totalSides <= limit || chunk >= totalSides)
        {
            return new[] { new ChunkSpan(0, totalSides) };
        }

        // 双面：块面数必须偶数；奇数向下取偶（最小 2）。位置与 Python 一致（在单块判定之后）。
        if (string.Equals((duplex ?? string.Empty).Trim(), "on", StringComparison.OrdinalIgnoreCase)
            && chunk % 2 != 0)
        {
            chunk = Math.Max(2, chunk - 1);
        }

        var spans = new List<ChunkSpan>(totalSides / chunk + 1);
        for (var start = 0; start < totalSides;)
        {
            var end = Math.Min(totalSides, start + chunk);
            spans.Add(new ChunkSpan(start, end));
            start = end;
        }

        return spans;
    }
}
