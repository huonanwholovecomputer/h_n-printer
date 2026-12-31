using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Batching;
using Hn.Core.Printing;
using Hn.Printing;

namespace Hn.Desktop.ViewModels;

/// <summary>拆单询问 / 取纸确认的只读载荷（把口径文案与拆分规模一次性交给窗口，窗口不重新数纸）。</summary>
public sealed record BlankSplitPrompt(
    string Kind,
    BlankStat Stat,
    double Threshold,
    int TakeSheets,
    int SimplexBlockCount,
    string SimplexLabels,
    string DuplexLabels,
    string Message,
    int MinBlanks = BlankSplit.ThresholdBlanks,
    bool ManualDuplex = true,
    int SimplexFiles = 0,
    int DuplexFiles = 0,
    int SimplexPrintFiles = 0,
    int DuplexPrintFiles = 0,
    int DuplexSheets = 0);

/// <summary>拆单窗口回执：Choice = "split"（拆成两次 / 已取走）/ "whole"（仍一次打完 / 还没取走照打）；Remember 仅询问阶段有效。</summary>
public sealed record BlankSplitDecision(string Choice, bool Remember = false)
{
    public bool Split => string.Equals(Choice, "split", StringComparison.Ordinal) || Choice == "1";
}

/// <summary>拆单常驻窗阶段更新（blank：printing_simplex / printing_rest / aborted / done）。</summary>
public sealed record BlankSplitStageUpdate(string Stage, int Files, int Sheets);

public sealed record BlankSplitBatchResult(
    bool Success,
    BlankStat Stat,
    double Threshold,
    bool SplitApplied,
    int SimplexBlockCount,
    int SheetsTaken,
    int TrayBefore,
    int TrayAfter,
    bool StoppedForPickup,
    int PrintedCount,
    PrintSprintSnapshot? LastSnapshot,
    string? Error = null,
    string? UntendedLog = null,
    int MinBlanks = BlankSplit.ThresholdBlanks);

/// <summary>
/// 主窗口空白率拆单编排（硬规矩 14；无 WPF）：
///   · 统计只走 BlankSplit.Summarize（其内部走 ManualDuplexPlanner.FilePlansForPages/BuildSheets），本类不重算页/张/空白；
///   · 拆单块只可能来自 BlankSplit.BlocksFrom/PlanBlocks（单面块置顶），整单并批排在最后；本类只按既有块顺序调度；
///   · interactive=false（无人值守）→ shouldSplit=false，只记 UntendedLog，不询问、不拆、不扣出纸槽；
///   · interactive=true：满足「比例 ≥ 比例阈值 或 空白页张数 ≥ 张数阈值」→ 按 ask 决定先询问（split/whole/remember）
///     还是直接拆；拆单时先打单面组（阶段 printing_simplex）→ 出纸槽确认（操作员确认已取走才扣台账；
///     「还没取走，照打」不扣台账仍继续，与 Python blank_split 一致）→ 阶段 printing_rest → 再打双面/整单块；
///   · 单文件/不拆单时不询问，直接按原顺序（=唯一块顺序）逐个调用 runJob；每个 job 的打印仍由 PrintSprintCoordinator 判 RecordOnly/WinGdi 与云端回执。
/// </summary>
public sealed class BlankSplitBatchCoordinator
{
    private readonly Func<PrintSprintJob, PrintChunkHooks?, CancellationToken, Task<PrintSprintSnapshot>> _runJob;

    /// <summary>旧构造：只拿 job+token（测试/纯逻辑调用；不接进度/分块回调）。</summary>
    public BlankSplitBatchCoordinator(Func<PrintSprintJob, CancellationToken, Task<PrintSprintSnapshot>> runJob)
    {
        ArgumentNullException.ThrowIfNull(runJob);
        _runJob = (job, _, token) => runJob(job, token);
    }

    /// <summary>新构造：每个任务可带本次运行的观察钩子（进度 / 大作业分块确认）。</summary>
    public BlankSplitBatchCoordinator(Func<PrintSprintJob, PrintChunkHooks?, CancellationToken, Task<PrintSprintSnapshot>> runJobWithHooks)
    {
        _runJob = runJobWithHooks ?? throw new ArgumentNullException(nameof(runJobWithHooks));
    }

    public async Task<BlankSplitBatchResult> RunAsync(
        IReadOnlyList<PrintSprintJob> jobs,
        bool interactive = true,
        Func<BlankSplitPrompt, Task<bool>>? confirm = null,
        string? trayLedgerPath = null,
        CancellationToken cancellationToken = default,
        double? thresholdOverride = null,
        bool isAutoDuplexPrinter = false,
        int? minBlanksOverride = null,
        bool ask = true,
        Func<BlankSplitPrompt, Task<BlankSplitDecision>>? decide = null,
        Action<BlankSplitStageUpdate>? onStage = null,
        Action<int, int>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var threshold = thresholdOverride is > 0 and <= 1.0
            ? thresholdOverride.Value
            : BlankSplit.ThresholdFor(isAutoDuplexPrinter);
        var minBlanks = Math.Max(0, minBlanksOverride ?? BlankSplit.ThresholdBlanks);
        if (jobs.Count == 0) return new BlankSplitBatchResult(false, new BlankStat(0, 0, 0, 0), threshold, false, 0, 0, 0, 0, false, 0, null, "没有可打印任务", null, minBlanks);
        var entries = jobs.Select(job =>
        {
            IReadOnlyCollection<int>? simplexSet = null;
            // N-up > 1 时「封面单独打印 / 单面页」不适用（对齐 Python _simplex_pages_of）。
            if (NupLayout.NormalizePagesPerSheet(job.PagesPerSheet) <= 1
                && !string.IsNullOrWhiteSpace(job.SimplexPages)
                && job.Pages.Count > 0)
            {
                try
                {
                    var maxPage = job.Pages.Max();
                    var parsed = Hn.Core.Pages.PageRange.SimplexPageSet(job.PageRange, maxPage, job.SimplexPages);
                    if (parsed.Count > 0) simplexSet = parsed;
                }
                catch (ArgumentException)
                {
                }
            }

            return new FileEntry(
                job.DisplayName,
                job.Pages,
                duplex: job.Mode != PrintSequenceMode.Simplex,
                simplexPages: simplexSet,
                copies: Math.Max(1, job.Copies),
                blockId: job.BundleId ?? "");
        }).ToList();
        var stat = BlankSplit.Summarize(entries);
        var blocks = BlankSplit.BlocksFrom(entries);
        string? untendedLog = null;
        var splitCandidate = interactive && !isAutoDuplexPrinter && BlankSplit.ShouldSplit(stat, threshold, minBlanks);
        var shouldSplit = splitCandidate;
        if (isAutoDuplexPrinter)
        {
            if (BlankSplit.ShouldSplit(stat, threshold, minBlanks))
            {
                untendedLog = $"自动双面机型不做空白率拆单（{BlankSplit.Describe(stat, threshold, minBlanks)}）；如需单面先打请用「单面文件优先打印」。";
            }
        }
        else if (!interactive)
        {
            untendedLog = $"无人值守（blank_split_interactive=false）：{BlankSplit.Describe(stat, threshold, minBlanks)}只记日志不拆单。";
        }

        var orderedPreview = shouldSplit ? BlankSplit.PlanBlocks(stat, blocks) : blocks.ToList();
        var simplexBlockCount = orderedPreview.TakeWhile(block => block.SimplexOnly).Count();
        var simplexPrintFiles = orderedPreview.Take(simplexBlockCount).Sum(block => block.Entries.Count);
        var duplexPrintFiles = orderedPreview.Skip(simplexBlockCount).Sum(block => block.Entries.Count);
        var takeSheets = orderedPreview.Take(simplexBlockCount)
            .Sum(block => block.Entries.Sum(entry => entry.Pages.Count * Math.Max(1, entry.Copies)));
        var duplexSheets = Math.Max(0, stat.Sheets - stat.SimplexSheets);
        if (splitCandidate)
        {
            var splitPrompt = new BlankSplitPrompt(
                "split",
                stat,
                threshold,
                takeSheets,
                simplexBlockCount,
                string.Join("、", stat.SimplexLabels),
                string.Join("、", stat.DuplexLabels),
                BlankSplit.Describe(stat, threshold, minBlanks)
                    + $"\n建议拆单：先打单面块（{string.Join("、", stat.SimplexLabels)}），取走这 {takeSheets} 张后，再打双面/整单块（{string.Join("、", stat.DuplexLabels)}）。",
                minBlanks,
                !isAutoDuplexPrinter,
                stat.SimplexLabels.Count,
                stat.DuplexLabels.Count,
                simplexPrintFiles,
                duplexPrintFiles,
                duplexSheets);
            if (ask)
            {
                var decision = new BlankSplitDecision("whole", false);
                if (decide is not null)
                {
                    decision = await decide(splitPrompt).ConfigureAwait(false) ?? new BlankSplitDecision("whole", false);
                }
                else if (confirm is not null)
                {
                    decision = new BlankSplitDecision(await confirm(splitPrompt).ConfigureAwait(false) ? "split" : "whole", false);
                }

                if (!decision.Split)
                {
                    shouldSplit = false;
                    EmitStage(onStage, new BlankSplitStageUpdate("aborted", 0, 0));
                }
            }

            // 集合不可劈开：单面文件全捆在带双面的集合里（预览里没有任何纯单面块）⇒ 不拆。
            if (shouldSplit && simplexBlockCount == 0)
            {
                shouldSplit = false;
                EmitStage(onStage, new BlankSplitStageUpdate("aborted", 0, 0));
            }
        }

        var orderedBlocks = shouldSplit ? orderedPreview : blocks.ToList();
        var simplexBlockCountFinal = shouldSplit ? simplexBlockCount : 0;
        var queues = new Dictionary<string, Queue<PrintSprintJob>>(StringComparer.Ordinal);
        foreach (var job in jobs)
        {
            if (!queues.TryGetValue(job.DisplayName, out var queue))
            {
                queue = new Queue<PrintSprintJob>();
                queues[job.DisplayName] = queue;
            }

            queue.Enqueue(job);
        }

        var batchTotalSides = Math.Max(1, jobs.Sum(EstimatedTotalSides));
        var completedSides = 0;
        var printed = 0;
        PrintSprintSnapshot? last = null;
        var splitApplied = false;
        var sheetsTaken = 0;
        var trayBefore = 0;
        var trayAfter = 0;
        if (shouldSplit)
        {
            EmitStage(onStage, new BlankSplitStageUpdate("printing_simplex", simplexPrintFiles, takeSheets));
        }

        for (var blockIndex = 0; blockIndex < orderedBlocks.Count; blockIndex++)
        {
            var block = orderedBlocks[blockIndex];
            if (shouldSplit && simplexBlockCountFinal > 0 && blockIndex == simplexBlockCountFinal)
            {
                splitApplied = true;
                var pickup = new BlankSplitPrompt(
                    "pickup",
                    stat,
                    threshold,
                    takeSheets,
                    simplexBlockCountFinal,
                    string.Join("、", stat.SimplexLabels),
                    string.Join("、", stat.DuplexLabels),
                    $"单面块已打完（{string.Join("、", stat.SimplexLabels)}）。请把已打出的 {takeSheets} 张单面纸取走，确认后再继续双面/整单块。",
                    minBlanks,
                    !isAutoDuplexPrinter,
                    stat.SimplexLabels.Count,
                    stat.DuplexLabels.Count,
                    simplexPrintFiles,
                    duplexPrintFiles,
                    duplexSheets);
                var pickupDecision = new BlankSplitDecision("whole", false);
                if (decide is not null)
                {
                    pickupDecision = await decide(pickup).ConfigureAwait(false) ?? new BlankSplitDecision("whole", false);
                }
                else if (confirm is not null)
                {
                    pickupDecision = new BlankSplitDecision(await confirm(pickup).ConfigureAwait(false) ? "split" : "whole", false);
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return new BlankSplitBatchResult(false, stat, threshold, splitApplied, simplexBlockCountFinal, sheetsTaken, trayBefore, trayAfter, true, printed, last, "打印已取消：停在单面块之后，不扣出纸槽、不继续后续块。", untendedLog, minBlanks);
                }

                if (pickupDecision.Split)
                {
                    // 操作员确认已取走：扣出纸槽台账；「还没取走，照打」= 继续但不扣台账（Python 口径）。
                    (trayBefore, trayAfter) = DeductTrayLedger(trayLedgerPath, takeSheets);
                    sheetsTaken = takeSheets;
                }

                EmitStage(onStage, new BlankSplitStageUpdate("printing_rest", duplexPrintFiles, duplexSheets));
            }

            foreach (var entry in block.Entries)
            {
                if (!queues.TryGetValue(entry.Label, out var queue) || queue.Count == 0)
                {
                    return new BlankSplitBatchResult(false, stat, threshold, splitApplied, simplexBlockCountFinal, sheetsTaken, trayBefore, trayAfter, false, printed, last, "拆单块引用了找不到的打印任务：" + entry.Label, untendedLog, minBlanks);
                }

                var job = queue.Dequeue();
                var offset = completedSides;
                PrintChunkHooks? jobHooks = onProgress is null
                    ? null
                    : new PrintChunkHooks(
                        OnProgress: (sent, _) => SafeProgress(onProgress, offset + sent, batchTotalSides));
                var snapshot = await _runJob(job, jobHooks, cancellationToken).ConfigureAwait(false);
                last = snapshot;
                if (snapshot.Phase != PrintJobPhase.Completed)
                {
                    return new BlankSplitBatchResult(false, stat, threshold, splitApplied, simplexBlockCountFinal, sheetsTaken, trayBefore, trayAfter, false, printed, snapshot,
                        snapshot.Phase == PrintJobPhase.Skipped ? "任务已跳过/入补救台账，停止后续块。" : $"任务未完成（{snapshot.Phase}）：{snapshot.Error ?? snapshot.Label}", untendedLog, minBlanks);
                }

                printed++;
                completedSides += EstimatedTotalSides(job);
            }
        }

        if (shouldSplit)
        {
            EmitStage(onStage, new BlankSplitStageUpdate("done", 0, 0));
        }

        return new BlankSplitBatchResult(true, stat, threshold, splitApplied, simplexBlockCountFinal, sheetsTaken, trayBefore, trayAfter, false, printed, last, null, untendedLog, minBlanks);
    }

    /// <summary>单个任务的总面数估算（仅用于进度条分母：单面/自动双面=页数×份数；手动双面=两趟各取整到偶数面）。</summary>
    public static int EstimatedTotalSides(PrintSprintJob job)
    {
        var copies = Math.Max(1, job.Copies);
        var pages = Math.Max(0, job.Pages.Count);
        if (pages <= 1)
        {
            return copies;
        }

        if (job.Mode == PrintSequenceMode.ManualDuplex)
        {
            return (int)Math.Ceiling(pages / 2.0) * 2 * copies;
        }

        return pages * copies;
    }

    private static void EmitStage(Action<BlankSplitStageUpdate>? onStage, BlankSplitStageUpdate update)
    {
        if (onStage is null) return;
        try { onStage(update); } catch (Exception) { }
    }

    private static void SafeProgress(Action<int, int> onProgress, int current, int total)
    {
        try { onProgress(current, total); } catch (Exception) { }
    }

    /// <summary>扣减显式出纸槽台账（对齐 BatchPrintCommand.DeductTrayLedger）：sheets=max(0,before-sheets)，原子写；只由操作员确认取走后调用。</summary>
    public static (int Before, int After) DeductTrayLedger(string? ledgerPath, int sheets)
    {
        if (string.IsNullOrWhiteSpace(ledgerPath)) return (0, 0);
        var path = Path.GetFullPath(ledgerPath);
        var before = 0;
        JsonObject root;
        if (File.Exists(path))
        {
            root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject
                ?? throw new InvalidDataException("出纸槽台账根不是 JSON 对象：" + path);
            if (root["sheets"] is JsonValue value && value.TryGetValue<int>(out var current)) before = current;
        }
        else
        {
            root = new JsonObject();
        }

        var deducted = Math.Max(0, sheets);
        var after = Math.Max(0, before - deducted);
        root["sheets"] = after;
        root["last_deducted"] = deducted;
        root["updated_at"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }

        return (before, after);
    }
}
