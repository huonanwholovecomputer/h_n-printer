using System.IO;
using System.Text.Json.Nodes;
using Hn.Station;

namespace Hn.Station.Console.Tests;

public class StationConsoleViewModelTests
{
    private static StationConsoleViewModel Create(
        FakeConsoleController controller,
        Action<bool>? applyTheme = null,
        bool? darkOverride = false,
        int refreshMs = 0,
        string? configPath = null)
        => new(controller, configPath ?? controller.ConfigPath, darkOverride, refreshMs, applyTheme ?? (_ => { }));

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "等待条件超时");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Initial_state_and_awaiting_flip_mapping_match_contract()
    {
        var preview = ConsoleScenarios.Create("awaiting_flip");
        var controller = new FakeConsoleController
        {
            Config = preview.Config,
            Snapshot = preview.Snapshot,
            CloudState = preview.CloudState,
            PrinterStatus = preview.PrinterStatus,
            Logs = preview.RecentLogs,
            Printers = preview.Printers,
        };
        var vm = Create(controller);
        Assert.Equal("info", vm.HeroLevel);
        Assert.Equal("读取中…", vm.HeroTitle);
        Assert.Equal("当前状态", vm.HeroEyebrow);
        Assert.Equal("就绪：可在上方直接启停接单或切换真机模式", vm.FeedbackMessage);
        Assert.Empty(vm.QueueRows);
        Assert.False(vm.CanStartPrint);

        await vm.RefreshAsync();
        Assert.Equal("warn", vm.HeroLevel);
        Assert.Equal("当前状态", vm.HeroEyebrow);
        Assert.Equal("待人工翻纸 · 等待第 2 趟确认", vm.HeroTitle);
        Assert.Contains("TEST-实验报告.pdf", vm.HeroDetail);
        Assert.Contains("预计 2 张纸", vm.HeroDetail);
        Assert.Contains("STATION-DEMO-01", vm.HeaderRightText);
        Assert.Contains("在线", vm.HeaderRightText);
        Assert.Contains("更新 20:15:22", vm.HeaderRightText);

        Assert.False(vm.ShowFaultAction);
        Assert.True(vm.ShowFlipActions);
        Assert.True(vm.ShowHeroActions);
        Assert.True(vm.IsClaiming);
        Assert.False(vm.IsPaused);
        Assert.True(vm.ShowClaimStop);
        Assert.False(vm.ShowClaimEnable);
        Assert.True(vm.ShowPauseAction);
        Assert.False(vm.ShowResumeAction);
        Assert.True(vm.CanClaim);
        Assert.True(vm.CanPause);
        Assert.True(vm.CanContextAction);
        Assert.False(vm.CanStartPrint);

        Assert.Equal("真机 · 手动双面", vm.ModeValue);
        Assert.Equal("起打：人工点开始（dry_run=false）", vm.ModeDetail);
        Assert.Equal("ok", vm.ModeTone);
        Assert.Equal("TEST-Printer-A4", vm.PrinterValue);
        Assert.Equal("打印队列正常 · A4", vm.PrinterDetail);
        Assert.Equal("ok", vm.PrinterDetailTone);
        Assert.Equal("在线 · 已启用接单", vm.CloudValue);
        Assert.Equal("云端队列 3 单 · 上限 20", vm.CloudDetail);
        Assert.Equal("ok", vm.CloudTone);
        Assert.Equal("1 条待发", vm.OutboxValue);
        Assert.Contains("等待网络重试", vm.OutboxDetail);
        Assert.Equal("warn", vm.OutboxTone);
        Assert.Equal("CPU 12% · 内存 57%", vm.SystemValue);
        Assert.Equal("已用 9,120 MB / 共 16,000 MB", vm.SystemDetail);
        Assert.Equal("ok", vm.SystemTone);

        Assert.Equal("云端待打队列（3 单）", vm.QueueTitle);
        Assert.Equal(3, vm.QueueRows.Count);
        var q0 = vm.QueueRows[0];
        Assert.Equal("HN20261230-0003", q0.OrderNumber);
        Assert.Equal("TEST-课程作业.docx", q0.FileName);
        Assert.Equal("1", q0.CopiesText);
        Assert.Equal("单面", q0.DuplexText);
        Assert.Equal("人工", q0.StartText);
        Assert.Equal("warn", q0.StartTone);
        Assert.Equal("2", vm.QueueRows[1].CopiesText);
        Assert.Equal("双面", vm.QueueRows[1].DuplexText);
        Assert.Equal("人工", vm.QueueRows[1].StartText);
        Assert.Equal("人工", vm.QueueRows[2].StartText);
        Assert.Equal("warn", vm.QueueRows[2].StartTone);

        Assert.Equal(4, vm.BatchRows.Count);
        var b0 = vm.BatchRows[0];
        Assert.Equal("12-30 20:15:22", b0.Time);
        Assert.Equal("待人工翻纸", b0.StatusText);
        Assert.Equal("warn", b0.StatusTone);
        Assert.Equal("3", b0.PagesText);
        Assert.Equal("2", b0.SheetsText);
        Assert.Equal("9f3a2c1b8e7d4f60…", b0.BatchText);
        var b1 = vm.BatchRows[1];
        Assert.Equal("已完成", b1.StatusText);
        Assert.Equal("ok", b1.StatusTone);
        Assert.Equal("2", b1.SheetsText);
        Assert.Equal("4", b1.PagesText);
        Assert.Equal("今日完成 3 · 失败 0", vm.TodaySummary);
        Assert.Equal("muted", vm.TodaySummaryTone);
        Assert.Contains("最近日志：", vm.LastLogText);
        Assert.Contains("第 1 趟完成", vm.LastLogText);
        Assert.Equal(StationConsoleViewModel.FooterHintText, vm.FooterHint);
        Assert.Contains("F11 全屏", vm.FooterHint);
        Assert.Equal(1, vm.LastSnapshot!.OutboxPending);
        Assert.True(controller.LoadSnapshotCount == 1);
        Assert.True(controller.CloudFetchCount == 1);
        Assert.True(controller.PrinterCheckCount == 1);

        Assert.False(vm.CanStartPrint);
        vm.SelectFirstQueueRow();
        Assert.NotNull(vm.SelectedQueueItem);
        Assert.Equal(1025, vm.SelectedQueueItem!.TaskId);
        Assert.True(vm.CanStartPrint);
    }

    [Fact]
    public async Task Normal_and_fault_scenarios_map_hero_tables_and_actions()
    {
        var normalPreview = ConsoleScenarios.Create("normal");
        var normal = Create(new FakeConsoleController
        {
            Config = normalPreview.Config,
            Snapshot = normalPreview.Snapshot,
            CloudState = normalPreview.CloudState,
            PrinterStatus = normalPreview.PrinterStatus,
        });
        await normal.RefreshAsync();
        Assert.Equal("ok", normal.HeroLevel);
        Assert.Equal("当前状态 · 正常", normal.HeroEyebrow);
        Assert.Equal("正常待机", normal.HeroTitle);
        Assert.Equal("等待云端订单…", normal.HeroDetail);
        Assert.False(normal.ShowHeroActions);
        Assert.False(normal.ShowFaultAction);
        Assert.False(normal.ShowFlipActions);
        Assert.True(normal.ShowClaimStop);
        Assert.Equal("云端待打队列（2 单）", normal.QueueTitle);
        Assert.Equal(2, normal.QueueRows.Count);
        Assert.Equal("自动", normal.QueueRows[0].StartText);
        Assert.Equal("info", normal.QueueRows[0].StartTone);
        Assert.Equal(4, normal.BatchRows.Count);
        Assert.Equal("失败", normal.BatchRows[2].StatusText);
        Assert.Equal("error", normal.BatchRows[2].StatusTone);
        Assert.Equal("今日完成 5 · 失败 1", normal.TodaySummary);
        Assert.Equal("warn", normal.TodaySummaryTone);
        Assert.Equal("0 条 · 已发完", normal.OutboxValue);
        Assert.Equal("ok", normal.OutboxTone);
        normal.SelectFirstQueueRow();
        Assert.True(normal.CanStartPrint);

        var faultPreview = ConsoleScenarios.Create("fault");
        var fault = Create(new FakeConsoleController
        {
            Config = faultPreview.Config,
            Snapshot = faultPreview.Snapshot,
            CloudState = faultPreview.CloudState,
            PrinterStatus = faultPreview.PrinterStatus,
        });
        await fault.RefreshAsync();
        Assert.Equal("error", fault.HeroLevel);
        Assert.Equal("当前状态 · 异常", fault.HeroEyebrow);
        Assert.Equal("站点已停止领单 · 需要人工处理", fault.HeroTitle);
        Assert.Contains("FAULT：PARTIAL_PRINT", fault.HeroDetail);
        Assert.True(fault.HasFault);
        Assert.True(fault.ShowFaultAction);
        Assert.False(fault.ShowFlipActions);
        Assert.True(fault.ShowResumeAction);
        Assert.False(fault.ShowPauseAction);
        Assert.Equal("站点已暂停", fault.CloudValue);
        Assert.Equal("warn", fault.CloudTone);
        Assert.Contains("站点进入 fault", fault.CloudDetail);
        Assert.Single(fault.QueueRows);
        Assert.True(fault.QueueRows[0].IsPlaceholder);
        Assert.Equal("—", fault.QueueRows[0].OrderNumber);
        Assert.Equal("当前无排队任务", fault.QueueRows[0].FileName);
        Assert.False(fault.CanStartPrint);
        Assert.Equal("今日完成 2 · 失败 1", fault.TodaySummary);
        Assert.Equal("失败", fault.BatchRows[0].StatusText);
        Assert.Equal("error", fault.BatchRows[0].StatusTone);
        Assert.Equal("3", fault.BatchRows[0].PagesText);
        Assert.Equal("2", fault.BatchRows[0].SheetsText);
        Assert.True(fault.CanSettings);
        Assert.True(fault.CanContextAction);
        fault.SelectFirstQueueRow();
        Assert.Null(fault.SelectedQueueItem);
        Assert.False(fault.CanStartPrint);
    }

    [Fact]
    public async Task Fault_and_awaiting_flip_can_show_both_context_action_groups()
    {
        var preview = ConsoleScenarios.Create("fault");
        preview.CloudState.AwaitingFlip = new JsonObject
        {
            ["task_id"] = 1024,
            ["order_id"] = 2048,
            ["order_number"] = "HN20261230-0002",
            ["file_name"] = "TEST-实验报告.pdf",
            ["batch_id"] = "9f3a2c1b8e7d4f60a1b2c3d4e5f60718",
            ["sheets_expected"] = 2,
        };
        var controller = new FakeConsoleController
        {
            Config = preview.Config,
            Snapshot = preview.Snapshot,
            CloudState = preview.CloudState,
            PrinterStatus = preview.PrinterStatus,
        };
        var vm = Create(controller);
        await vm.RefreshAsync();
        // FAULT 优先决定 Hero 标题，但云端 awaiting_flip 仍保留在快捷动作区（对齐 Python）。
        Assert.Equal("error", vm.HeroLevel);
        Assert.Equal("站点已停止领单 · 需要人工处理", vm.HeroTitle);
        Assert.True(vm.ShowFaultAction);
        Assert.True(vm.ShowFlipActions);
        Assert.True(vm.ShowHeroActions);
        await vm.ConfirmFlipAsync();
        var call = Assert.Single(controller.SendCalls);
        Assert.Equal(("flip_confirm", 1024L, 2048L, "9f3a2c1b8e7d4f60a1b2c3d4e5f60718", ""), call);
        Assert.Equal("已确认翻纸，下发「继续打第 2 趟」指令", vm.FeedbackMessage);
    }

    [Fact]
    public async Task Config_invalid_cloud_failure_and_card_thresholds()
    {
        var invalidSnapshot = new StationStatusSnapshot
        {
            ConfigOk = false,
            Error = "FileNotFoundException: 配置文件不存在",
            GeneratedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            DryRun = true,
            LedgerOk = false,
        };
        var controller = new FakeConsoleController
        {
            Snapshot = invalidSnapshot,
            CloudState = StationCloudState.Failure("network down"),
        };
        var vm = Create(controller);
        await vm.RefreshAsync();
        Assert.Equal("error", vm.HeroLevel);
        Assert.Equal("当前状态 · 异常", vm.HeroEyebrow);
        Assert.Equal("无法读取站点配置", vm.HeroTitle);
        Assert.Contains("配置文件不存在", vm.HeroDetail);
        Assert.False(vm.IsConfigOk);
        Assert.Equal("—", vm.ModeValue);
        Assert.Equal("—", vm.PrinterValue);
        Assert.Equal("—", vm.CloudValue);
        Assert.Equal("—", vm.OutboxValue);
        Assert.Equal("—", vm.SystemValue);
        Assert.Equal("", vm.TodaySummary);
        Assert.Equal("", vm.LastLogText);
        Assert.True(vm.CanSettings);
        Assert.False(vm.CanClaim);
        Assert.False(vm.CanPause);
        Assert.False(vm.CanLogs);
        Assert.True(vm.CanRefresh);
        Assert.False(vm.CanContextAction);
        Assert.Equal("更新 " + DateTimeOffset.FromUnixTimeSeconds((long)invalidSnapshot.GeneratedAt).ToLocalTime().ToString("HH:mm:ss"), vm.HeaderRightText);
        Assert.Single(vm.QueueRows);
        Assert.True(vm.QueueRows[0].IsPlaceholder);
        Assert.Single(vm.BatchRows);
        Assert.True(vm.BatchRows[0].IsPlaceholder);

        // 正常配置下的云端失败 / 空打印机 / 阈值色 / 账本失败。
        var snapshot = new StationStatusSnapshot
        {
            ConfigOk = true,
            GeneratedAt = 1_800_000_000,
            DryRun = false,
            PrinterName = "",
            Paper = "",
            LedgerOk = true,
            OutboxPending = 2,
            OutboxLastError = "HTTP 503（事件回报）",
            System = new SystemResourceSnapshot { Ok = true, CpuPct = 65, MemPct = 50, UsedMb = 100, TotalMb = 200 },
        };
        var cloud = new StationCloudState
        {
            Success = false,
            Error = "CloudException: HTTP 503: 后端暂时不可用，超过四十四个字符的详细错误会被截断到这里",
        };
        var controller2 = new FakeConsoleController { Snapshot = snapshot, CloudState = cloud };
        var vm2 = Create(controller2);
        await vm2.RefreshAsync();
        Assert.Equal("未设置", vm2.PrinterValue);
        Assert.Equal("error", vm2.PrinterTone);
        Assert.Equal("请在「站点设置」选择打印机", vm2.PrinterDetail);
        Assert.Equal("读取失败", vm2.CloudValue);
        Assert.Equal("warn", vm2.CloudTone);
        Assert.Equal(44, vm2.CloudDetail.Length);
        Assert.False(vm2.IsClaiming);
        Assert.True(vm2.ShowClaimEnable);
        Assert.Equal("2 条待发", vm2.OutboxValue);
        Assert.Equal("HTTP 503（事件回报）", vm2.OutboxDetail);
        Assert.Equal("CPU 65% · 内存 50%", vm2.SystemValue);
        Assert.Equal("warn", vm2.SystemTone);
        Assert.Equal("已用 100 MB / 共 200 MB", vm2.SystemDetail);
        Assert.Single(vm2.QueueRows);
        Assert.True(vm2.QueueRows[0].IsPlaceholder);

        snapshot.DryRun = true;
        snapshot.PrinterName = "";
        snapshot.System = new SystemResourceSnapshot { Ok = true, CpuPct = 86, MemPct = 50, UsedMb = 1, TotalMb = 2 };
        cloud.Success = true;
        cloud.Online = true;
        cloud.Paused = true;
        cloud.PauseReason = "换纸";
        cloud.TakeOrders = false;
        cloud.Claiming = null;
        await vm2.RefreshAsync();
        Assert.Equal("warn", vm2.PrinterTone);
        Assert.Equal("演练模式可留空", vm2.PrinterDetail);
        Assert.Equal("站点已暂停", vm2.CloudValue);
        Assert.Equal("换纸", vm2.CloudDetail);
        Assert.True(vm2.IsPaused);
        Assert.False(vm2.IsClaiming);
        Assert.True(vm2.ShowResumeAction);
        Assert.False(vm2.ShowPauseAction);
        Assert.Equal("error", vm2.SystemTone);

        cloud.Paused = false;
        cloud.PauseReason = "";
        cloud.Online = false;
        cloud.Claiming = true;
        await vm2.RefreshAsync();
        Assert.Equal("云端看不到在线", vm2.CloudValue);
        Assert.Equal("error", vm2.CloudTone);
        Assert.Equal("等待下一轮站点心跳", vm2.CloudDetail);

        cloud.Online = true;
        cloud.TakeOrders = false;
        await vm2.RefreshAsync();
        Assert.Equal("在线 · 未启用接单", vm2.CloudValue);
        Assert.Equal("warn", vm2.CloudTone);
        Assert.Equal("点上方「启用接单」后工作台可见", vm2.CloudDetail);
        Assert.Equal("warn", vm2.CloudDetailTone);

        snapshot.LedgerOk = false;
        snapshot.LedgerError = "SQLite Error: database is locked (very long message for truncation)";
        snapshot.OutboxPending = 0;
        snapshot.System = new SystemResourceSnapshot { Ok = true, CpuPct = null, MemPct = 50, UsedMb = 0, TotalMb = 0 };
        await vm2.RefreshAsync();
        Assert.Equal("账本不可用", vm2.OutboxValue);
        Assert.Equal("warn", vm2.OutboxTone);
        Assert.Equal(44, vm2.OutboxDetail.Length);
        Assert.Contains("账本读取失败", vm2.TodaySummary);
        Assert.Equal("warn", vm2.TodaySummaryTone);
        Assert.Single(vm2.BatchRows);
        Assert.True(vm2.BatchRows[0].IsPlaceholder);
        Assert.Equal("CPU —% · 内存 50%", vm2.SystemValue);

        snapshot.System = new SystemResourceSnapshot { Ok = false };
        await vm2.RefreshAsync();
        Assert.Equal("—", vm2.SystemValue);
        Assert.Equal("采集不可用", vm2.SystemDetail);
        Assert.Equal("muted", vm2.SystemTone);

        var dryPreview = ConsoleScenarios.Create("awaiting_flip");
        var dryController = new FakeConsoleController
        {
            Config = dryPreview.Config,
            Snapshot = dryPreview.Snapshot,
            CloudState = dryPreview.CloudState,
            PrinterStatus = dryPreview.PrinterStatus,
        };
        dryController.Snapshot.DryRun = true;
        dryController.Snapshot.PrinterName = "TEST-Printer-A4";
        dryController.Snapshot.Active = Array.Empty<StationBatchSnapshot>();
        dryController.CloudState.AwaitingFlip = null;
        var dryVm = Create(dryController);
        await dryVm.RefreshAsync();
        Assert.Equal("warn", dryVm.HeroLevel);
        Assert.Equal("演练模式 · 运行正常", dryVm.HeroTitle);
        Assert.Contains("演练模式（dry_run=true）不会真实出纸。", dryVm.HeroDetail);
        Assert.Equal("演练模式（不出纸）", dryVm.ModeValue);
        Assert.Contains("云端申报：手动双面 · 人工点开始", dryVm.ModeDetail);
    }

    [Fact]
    public async Task Queue_selection_preserves_row_and_clears_on_failure_or_removal()
    {
        var preview = ConsoleScenarios.Create("awaiting_flip");
        var controller = new FakeConsoleController
        {
            Config = preview.Config,
            Snapshot = preview.Snapshot,
            CloudState = preview.CloudState,
            PrinterStatus = preview.PrinterStatus,
        };
        var vm = Create(controller);
        await vm.RefreshAsync();
        Assert.False(vm.CanStartPrint);
        vm.SelectedQueueItem = vm.QueueRows[1];
        Assert.True(vm.CanStartPrint);
        Assert.Equal(1026, vm.SelectedQueueItem!.TaskId);

        await vm.RefreshAsync();
        Assert.NotNull(vm.SelectedQueueItem);
        Assert.Equal(1026, vm.SelectedQueueItem!.TaskId);
        Assert.Equal("人工", vm.SelectedQueueItem.StartText);

        // 选中行被移除后清空选择并禁用开始出纸。
        var changed = (JsonObject)controller.CloudState.QueuePreview[0].DeepClone();
        changed["task_id"] = 2000;
        controller.CloudState.QueuePreview = new[] { changed };
        await vm.RefreshAsync();
        Assert.Null(vm.SelectedQueueItem);
        Assert.False(vm.CanStartPrint);

        // 云端失败：清空队列、回到占位行。
        controller.CloudState = StationCloudState.Failure("network down");
        await vm.RefreshAsync();
        Assert.Single(vm.QueueRows);
        Assert.True(vm.QueueRows[0].IsPlaceholder);
        Assert.False(vm.CanStartPrint);

        // 恢复云端后无选择时仍禁用按钮，选中首行才可用；超过 12 条只展示前 12 条。
        var many = new JsonArray();
        for (var i = 0; i < 15; i++)
        {
            many.Add(new JsonObject
            {
                ["task_id"] = 5000 + i,
                ["order_id"] = 6000 + i,
                ["order_number"] = $"HN20261230-{i:0000}",
                ["file_name"] = $"TEST-file-{i}.pdf",
                ["copies"] = 1,
                ["simplex"] = true,
                ["auto_print"] = true,
            });
        }
        controller.CloudState = new StationCloudState
        {
            Success = true,
            Online = true,
            TakeOrders = true,
            Claiming = true,
            QueueDepth = 15,
            QueuePreview = many.Select(n => (JsonObject)n!.DeepClone()).ToList(),
            Capabilities = new JsonObject { ["duplex"] = "manual", ["auto_start"] = false },
            AutoStart = false,
        };
        await vm.RefreshAsync();
        Assert.Equal(12, vm.QueueRows.Count);
        Assert.Equal("云端待打队列（15 单）", vm.QueueTitle);
        Assert.Null(vm.SelectedQueueItem);
        Assert.False(vm.CanStartPrint);
        vm.SelectFirstQueueRow();
        Assert.Equal(5000, vm.SelectedQueueItem!.TaskId);
        Assert.True(vm.CanStartPrint);
    }

    [Fact]
    public async Task Control_actions_invoke_controller_with_expected_arguments()
    {
        var preview = ConsoleScenarios.Create("awaiting_flip");
        var controller = new FakeConsoleController
        {
            Config = preview.Config,
            Snapshot = preview.Snapshot,
            CloudState = preview.CloudState,
            PrinterStatus = preview.PrinterStatus,
        };
        var vm = Create(controller);
        await vm.RefreshAsync();
        vm.SelectFirstQueueRow();

        // 开始出纸要求先选中队列行。
        vm.SelectedQueueItem = null;
        await vm.StartSelectedPrintAsync();
        Assert.Empty(controller.SendCalls);
        Assert.Contains("选择", vm.FeedbackMessage);
        Assert.Equal("warn", vm.FeedbackTone);

        vm.SelectFirstQueueRow();
        await vm.StartSelectedPrintAsync();
        var start = Assert.Single(controller.SendCalls);
        Assert.Equal(("start_print", 1025L, 2049L, "", ""), start);
        Assert.Equal("已下发「开始出纸」指令", vm.FeedbackMessage);
        Assert.Equal("ok", vm.FeedbackTone);
        Assert.False(vm.IsActionBusy);

        await vm.SetClaimingAsync(false);
        await vm.SetClaimingAsync(true);
        Assert.Equal(new[] { false, true }, controller.SetClaimingCalls);
        Assert.Equal("已启用接单：工作台与移动端现在可选择本站", vm.FeedbackMessage);
        Assert.Equal("ok", vm.FeedbackTone);

        await vm.PauseAsync("  换纸  ");
        Assert.Equal(new[] { "换纸" }, controller.PauseCalls);
        Assert.Equal("站点已暂停接单（换纸）", vm.FeedbackMessage);
        await vm.ResumeAsync();
        Assert.Equal("站点已恢复接单", vm.FeedbackMessage);

        await vm.ConfirmFlipAsync();
        Assert.Equal(("flip_confirm", 1024L, 2048L, "9f3a2c1b8e7d4f60a1b2c3d4e5f60718", ""), controller.SendCalls[^1]);
        Assert.Equal("已确认翻纸，下发「继续打第 2 趟」指令", vm.FeedbackMessage);

        await vm.SkipFlipAsync();
        Assert.Equal(("flip_skip", 1024L, 2048L, "9f3a2c1b8e7d4f60a1b2c3d4e5f60718", ""), controller.SendCalls[^1]);
        Assert.Equal("已下发「跳过第 2 趟（进补救）」指令", vm.FeedbackMessage);

        await vm.ClearFaultAsync();
        Assert.Equal(1, controller.ClearFaultCount);
        Assert.Equal("已清除 FAULT 标记（若站点任务已退出，请重启站点后台任务）", vm.FeedbackMessage);

        var before = controller.LoadSnapshotCount;
        await vm.HandleSettingsSavedAsync("设置已保存并同步");
        Assert.Equal("设置已保存并同步", vm.FeedbackMessage);
        Assert.Equal("ok", vm.FeedbackTone);
        Assert.True(controller.LoadSnapshotCount > before);

        // 无等待翻纸批次时 Confirm/Skip 只提示不调用。
        var normalPreview = ConsoleScenarios.Create("normal");
        var noFlip = Create(new FakeConsoleController
        {
            Config = normalPreview.Config,
            Snapshot = normalPreview.Snapshot,
            CloudState = normalPreview.CloudState,
            PrinterStatus = normalPreview.PrinterStatus,
        });
        await noFlip.RefreshAsync();
        await noFlip.ConfirmFlipAsync();
        await noFlip.SkipFlipAsync();
        Assert.Contains("当前没有等待翻纸的批次", noFlip.FeedbackMessage);
        Assert.Equal("warn", noFlip.FeedbackTone);

        // 有 FAULT 时不能开始出纸。
        var faultPreview = ConsoleScenarios.Create("fault");
        var faultController = new FakeConsoleController
        {
            Config = faultPreview.Config,
            Snapshot = faultPreview.Snapshot,
            CloudState = faultPreview.CloudState,
            PrinterStatus = faultPreview.PrinterStatus,
        };
        var faultVm = Create(faultController);
        await faultVm.RefreshAsync();
        await faultVm.StartSelectedPrintAsync();
        Assert.Empty(faultController.SendCalls);
        Assert.Contains("FAULT", faultVm.FeedbackMessage);
    }

    [Fact]
    public async Task Action_busy_guard_blocks_overlap_and_manual_refresh_reports_feedback()
    {
        var preview = ConsoleScenarios.Create("normal");
        var gate = new TaskCompletionSource<ControlResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new FakeConsoleController
        {
            Config = preview.Config,
            Snapshot = preview.Snapshot,
            CloudState = preview.CloudState,
            PrinterStatus = preview.PrinterStatus,
            SetClaimingHandler = _ => gate.Task,
        };
        var vm = Create(controller);
        await vm.RefreshAsync();
        var first = vm.SetClaimingAsync(false);
        Assert.True(vm.IsActionBusy);
        Assert.False(vm.CanClaim);
        Assert.False(vm.CanPause);
        Assert.False(vm.CanSettings);
        Assert.False(vm.CanRefresh);
        Assert.False(vm.CanStartPrint);
        Assert.False(vm.CanContextAction);
        Assert.Equal("正在停止接单…", vm.FeedbackMessage);

        await vm.SetClaimingAsync(true);
        Assert.Single(controller.SetClaimingCalls);
        Assert.Equal("上一项操作还在进行中，请稍候…", vm.FeedbackMessage);
        Assert.Equal("warn", vm.FeedbackTone);

        gate.SetResult(new ControlResult(true, "已停止接单：本站已从接单列表中移除"));
        await first;
        Assert.False(vm.IsActionBusy);
        Assert.True(vm.CanClaim);
        Assert.Equal("已停止接单：本站已从接单列表中移除", vm.FeedbackMessage);
        Assert.Equal("ok", vm.FeedbackTone);

        await vm.ManualRefreshAsync();
        Assert.Equal("已刷新站点状态", vm.FeedbackMessage);
        Assert.Equal("ok", vm.FeedbackTone);
    }

    [Fact]
    public async Task Refresh_exception_sets_hero_error_and_recovers_next_round()
    {
        var preview = ConsoleScenarios.Create("normal");
        var fail = true;
        var controller = new FakeConsoleController
        {
            Config = preview.Config,
            Snapshot = preview.Snapshot,
            CloudState = preview.CloudState,
            PrinterStatus = preview.PrinterStatus,
            SnapshotHandler = _ => fail
                ? Task.FromException<StationStatusSnapshot>(new InvalidOperationException("数据库暂时不可用"))
                : Task.FromResult(preview.Snapshot),
        };
        var vm = Create(controller);
        await vm.RefreshAsync();
        Assert.Equal("error", vm.HeroLevel);
        Assert.Equal("当前状态 · 异常", vm.HeroEyebrow);
        Assert.Equal("控制台读取失败", vm.HeroTitle);
        Assert.Contains("InvalidOperationException", vm.HeroDetail);
        Assert.Contains("数据库暂时不可用", vm.HeroDetail);
        Assert.False(vm.IsClosed);

        fail = false;
        await vm.RefreshAsync();
        Assert.Equal("ok", vm.HeroLevel);
        Assert.Equal("正常待机", vm.HeroTitle);
    }

    [Fact]
    public async Task Close_discards_late_callback_and_polling_stops()
    {
        // 1) 晚到回调：刷新已发起，窗口关闭后才返回，结果必须被丢弃。
        var preview = ConsoleScenarios.Create("awaiting_flip");
        var gate = new TaskCompletionSource<StationCloudState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new FakeConsoleController
        {
            Config = preview.Config,
            Snapshot = preview.Snapshot,
            CloudState = preview.CloudState,
            PrinterStatus = preview.PrinterStatus,
            FetchCloudHandler = _ => gate.Task,
        };
        var vm = Create(controller);
        var pending = vm.RefreshAsync();
        await WaitUntilAsync(() => controller.CloudFetchCount == 1);
        vm.Close();
        Assert.True(vm.IsClosed);
        gate.SetResult(preview.CloudState);
        await pending;
        Assert.Null(vm.LastCloud);
        Assert.Null(vm.LastSnapshot);
        Assert.Equal("读取中…", vm.HeroTitle);
        Assert.Equal("info", vm.HeroLevel);

        // 2) 关闭后刷新直接返回；再次调用 Close 幂等。
        await vm.RefreshAsync();
        Assert.Equal(1, controller.CloudFetchCount);
        vm.Close();
        Assert.True(vm.IsClosed);

        // 3) 常驻轮询：定时刷新，StopAsync 取消并排空，停止后不再调用控制器。
        var loopController = new FakeConsoleController
        {
            Config = preview.Config,
            Snapshot = preview.Snapshot,
            CloudState = preview.CloudState,
            PrinterStatus = preview.PrinterStatus,
        };
        var loopVm = Create(loopController, refreshMs: 20);
        loopVm.StartPolling();
        await WaitUntilAsync(() => loopController.LoadSnapshotCount >= 2);
        await loopVm.StopAsync();
        Assert.True(loopVm.IsClosed);
        var countAfterStop = loopController.LoadSnapshotCount;
        await Task.Delay(80);
        Assert.Equal(countAfterStop, loopController.LoadSnapshotCount);
    }

    [Fact]
    public async Task Polling_cancellation_interrupts_hanging_fetch_and_stop_completes()
    {
        var preview = ConsoleScenarios.Create("normal");
        var fetchStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var controller = new FakeConsoleController
        {
            Config = preview.Config,
            Snapshot = preview.Snapshot,
            CloudState = preview.CloudState,
            PrinterStatus = preview.PrinterStatus,
            FetchCloudHandler = async ct =>
            {
                fetchStarted.TrySetResult(true);
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return preview.CloudState;
            },
        };
        var vm = Create(controller, refreshMs: 10);
        vm.StartPolling();
        await fetchStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await vm.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(vm.IsClosed);
        Assert.Equal(1, controller.CloudFetchCount);
    }

    [Fact]
    public async Task Theme_toggle_updates_state_persists_and_messages()
    {
        using var workspace = new TempWorkspace();
        var cfg = workspace.SaveConfig();
        var preview = ConsoleScenarios.Create("normal");
        var controller = new FakeConsoleController
        {
            Config = cfg,
            ConfigPath = workspace.ConfigPath,
            Snapshot = preview.Snapshot,
            CloudState = preview.CloudState,
            PrinterStatus = preview.PrinterStatus,
        };
        var applied = new List<bool>();

        // 无偏好文件：默认深色（对齐 Python status_ui）。
        Assert.True(ConsoleThemePreferences.LoadDark(workspace.ConfigPath));
        var vm = new StationConsoleViewModel(controller, workspace.ConfigPath, darkOverride: null, refreshMs: 0,
            applyTheme: applied.Add);
        Assert.True(vm.IsDark);
        Assert.Equal("浅色主题", vm.ThemeButtonText);
        Assert.Equal(new[] { true }, applied);
        await vm.RefreshAsync();
        Assert.Equal("ok", vm.HeroLevel);

        vm.ToggleTheme();
        Assert.False(vm.IsDark);
        Assert.Equal("深色主题", vm.ThemeButtonText);
        Assert.Equal(new[] { true, false }, applied);
        Assert.Equal("已切换为中性浅色主题", vm.FeedbackMessage);
        Assert.Equal("info", vm.FeedbackTone);
        var prefFile = Path.Combine(workspace.DataDir, ConsoleThemePreferences.FileName);
        Assert.True(File.Exists(prefFile));
        var saved = JsonNode.Parse(File.ReadAllText(prefFile))!.AsObject();
        Assert.Equal("light", saved["theme"]?.GetValue<string>());
        Assert.False(ConsoleThemePreferences.LoadDark(workspace.ConfigPath));

        // 重新构造会读取已保存的浅色偏好。
        var reloadedApplied = new List<bool>();
        var vm2 = new StationConsoleViewModel(controller, workspace.ConfigPath, darkOverride: null, refreshMs: 0,
            applyTheme: reloadedApplied.Add);
        Assert.False(vm2.IsDark);
        Assert.Equal("深色主题", vm2.ThemeButtonText);
        Assert.Equal(new[] { false }, reloadedApplied);

        vm2.ToggleTheme();
        Assert.True(vm2.IsDark);
        Assert.Equal("已切换为 VS Code Modern 深色主题", vm2.FeedbackMessage);
        Assert.Equal("dark", JsonNode.Parse(File.ReadAllText(prefFile))!["theme"]?.GetValue<string>());

        // 损坏 / 非法偏好回落默认深色；显式 --theme 构造不落盘。
        File.WriteAllText(prefFile, "{ not-json");
        Assert.True(ConsoleThemePreferences.LoadDark(workspace.ConfigPath));
        File.WriteAllText(prefFile, "{\"theme\":\"purple\"}");
        Assert.True(ConsoleThemePreferences.LoadDark(workspace.ConfigPath));
        var explicitVm = new StationConsoleViewModel(controller, workspace.ConfigPath, darkOverride: false, refreshMs: 0,
            applyTheme: _ => { });
        Assert.False(explicitVm.IsDark);
        explicitVm.ToggleTheme();
        Assert.True(explicitVm.IsDark);
        Assert.Equal("dark", JsonNode.Parse(File.ReadAllText(prefFile))!["theme"]?.GetValue<string>());
    }

    [Fact]
    public void Stage_labels_are_chinese_for_all_known_stages()
    {
        Assert.Equal("待打印", ConsoleStatusText.StageChinese("planned", "planned"));
        Assert.Equal("打印第1趟", ConsoleStatusText.StageChinese("printing_pass1", "printing_pass1"));
        Assert.Equal("待人工翻纸", ConsoleStatusText.StageChinese("awaiting_flip", "awaiting_flip"));
        Assert.Equal("打印第2趟", ConsoleStatusText.StageChinese("printing_pass2", "printing_pass2"));
        Assert.Equal("已完成", ConsoleStatusText.StageChinese("done", "done"));
        Assert.Equal("失败", ConsoleStatusText.StageChinese("aborted", "aborted"));
        Assert.Equal("—", ConsoleStatusText.StageChinese("", ""));
        Assert.Equal("未知", ConsoleStatusText.StageChinese("future_stage", "future_stage"));
        Assert.Equal("待人工翻纸", ConsoleStatusText.StageChinese("awaiting_flip", "custom chinese"));
        Assert.Equal("自定义状态", ConsoleStatusText.StageChinese("custom", "自定义状态"));
        Assert.Equal("仅单面", ConsoleStatusText.DuplexLabel(null));
        Assert.Equal("自动双面", ConsoleStatusText.DuplexLabel("AUTO"));
        Assert.Equal("手动双面", ConsoleStatusText.DuplexLabel("manual"));

        var unknown = BatchRow.FromSnapshot(new StationBatchSnapshot
        {
            BatchId = "short-id",
            Stage = "mystery",
            StageLabel = "mystery",
            PageCount = 0,
            ExpectedSheets = 0,
            CountedSheets = 0,
            Time = "",
        });
        Assert.Equal("未知", unknown.StatusText);
        Assert.Equal("—", unknown.PagesText);
        Assert.Equal("—", unknown.SheetsText);
        Assert.Equal("short-id…", unknown.BatchText);
        Assert.Equal("—", unknown.Time);
        Assert.Equal("warn", unknown.StatusTone);

        var remedy = BatchRow.FromSnapshot(new StationBatchSnapshot
        {
            BatchId = "remedy01-0000-0000-0000-000000000000",
            Stage = StationBatchStages.Aborted,
            StageLabel = "已跳过（补救）",
            IsRemedySkip = true,
            ExpectedSheets = 2,
            CountedSheets = 1,
            PageCount = 3,
            Time = "12-30 15:00:00",
        });
        Assert.Equal("已跳过（补救）", remedy.StatusText);
        Assert.Equal("warn", remedy.StatusTone);
        Assert.Equal(StationBatchStages.Aborted, remedy.Stage);
        var failed = BatchRow.FromSnapshot(new StationBatchSnapshot
        {
            BatchId = "failure01-0000-0000-0000-000000000000",
            Stage = StationBatchStages.Aborted,
            StageLabel = "失败",
            ExpectedSheets = 1,
            Time = "12-30 15:00:00",
        });
        Assert.Equal("失败", failed.StatusText);
        Assert.Equal("error", failed.StatusTone);
    }
}
