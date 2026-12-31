using System.IO;
using System.Text.Json.Nodes;
using Hn.Core.Batching;
using Hn.Desktop.ViewModels;
using Hn.Printing;

namespace Hn.Desktop.ViewModels.Tests;

public class BlankSplitBatchCoordinatorTests
{
    private static PrintSprintJob Job(string label, int pages, PrintSequenceMode mode = PrintSequenceMode.ManualDuplex, int copies = 1) => new()
    {
        Id = label,
        SourcePath = label + ".pdf",
        StagedPath = label + ".pdf",
        DisplayName = label + ".pdf",
        Pages = Enumerable.Range(1, pages).ToList(),
        Copies = copies,
        Mode = mode,
        PageRange = pages == 1 ? "" : "1-" + pages,
        OrderNumber = "HN20261221-TEST",
    };

    private static PrintSprintSnapshot Done(PrintSprintJob job) => new(PrintJobPhase.Completed, job.Id, job.DisplayName, job.Mode == PrintSequenceMode.ManualDuplex, false, false, null, null, job.Pages.Count * job.Copies, 0, null, null);

    [Fact]
    public async Task Unattended_mode_only_logs_high_blank_rate_and_never_reorders_splits_or_touches_tray()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-blank-unattended-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var tray = Path.Combine(dir, "tray.json");
            File.WriteAllText(tray, "{\"sheets\":10}");
            var jobs = new[] { Job("D", 4), Job("S1", 1), Job("S2", 1, PrintSequenceMode.ManualDuplex, 2) };
            var order = new List<string>();
            var confirmCalls = 0;
            var coordinator = new BlankSplitBatchCoordinator((job, _) => { order.Add(job.Id); return Task.FromResult(Done(job)); });
            var result = await coordinator.RunAsync(jobs, interactive: false, confirm: _ => { confirmCalls++; return Task.FromResult(true); }, trayLedgerPath: tray);
            Assert.True(result.Success);
            Assert.False(result.SplitApplied);
            Assert.Equal(0, confirmCalls);
            Assert.Equal(new[] { "D", "S1", "S2" }, order);
            Assert.Contains("只记日志不拆单", result.UntendedLog);
            Assert.Equal(0, result.SheetsTaken);
            Assert.Equal(10, JsonNode.Parse(File.ReadAllText(tray))!["sheets"]!.GetValue<int>());
            Assert.True(BlankSplit.ShouldSplit(result.Stat, BlankSplitThresholdForTest(result)));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    private static double BlankSplitThresholdForTest(BlankSplitBatchResult result) => result.Threshold;

    [Fact]
    public async Task Interactive_confirm_splits_simplex_blocks_first_prompts_pickup_then_deducts_exact_sheets_and_prints_duplex_after()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-blank-split-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var tray = Path.Combine(dir, "tray.json");
            File.WriteAllText(tray, "{\"sheets\":10}");
            var jobs = new[] { Job("D", 4), Job("S1", 1), Job("S2", 1, PrintSequenceMode.ManualDuplex, 2) };
            var order = new List<string>();
            var prompts = new List<BlankSplitPrompt>();
            var trayAtPickup = -1;
            var coordinator = new BlankSplitBatchCoordinator((job, _) => { order.Add(job.Id); return Task.FromResult(Done(job)); });
            var result = await coordinator.RunAsync(jobs, interactive: true, confirm: prompt =>
            {
                prompts.Add(prompt);
                if (prompt.Kind == "pickup")
                {
                    trayAtPickup = JsonNode.Parse(File.ReadAllText(tray))!["sheets"]!.GetValue<int>();
                }
                return Task.FromResult(true);
            }, trayLedgerPath: tray);
            Assert.True(result.Success);
            Assert.True(result.SplitApplied);
            Assert.Equal(2, result.SimplexBlockCount);
            Assert.Equal(3, result.SheetsTaken); // S1 1 张 + S2 1页×2份 2 张（单面块）
            Assert.Equal(10, result.TrayBefore);
            Assert.Equal(7, result.TrayAfter);
            Assert.Equal(10, trayAtPickup); // 取走确认前不扣
            Assert.Equal(new[] { "split", "pickup" }, prompts.Select(prompt => prompt.Kind).ToArray());
            Assert.Contains("S1", prompts[0].SimplexLabels);
            Assert.Contains("D", prompts[0].DuplexLabels);
            Assert.Equal(new[] { "S1", "S2", "D" }, order);
            Assert.Equal(3, result.PrintedCount);
            var ledger = JsonNode.Parse(File.ReadAllText(tray))!.AsObject();
            Assert.Equal(7, ledger["sheets"]!.GetValue<int>());
            Assert.Equal(3, ledger["last_deducted"]!.GetValue<int>());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Declining_split_keeps_original_order_and_never_deducts_tray()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-blank-decline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var tray = Path.Combine(dir, "tray.json");
            File.WriteAllText(tray, "{\"sheets\":10}");
            var jobs = new[] { Job("D", 4), Job("S1", 1), Job("S2", 1) };
            var order = new List<string>();
            var prompts = new List<string>();
            var coordinator = new BlankSplitBatchCoordinator((job, _) => { order.Add(job.Id); return Task.FromResult(Done(job)); });
            var result = await coordinator.RunAsync(jobs, interactive: true, confirm: prompt => { prompts.Add(prompt.Kind); return Task.FromResult(false); }, trayLedgerPath: tray);
            Assert.True(result.Success);
            Assert.False(result.SplitApplied);
            Assert.Equal(new[] { "split" }, prompts);
            Assert.Equal(new[] { "D", "S1", "S2" }, order);
            Assert.Equal(10, JsonNode.Parse(File.ReadAllText(tray))!["sheets"]!.GetValue<int>());
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Declining_pickup_after_simplex_blocks_still_prints_rest_without_tray_deduction()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-blank-pickup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var tray = Path.Combine(dir, "tray.json");
            File.WriteAllText(tray, "{\"sheets\":10}");
            var jobs = new[] { Job("D", 4), Job("S1", 1), Job("S2", 1) };
            var order = new List<string>();
            var prompts = new List<string>();
            var coordinator = new BlankSplitBatchCoordinator((job, _) => { order.Add(job.Id); return Task.FromResult(Done(job)); });
            var result = await coordinator.RunAsync(jobs, interactive: true, confirm: prompt =>
            {
                prompts.Add(prompt.Kind);
                return Task.FromResult(prompt.Kind != "pickup");
            }, trayLedgerPath: tray);
            Assert.True(result.Success);
            Assert.True(result.SplitApplied);
            Assert.False(result.StoppedForPickup);
            Assert.Equal(new[] { "S1", "S2", "D" }, order);
            Assert.Equal(new[] { "split", "pickup" }, prompts);
            Assert.Equal(0, result.SheetsTaken);
            Assert.Equal(10, JsonNode.Parse(File.ReadAllText(tray))!["sheets"]!.GetValue<int>());
            Assert.Null(result.Error);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Auto_duplex_printer_skips_blank_split_and_bundle_id_keeps_bundled_entries_together()
    {
        var jobs = new[] { Job("D", 4), Job("S1", 1), Job("S2", 1, PrintSequenceMode.ManualDuplex, 2) };
        var order = new List<string>();
        var prompts = 0;
        var coordinator = new BlankSplitBatchCoordinator((job, _) => { order.Add(job.Id); return Task.FromResult(Done(job)); });
        var autoResult = await coordinator.RunAsync(
            jobs,
            interactive: true,
            confirm: _ => { prompts++; return Task.FromResult(true); },
            isAutoDuplexPrinter: true);
        Assert.True(autoResult.Success);
        Assert.False(autoResult.SplitApplied);
        Assert.Equal(0, prompts);
        Assert.Equal(new[] { "D", "S1", "S2" }, order);

        // 捆绑在一起的混合块（bundleId 相同）绝不拆开：即使空白率超阈值也不拆单面子项。
        order.Clear();
        var bundled = new[]
        {
            Job("D", 4) with { BundleId = "B1" },
            Job("S1", 1) with { BundleId = "B1" },
            Job("S2", 1) with { BundleId = "B1" },
        };
        var bundleResult = await coordinator.RunAsync(
            bundled,
            interactive: true,
            confirm: _ => { prompts++; return Task.FromResult(true); },
            thresholdOverride: 0.25,
            isAutoDuplexPrinter: false);
        Assert.True(bundleResult.Success);
        Assert.False(bundleResult.SplitApplied);
        Assert.Equal(0.25, bundleResult.Threshold);
        Assert.Equal(new[] { "D", "S1", "S2" }, order);
    }

    [Fact]
    public async Task Min_blanks_alone_triggers_split_and_reports_stage_and_progress()
    {
        var jobs = new[]
        {
            Job("S", 60, PrintSequenceMode.Simplex),
            Job("D", 416, PrintSequenceMode.ManualDuplex),
        };
        var order = new List<string>();
        var stages = new List<BlankSplitStageUpdate>();
        var progress = new List<(int Sent, int Total)>();
        var prompts = new List<BlankSplitPrompt>();
        var coordinator = new BlankSplitBatchCoordinator(async (job, hooks, _) =>
        {
            order.Add(job.Id);
            hooks?.OnProgress?.Invoke(job.Pages.Count / 2, job.Pages.Count);
            hooks?.OnProgress?.Invoke(job.Pages.Count, job.Pages.Count);
            await Task.CompletedTask;
            return Done(job);
        });
        var result = await coordinator.RunAsync(
            jobs,
            interactive: true,
            decide: prompt =>
            {
                prompts.Add(prompt);
                return Task.FromResult(new BlankSplitDecision("split", Remember: true));
            },
            thresholdOverride: 0.40,
            minBlanksOverride: BlankSplit.ThresholdBlanks,
            onStage: stages.Add,
            onProgress: (sent, total) => progress.Add((sent, total)));
        Assert.True(result.Success, result.Error);
        Assert.True(result.SplitApplied);
        Assert.Equal(30, result.MinBlanks);
        Assert.Equal(new[] { "split", "pickup" }, prompts.Select(p => p.Kind).ToArray());
        Assert.Equal(268, prompts[0].Stat.Sheets);
        Assert.Equal(60, prompts[0].Stat.Blanks);
        Assert.Equal(30, prompts[0].MinBlanks);
        Assert.Equal(1, prompts[0].SimplexFiles);
        Assert.Equal(1, prompts[0].DuplexFiles);
        Assert.Equal(60, prompts[0].TakeSheets);
        Assert.Contains("张数 ≥30 张", prompts[0].Message);
        Assert.Equal(new[] { "S", "D" }, order);
        Assert.Equal(new[] { "printing_simplex", "printing_rest", "done" }, stages.Select(s => s.Stage).ToArray());
        Assert.Equal((1, 60), (stages[0].Files, stages[0].Sheets));
        Assert.Equal((1, 208), (stages[1].Files, stages[1].Sheets));
        Assert.NotEmpty(progress);
        Assert.Equal((476, 476), progress[^1]);
    }

    [Fact]
    public async Task Ask_false_splits_directly_without_prompt()
    {
        var jobs = new[] { Job("D", 4), Job("S", 1, PrintSequenceMode.Simplex), Job("S", 1, PrintSequenceMode.Simplex) };
        var order = new List<string>();
        var prompts = new List<string>();
        var coordinator = new BlankSplitBatchCoordinator((job, _) => { order.Add(job.Id); return Task.FromResult(Done(job)); });
        var result = await coordinator.RunAsync(
            jobs,
            interactive: true,
            confirm: prompt => { prompts.Add(prompt.Kind); return Task.FromResult(false); },
            ask: false);
        Assert.True(result.Success, result.Error);
        Assert.True(result.SplitApplied);
        Assert.Equal(new[] { "pickup" }, prompts); // 没有询问阶段，只剩取纸确认（false=未取走，照打）
        Assert.Equal(0, result.SheetsTaken);
        Assert.Equal(new[] { "S", "S", "D" }, order);
    }

    [Fact]
    public async Task Bundled_only_simplex_entries_abort_split_even_when_threshold_hit()
    {
        var jobs = new[]
        {
            Job("D", 4) with { BundleId = "B1" },
            Job("S1", 1) with { BundleId = "B1" },
            Job("S2", 1) with { BundleId = "B1" },
        };
        var order = new List<string>();
        var stages = new List<BlankSplitStageUpdate>();
        var coordinator = new BlankSplitBatchCoordinator((job, _) => { order.Add(job.Id); return Task.FromResult(Done(job)); });
        var result = await coordinator.RunAsync(
            jobs,
            interactive: true,
            ask: false,
            thresholdOverride: 0.25,
            onStage: stages.Add);
        Assert.True(result.Success, result.Error);
        Assert.False(result.SplitApplied);
        Assert.Equal(new[] { "D", "S1", "S2" }, order);
        Assert.Equal(new[] { "aborted" }, stages.Select(s => s.Stage).ToArray());
    }
}
