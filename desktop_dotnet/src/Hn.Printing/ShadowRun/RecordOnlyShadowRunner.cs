using System.Security.Cryptography;
using Hn.Core.Duplex;
using Hn.Raster;

namespace Hn.Printing.ShadowRun;

public enum ShadowPrintMode
{
    /// <summary>手动双面两趟（PlanPasses；页序/旋转与现有 --dry-run 同源）。</summary>
    ManualTwoPass,
    /// <summary>自动双面机单趟：按页序直接送面；奇数页多份时副本间补空白分隔页；允许大作业分块。</summary>
    AutoDuplex,
    /// <summary>单面机单趟：每页一面；允许大作业分块。</summary>
    Simplex,
}

public sealed record ShadowRunOptions
{
    public string PdfPath { get; init; } = string.Empty;
    public IReadOnlyList<int>? Pages { get; init; }
    public int Copies { get; init; } = 1;
    public string First { get; init; } = "odd";
    public bool ReverseSecond { get; init; } = true;
    public bool SecondRotate180 { get; init; } = true;
    public double Dpi { get; init; } = 100;
    public ShadowPrintMode Mode { get; init; } = ShadowPrintMode.ManualTwoPass;
    public bool MonochromeDevice { get; init; } = true;
    public bool? SplitAllowed { get; init; }
    public int ChunkSides { get; init; } = 40;
    public int ChunkThreshold { get; init; } = 60;
    public int DrainTimeoutSeconds { get; init; } = 180;
    public string PrinterName { get; init; } = "record-only";
}

public sealed record ShadowSlot(
    int Pass,
    int Index,
    int Sheet,
    int? Page,
    bool Rotated,
    string? File,
    int? PixelWidth,
    int? PixelHeight,
    int? CoverageMilli,
    string? Sha256,
    bool? NeedsDither,
    string? ColorMode,
    int RotationDegrees);

/// <summary>
/// RecordOnly 影子清单（P1-04）：每作业输入/页数/页序/槽位/旋转/张数/文件计划/渲染页尺寸+SHA+覆盖率，
/// 与现有 dry-run manifest 相同字段口径；PrintAttempted 恒 false，未调用任何打印 API。
/// </summary>
public sealed record ShadowManifest(
    string PdfPath,
    int PageCount,
    IReadOnlyList<int> Pages,
    int Copies,
    string First,
    bool ReverseSecond,
    bool SecondRotate180,
    double Dpi,
    string Mode,
    int SheetCount,
    int BlankSlotsFirst,
    int BlankSlotsSecond,
    IReadOnlyList<string> Notes,
    IReadOnlyList<ShadowSlot> Slots,
    IReadOnlyList<PrintChunkPlan> Chunks,
    IReadOnlyList<PrintRecordEvent> Events,
    int RenderedFiles,
    int UniquePagesRendered,
    bool PrintAttempted,
    string Backend);

public sealed record ShadowRenderMetrics(
    int Page,
    int Width,
    int Height,
    int CoverageMilli,
    string Sha256,
    bool NeedsDither,
    string ColorMode);

/// <summary>
/// 只读/录单影子全链路（P1-04）：规划 → 逐页原生渲染（旋转前采集覆盖率 + SHA + 对象判定）→
/// RecordOnlyBackend 逐面记录（含分块/排空），不调驱动、不出纸。渲染页元数据按源页缓存（重复份数不重复渲染）。
/// </summary>
public static class RecordOnlyShadowRunner
{
    public static ShadowManifest Run(ShadowRunOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.PdfPath) || !File.Exists(options.PdfPath))
        {
            throw new FileNotFoundException($"PDF 不存在：{options.PdfPath}", options.PdfPath);
        }

        if (options.Copies < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Copies 必须 ≥ 1");
        }

        if (options.Dpi is < 36 or > 1200 || double.IsNaN(options.Dpi) || double.IsInfinity(options.Dpi))
        {
            throw new ArgumentOutOfRangeException(nameof(options), $"dpi 必须在 [36, 1200] 之间：{options.Dpi}");
        }

        if (options.ChunkSides < 0 || options.ChunkThreshold < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "分块参数不得为负");
        }

        var pdfPath = Path.GetFullPath(options.PdfPath);
        var label = Path.GetFileName(pdfPath);
        var metrics = new Dictionary<int, ShadowRenderMetrics>();
        using var document = new PdfiumGrayDocument(pdfPath);
        var pageCount = document.PageCount;
        var pages = (options.Pages ?? Enumerable.Range(1, pageCount).ToArray()).ToArray();
        if (pages.Length == 0)
        {
            throw new ArgumentException("没有任何页可打印", nameof(options));
        }

        foreach (var page in pages)
        {
            if (page < 1 || page > pageCount)
            {
                throw new ArgumentOutOfRangeException(nameof(options), $"页码 {page} 超出 1..{pageCount}");
            }
        }

        ShadowRenderMetrics Measure(int page)
        {
            if (metrics.TryGetValue(page, out var cached))
            {
                return cached;
            }

            if (!document.TryGetPageSize(page - 1, out var wPt, out var hPt))
            {
                throw new InvalidOperationException($"读取第 {page} 页尺寸失败");
            }

            var (width, height) = RasterGeometry.PixelSize(wPt, hPt, options.Dpi);
            using var surface = new PdfiumGraySurface(width, height);
            document.RenderPage(page - 1, surface, 0); // 旋转前采集覆盖率（硬规矩/路线图 P1-02b）
            var coverage = surface.CoverageMilli();
            var summary = document.InspectObjects(page - 1);
            var needsDither = RasterPlanner.PageNeedsDither(
                summary.ImageCount > 0,
                summary.NonBlackText,
                summary.NonBlackFill,
                summary.NonBlackStroke,
                summary.ShadingCount > 0);
            var choice = RasterPlanner.ChooseColorMode(options.MonochromeDevice, needsDither);
            var hash = Convert.ToHexString(SHA256.HashData(surface.Pixels)).ToLowerInvariant();
            var measured = new ShadowRenderMetrics(page, width, height, coverage, hash, needsDither, choice.ToString());
            metrics[page] = measured;
            return measured;
        }

        var pending = new List<PendingSlot>();
        int sheetCount, blanksFirst = 0, blanksSecond = 0;
        var notes = new List<string>();
        switch (options.Mode)
        {
            case ShadowPrintMode.ManualTwoPass:
            {
                var plan = ManualDuplexPlanner.PlanPasses(
                    new[] { new FilePlan(label, pages, true) },
                    options.Copies,
                    options.First,
                    options.ReverseSecond,
                    options.SecondRotate180);
                for (var pass = 1; pass <= 2; pass++)
                {
                    var slots = pass == 1 ? plan.FirstPass : plan.SecondPass;
                    for (var i = 0; i < slots.Count; i++)
                    {
                        var slot = slots[i];
                        pending.Add(new PendingSlot(pass, i, slot.SheetIndex, slot.Page, slot.Rotate, label));
                    }
                }

                sheetCount = plan.SheetCount;
                blanksFirst = plan.BlankSlotsFirst;
                blanksSecond = plan.BlankSlotsSecond;
                notes.AddRange(plan.Notes);
                break;
            }
            case ShadowPrintMode.AutoDuplex:
            {
                var sequence = new List<int?>();
                var separator = options.Copies > 1 && pages.Length % 2 == 1;
                for (var c = 0; c < options.Copies; c++)
                {
                    sequence.AddRange(pages.Cast<int?>());
                    if (separator && c < options.Copies - 1)
                    {
                        sequence.Add(null);
                    }
                }

                for (var i = 0; i < sequence.Count; i++)
                {
                    pending.Add(new PendingSlot(1, i, i / 2, sequence[i], false, label));
                }

                sheetCount = (sequence.Count + 1) / 2;
                blanksFirst = sequence.Count(p => p is null);
                break;
            }
            case ShadowPrintMode.Simplex:
            {
                var i = 0;
                for (var c = 0; c < options.Copies; c++)
                {
                    foreach (var page in pages)
                    {
                        pending.Add(new PendingSlot(1, i, i, page, false, label));
                        i++;
                    }
                }

                sheetCount = pending.Count;
                break;
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(options), $"未知影子模式：{options.Mode}");
        }

        var sides = new List<PrintSide>(pending.Count);
        foreach (var slot in pending)
        {
            var metric = slot.Page is int pageNumber ? Measure(pageNumber) : null;
            sides.Add(new PrintSide
            {
                PageNumber = slot.Page,
                SheetIndex = slot.Sheet,
                Pass = slot.Pass,
                Rotation = slot.Rotated ? PrintRotation.Rotate180 : PrintRotation.None,
                Label = label,
                Monochrome = options.MonochromeDevice,
                NeedsDither = metric?.NeedsDither ?? false,
                PixelWidth = metric?.Width ?? 0,
                PixelHeight = metric?.Height ?? 0,
                Dpi = options.Dpi,
                CoverageMilli = metric?.CoverageMilli,
            });
        }

        var splitAllowed = options.SplitAllowed ?? options.Mode == ShadowPrintMode.AutoDuplex;
        var job = new PrintJobSpec
        {
            JobName = "shadow:" + label,
            PrinterName = options.PrinterName,
            Duplex = options.Mode == ShadowPrintMode.Simplex ? "off" : "on",
            Copies = options.Copies,
            SplitAllowed = splitAllowed,
            ChunkSides = options.ChunkSides,
            ChunkThreshold = options.ChunkThreshold,
            ChunkPauseMs = 0,
            DrainTimeoutSeconds = options.DrainTimeoutSeconds,
        };
        using var backend = new RecordOnlyBackend();
        var run = ChunkedPrintOrchestrator.Execute(backend, job, sides);

        var shadowSlots = new List<ShadowSlot>(pending.Count);
        for (var i = 0; i < pending.Count; i++)
        {
            var p = pending[i];
            var metric = p.Page is int pageNumber ? metrics[pageNumber] : null;
            shadowSlots.Add(new ShadowSlot(
                p.Pass,
                p.Index,
                p.Sheet,
                p.Page,
                p.Rotated,
                p.Page is null ? null : label,
                metric?.Width,
                metric?.Height,
                metric?.CoverageMilli,
                metric?.Sha256,
                metric?.NeedsDither,
                metric?.ColorMode,
                p.Rotated ? 180 : 0));
        }

        var renderedFiles = shadowSlots.Count(s => s.Page is not null);
        if (backend.PagesRecorded != pending.Count || run.PagesSent != pending.Count)
        {
            throw new InvalidOperationException($"录单页数不一致：events={backend.PagesRecorded} run={run.PagesSent} expected={pending.Count}");
        }

        return new ShadowManifest(
            pdfPath,
            pageCount,
            pages,
            options.Copies,
            options.Mode == ShadowPrintMode.ManualTwoPass ? options.First : "odd",
            options.Mode == ShadowPrintMode.ManualTwoPass && options.ReverseSecond,
            options.Mode == ShadowPrintMode.ManualTwoPass && options.SecondRotate180,
            options.Dpi,
            options.Mode switch
            {
                ShadowPrintMode.ManualTwoPass => "manual",
                ShadowPrintMode.AutoDuplex => "auto",
                _ => "simplex",
            },
            sheetCount,
            blanksFirst,
            blanksSecond,
            notes,
            shadowSlots,
            run.Chunks,
            backend.Events.ToList(),
            renderedFiles,
            metrics.Count,
            false,
            backend.Name);
    }

    /// <summary>只取渲染页元数据（不进入录单编排；测试/缓存/覆盖率对账用）。</summary>
    public static IReadOnlyList<ShadowRenderMetrics> MeasurePages(string pdfPath, IEnumerable<int> pages, double dpi, bool monochromeDevice = true)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var options = new ShadowRunOptions
        {
            PdfPath = pdfPath,
            Pages = pages.ToArray(),
            Dpi = dpi,
            Mode = ShadowPrintMode.Simplex,
            Copies = 1,
            MonochromeDevice = monochromeDevice,
        };
        var manifest = Run(options);
        return manifest.Slots
            .Where(s => s.Page is not null)
            .Select(s => new ShadowRenderMetrics(
                s.Page!.Value,
                s.PixelWidth!.Value,
                s.PixelHeight!.Value,
                s.CoverageMilli!.Value,
                s.Sha256!,
                s.NeedsDither!.Value,
                s.ColorMode!))
            .ToList();
    }

    private sealed record PendingSlot(int Pass, int Index, int Sheet, int? Page, bool Rotated, string Label);
}
