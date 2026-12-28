using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Batching;
using Hn.Printing;

namespace Hn.Desktop.ViewModels;

public sealed record BlankSplitPrompt(
    string Kind,
    BlankStat Stat,
    double Threshold,
    int TakeSheets,
    int SimplexBlockCount,
    string SimplexLabels,
    string DuplexLabels,
    string Message);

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
    string? UntendedLog = null);

/// <summary>
/// 主窗口空白率拆单编排（硬规矩 14；无 WPF）：
///   · 统计只走 BlankSplit.Summarize（其内部走 ManualDuplexPlanner.FilePlansForPages/BuildSheets），本类不重算页/张/空白；
///   · 拆单块只可能来自 BlankSplit.BlocksFrom/PlanBlocks（单面块置顶），整单并批排在最后；本类只按既有块顺序调度；
///   · interactive=false（无人值守）→ shouldSplit=false，只记 UntendedLog，不询问、不拆、不扣出纸槽；
///   · interactive=true：先询问是否拆单；拆单后先打单面块 → 出纸槽确认（操作员确认已取走单面纸）→ 扣减 traysheets
///     （sheets=max(0,before-单面张数)，只写显式 ledger 路径）→ 再打双面/整单块；
///   · 操作员拒绝确认取走 → 立即停在单面块之后、不扣台账、不继续后续块（StoppedForPickup）；任何块没完成都不继续；
///   · 单文件/不拆单时不询问，直接按原顺序（=唯一块顺序）逐个调用 runJob；每个 job 的打印仍由 PrintSprintCoordinator 判 RecordOnly/WinGdi 与云端回执。
/// </summary>
public sealed class BlankSplitBatchCoordinator
{
    private readonly Func<PrintSprintJob, CancellationToken, Task<PrintSprintSnapshot>> _runJob;

    public BlankSplitBatchCoordinator(Func<PrintSprintJob, CancellationToken, Task<PrintSprintSnapshot>> runJob)
    {
        _runJob = runJob ?? throw new ArgumentNullException(nameof(runJob));
    }

    public async Task<BlankSplitBatchResult> RunAsync(
        IReadOnlyList<PrintSprintJob> jobs,
        bool interactive = true,
        Func<BlankSplitPrompt, Task<bool>>? confirm = null,
        string? trayLedgerPath = null,
        CancellationToken cancellationToken = default,
        double? thresholdOverride = null,
        bool isAutoDuplexPrinter = false)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var threshold = thresholdOverride is > 0 and <= 1.0
            ? thresholdOverride.Value
            : BlankSplit.ThresholdFor(isAutoDuplexPrinter);
        if (jobs.Count == 0) return new BlankSplitBatchResult(false, new BlankStat(0, 0, 0, 0), threshold, false, 0, 0, 0, 0, false, 0, null, "没有可打印任务");
        var entries = jobs.Select(job =>
        {
            IReadOnlyCollection<int>? simplexSet = null;
            if (!string.IsNullOrWhiteSpace(job.SimplexPages) && job.Pages.Count > 0)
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
        var shouldSplit = interactive && !isAutoDuplexPrinter && BlankSplit.ShouldSplit(stat, threshold);
        if (isAutoDuplexPrinter)
        {
            if (BlankSplit.ShouldSplit(stat, threshold))
            {
                untendedLog = $"自动双面机型不做空白率拆单（空白率 {stat.Percent.ToString("0.0", CultureInfo.InvariantCulture)}%，{stat.Blanks}/{stat.Sheets} 张）；如需单面先打请用「单面文件优先打印」。";
            }
        }
        else if (!interactive)
        {
            untendedLog = $"无人值守（blank_split_interactive=false）：空白率 {stat.Percent.ToString("0.0", CultureInfo.InvariantCulture)}%（{stat.Blanks}/{stat.Sheets} 张，阈值 {threshold.ToString("0.###", CultureInfo.InvariantCulture)}），只记日志不拆单。";
        }
        else if (shouldSplit)
        {
            var orderedPreview = BlankSplit.PlanBlocks(stat, blocks);
            var simplexBlockCount = orderedPreview.TakeWhile(block => block.SimplexOnly).Count();
            var takeSheets = orderedPreview.Take(simplexBlockCount).Sum(block => block.Entries.Sum(entry => entry.Pages.Count * Math.Max(1, entry.Copies)));
            var prompt = new BlankSplitPrompt(
                "split",
                stat,
                threshold,
                takeSheets,
                simplexBlockCount,
                string.Join("、", stat.SimplexLabels),
                string.Join("、", stat.DuplexLabels),
                BlankSplit.Describe(stat, threshold) + $"\n建议拆单：先打单面块（{string.Join("、", stat.SimplexLabels)}），取走这 {takeSheets} 张后，再打双面/整单块（{string.Join("、", stat.DuplexLabels)}）。");
            if (confirm is null || !await confirm(prompt).ConfigureAwait(false))
            {
                shouldSplit = false;
            }
        }

        var orderedBlocks = shouldSplit ? BlankSplit.PlanBlocks(stat, blocks) : blocks.ToList();
        var simplexBlockCountFinal = shouldSplit ? orderedBlocks.TakeWhile(block => block.SimplexOnly).Count() : 0;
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

        var printed = 0;
        PrintSprintSnapshot? last = null;
        var stoppedForPickup = false;
        var splitApplied = false;
        var sheetsTaken = 0;
        var trayBefore = 0;
        var trayAfter = 0;
        for (var blockIndex = 0; blockIndex < orderedBlocks.Count; blockIndex++)
        {
            var block = orderedBlocks[blockIndex];
            if (shouldSplit && simplexBlockCountFinal > 0 && blockIndex == simplexBlockCountFinal)
            {
                splitApplied = true;
                var takeSheets = orderedBlocks.Take(simplexBlockCountFinal).Sum(b => b.Entries.Sum(entry => entry.Pages.Count * Math.Max(1, entry.Copies)));
                var pickup = new BlankSplitPrompt(
                    "pickup",
                    stat,
                    threshold,
                    takeSheets,
                    simplexBlockCountFinal,
                    string.Join("、", stat.SimplexLabels),
                    string.Join("、", stat.DuplexLabels),
                    $"单面块已打完（{string.Join("、", stat.SimplexLabels)}）。请把已打出的 {takeSheets} 张单面纸取走，确认后再继续双面/整单块。");
                if (confirm is null || !await confirm(pickup).ConfigureAwait(false))
                {
                    stoppedForPickup = true;
                    return new BlankSplitBatchResult(false, stat, threshold, splitApplied, simplexBlockCountFinal, sheetsTaken, trayBefore, trayAfter, true, printed, last, "操作员未确认取走单面纸：停在单面块之后，不扣出纸槽、不继续后续块。");
                }

                (trayBefore, trayAfter) = DeductTrayLedger(trayLedgerPath, takeSheets);
                sheetsTaken = takeSheets;
            }

            foreach (var entry in block.Entries)
            {
                if (!queues.TryGetValue(entry.Label, out var queue) || queue.Count == 0)
                {
                    return new BlankSplitBatchResult(false, stat, threshold, splitApplied, simplexBlockCountFinal, sheetsTaken, trayBefore, trayAfter, false, printed, last, "拆单块引用了找不到的打印任务：" + entry.Label);
                }

                var job = queue.Dequeue();
                var snapshot = await _runJob(job, cancellationToken).ConfigureAwait(false);
                last = snapshot;
                if (snapshot.Phase != PrintJobPhase.Completed)
                {
                    return new BlankSplitBatchResult(false, stat, threshold, splitApplied, simplexBlockCountFinal, sheetsTaken, trayBefore, trayAfter, false, printed, snapshot,
                        snapshot.Phase == PrintJobPhase.Skipped ? "任务已跳过/入补救台账，停止后续块。" : $"任务未完成（{snapshot.Phase}）：{snapshot.Error ?? snapshot.Label}");
                }

                printed++;
            }
        }

        return new BlankSplitBatchResult(true, stat, threshold, splitApplied, simplexBlockCountFinal, sheetsTaken, trayBefore, trayAfter, stoppedForPickup, printed, last, null, untendedLog);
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
