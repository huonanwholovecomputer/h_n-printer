namespace Hn.Printing;

/// <summary>真实打印作业开始后的设备度量（在 BeginJob 之后可用）。</summary>
public sealed record PrintDeviceMetrics(int PrintableWidth, int PrintableHeight, int DpiX, int DpiY);

public enum PrintRotation
{
    None = 0,
    Rotate90 = 90,
    Rotate180 = 180,
    Rotate270 = 270,
}

public enum PrintBitmapFormat
{
    /// <summary>8bpp 灰度（逐字节灰度，0=黑 255=白）。</summary>
    Gray8 = 1,

    /// <summary>1bpp 单色（MSB first，1=白 0=黑；与 GDI BI_RGB 1bpp 调色板配套）。</summary>
    Mono1 = 2,

    /// <summary>32bpp BGRA（GDI BI_RGB 32bpp）。</summary>
    Bgra32 = 3,
}

/// <summary>一次打印作业（可含多个分块；每块一个 StartDoc/EndDoc）。</summary>
public sealed record PrintJobSpec
{
    public string JobName { get; init; } = "HN print job";
    public string PrinterName { get; init; } = string.Empty;
    public string Duplex { get; init; } = "off";
    /// <summary>自动双面驱动装订方向：空/long-edge=长边翻转(DMDUP_VERTICAL)，short-edge=短边翻转(DMDUP_HORIZONTAL)。</summary>
    public string DuplexMode { get; init; } = string.Empty;
    /// <summary>DEVMODE 纸张：A4/A3/A5/Letter/Legal/B5（默认 A4）；空或未知值不写 DM_PAPERSIZE，沿用驱动默认。</summary>
    public string Paper { get; init; } = "A4";
    /// <summary>DEVMODE 方向：portrait/landscape（默认 portrait）；空或未知值不写 DM_ORIENTATION，沿用驱动默认。</summary>
    public string Orientation { get; init; } = "portrait";
    public int Copies { get; init; } = 1;
    public bool Monochrome { get; init; } = true;

    /// <summary>是否允许按大作业分块（手动双面/攒批第 1 趟/校准/虚拟打印机必须 false）。</summary>
    public bool SplitAllowed { get; init; } = true;
    public int ChunkSides { get; init; } = 40;
    public int ChunkThreshold { get; init; } = 60;
    public int ChunkPauseMs { get; init; } = 400;
    public int DrainTimeoutSeconds { get; init; } = 180;
    /// <summary>大作业健康硬闸门（true=发块前查询队列卡纸/缺纸/脱机；false=跳过健康检查，来自 print_config.json printer_health_gate）。</summary>
    public bool HealthGate { get; init; } = true;
}

/// <summary>逐面描述（由页序计划 + 渲染策略生成；不含像素缓冲本身）。</summary>
public sealed record PrintSide
{
    /// <summary>1-based 源页码；null = 空白占位页（仍要送纸/占槽）。</summary>
    public int? PageNumber { get; init; }
    public int SheetIndex { get; init; }
    public int Pass { get; init; } = 1;
    public PrintRotation Rotation { get; init; } = PrintRotation.None;
    public string Label { get; init; } = string.Empty;
    public bool Monochrome { get; init; }
    public bool NeedsDither { get; init; }
    public bool BlankPlaceholder => PageNumber is null;
    public int PixelWidth { get; init; }
    public int PixelHeight { get; init; }
    public double Dpi { get; init; } = 600;
    public int? CoverageMilli { get; init; }
}

/// <summary>写给后端的一页（含已渲染位图数据；record-only 只记元数据不保留像素）。</summary>
public sealed record PrintPageCommand
{
    public int ChunkIndex { get; init; }
    public int TotalChunks { get; init; }
    public int SideIndexInChunk { get; init; }
    public int GlobalSideIndex { get; init; }
    public PrintSide Side { get; init; } = new();
    public PrintBitmapFormat BitmapFormat { get; init; } = PrintBitmapFormat.Gray8;
    public byte[]? PixelBytes { get; init; }
    /// <summary>非托管像素缓冲（P1-02b 原生渲染帧）；仅在 PrintPage 调用期间有效，后端不得保留。</summary>
    public IntPtr PixelPointer { get; init; }
    public int Stride { get; init; }
    public int BitsPerPixel { get; init; } = 8;
    /// <summary>页面在设备物理像素上的绘制矩形（plan_page_raster draw_*）；0 = 与源位图同尺寸。</summary>
    public int DrawWidth { get; init; }
    public int DrawHeight { get; init; }
}

/// <summary>一块（一个 StartDoc/EndDoc）：[StartSide, EndSide) 面序号区间。</summary>
public readonly record struct PrintChunkPlan(int Index, int TotalChunks, int StartSide, int EndSide)
{
    public int Sides => EndSide - StartSide;
}

/// <summary>块间排空等待结果（语义对齐 Python wait_print_queue_drained：timeout/unknown fail-open，stopped 才收手）。</summary>
public sealed record DrainResult(bool Drained, bool Timeout, bool Unknown, bool Stopped, TimeSpan Elapsed)
{
    public static DrainResult DrainedNow() => new(true, false, false, false, TimeSpan.Zero);
}

/// <summary>一次作业执行结果（记录每块排空结果，供影子/日志证据）。</summary>
public sealed record PrintJobRunResult(
    int TotalSides,
    int PagesSent,
    IReadOnlyList<PrintChunkPlan> Chunks,
    IReadOnlyList<DrainResult> Drains);
