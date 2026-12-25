using System.IO;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.Batch;
using Hn.Desktop.ViewModels;
using Hn.Persistence;

namespace Hn.Desktop;

/// <summary>
/// 主窗口云端接单闭环：
///   · 启动时在后台按配置建立 CloudDesktopRuntime（cloud_take_orders=true 才自动连接）；
///   · 收到 auto_print 任务 → 自动下载 → accept_order → 走现有受控打印管线（RecordOnly/WinGdi）
///     → DesktopPrintSink 经在线实时通道回执 print_success/print_fail；
///   · 手动任务（auto_print=false）仍只进云端任务窗，不自动打印。
/// </summary>
public partial class MainWindow
{
    private readonly SemaphoreSlim _cloudRuntimeGate = new(1, 1);
    private readonly List<CloudPrintTask> _cloudAutoQueue = new();
    private readonly HashSet<int> _cloudAutoSeen = new();
    private bool _cloudAutoPumping;

    /// <summary>同订单多文件等待窗口（对齐 Python AUTO_PRINT_DEBOUNCE_MS 的防抖意图）；测试可缩短。</summary>
    internal TimeSpan CloudAutoPrintDebounce { get; set; } = TimeSpan.FromMilliseconds(2000);
    internal CloudDesktopRuntime? CloudRuntimeForTest => _ownedCloudRuntime;

    private CloudClientOptions ReadCloudOptions()
    {
        try
        {
            var document = PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json"));
            return CloudClientOptions.FromConfig(document.Root, SprintDataDirectory);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            DispatchLog("云端配置读取失败（原文件已保留）：" + exception.Message);
            return new CloudClientOptions();
        }
    }

    private async Task AutoStartCloudRuntimeAsync()
    {
        var options = ReadCloudOptions();
        if (!options.IsConfigured || !options.TakeOrders) return;
        await EnsureCloudRuntimeAsync().ConfigureAwait(true);
    }

    /// <summary>按配置建立（或复用）并启动云运行时；手动打开云端任务窗时也会调用。</summary>
    internal async Task EnsureCloudRuntimeAsync()
    {
        await _cloudRuntimeGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_ownedCloudRuntime is not null)
            {
                if (!_ownedCloudRuntime.IsRunning) _ownedCloudRuntime.Start();
                return;
            }

            var document = PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json"));
            var options = CloudClientOptions.FromConfig(document.Root, SprintDataDirectory);
            if (!options.IsConfigured) return;
            var runtime = new CloudDesktopRuntime(options, SprintDataDirectory, onTokenIssued: PersistCloudDeviceTokenAsync);
            runtime.Http.MdEnginesReport = () => Hn.Documents.External.MarkdownEngineCatalog.AvailableCsv();
            runtime.TaskReceived += OnCloudRuntimeTaskReceived;
            runtime.TakeOrdersMessage += (_, message) => DispatchLog("☁ " + message);
            _ownedCloudRuntime = runtime;
            _cloudRuntime = runtime;
            runtime.Start();
            DispatchLog($"☁ 云端运行时已启动（{options.ApiUrl}，设备 {options.ClientId}，协议 {options.RealtimeProtocol}，接单={options.TakeOrders}）");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            DispatchLog("云端运行时未就绪：" + exception.Message);
        }
        finally
        {
            _cloudRuntimeGate.Release();
        }
    }

    private PrintSafetyGate ReadCloudAutoPrintGate()
    {
        var printer = "";
        try
        {
            printer = (PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json")).GetString("printer_name") ?? "").Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            DispatchLog("自动打印：读取打印队列失败，按安全默认 RecordOnly 处理：" + exception.Message);
        }

        if (printer.Length == 0
            || printer.Equals("record-only", StringComparison.OrdinalIgnoreCase)
            || printer.Equals("recordonly", StringComparison.OrdinalIgnoreCase)
            || printer.Equals("record", StringComparison.OrdinalIgnoreCase))
        {
            return new PrintSafetyGate(PrintExecutionBackend.RecordOnly, false, "");
        }

        // auto_print=true 是顾客明确要求的无障碍自动打印（对齐 Python：不再等操作员点“开始”）。
        return new PrintSafetyGate(PrintExecutionBackend.WinGdi, PhysicalPrintConfirmed: true, PrinterName: printer);
    }

    private void OnCloudRuntimeTaskReceived(object? sender, CloudPrintTask task)
    {
        if (!task.AutoPrint) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!string.Equals(task.ScheduleMode, "now", StringComparison.OrdinalIgnoreCase) && task.ScheduleMode.Length > 0)
        {
            DispatchLog($"☁ 云端任务 #{task.TaskId} 为预约单（{task.ScheduleMode}），暂不自动打印。");
            return;
        }
        if (task.ScheduledTs > now + 5)
        {
            DispatchLog($"☁ 云端任务 #{task.TaskId} 预约时间未到，暂不自动打印。");
            return;
        }

        if (!_cloudAutoSeen.Add(task.TaskId)) return;
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _cloudAutoQueue.Add(task);
                _ = PumpCloudAutoPrintAsync();
            }));
        }
        catch (InvalidOperationException)
        {
            // 窗口正在关闭/Dispatcher 已关闭：不进入自动打印。
        }
    }

    private async Task PumpCloudAutoPrintAsync()
    {
        if (_cloudAutoPumping) return;
        _cloudAutoPumping = true;
        try
        {
            while (_cloudAutoQueue.Count > 0)
            {
                // 同一订单的其它文件往往在同一轮 HTTP 拉单里随后到达；等一个短窗口再一次建任务。
                if (CloudAutoPrintDebounce > TimeSpan.Zero)
                {
                    await Task.Delay(CloudAutoPrintDebounce).ConfigureAwait(true);
                }

                var orderId = _cloudAutoQueue[0].OrderId ?? 0;
                var batch = _cloudAutoQueue
                    .Where(t => (t.OrderId ?? 0) == orderId)
                    .ToList();
                _cloudAutoQueue.RemoveAll(t => (t.OrderId ?? 0) == orderId);
                if (batch.Count == 0) continue;

                await ProcessCloudAutoPrintBatchAsync(batch).ConfigureAwait(true);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DispatchLog("⚡ 自动打印队列异常：" + exception.Message);
        }
        finally
        {
            _cloudAutoPumping = false;
            if (_cloudAutoQueue.Count > 0)
            {
                _ = Dispatcher.BeginInvoke(new Action(() => _ = PumpCloudAutoPrintAsync()));
            }
        }
    }

    private async Task ProcessCloudAutoPrintBatchAsync(List<CloudPrintTask> tasks)
    {
        var runtime = _ownedCloudRuntime;
        if (runtime is null || tasks.Count == 0) return;

        var downloaded = new List<(CloudPrintTask Task, string LocalPath)>();
        foreach (var task in tasks)
        {
            DispatchLog($"⚡ 自动打印：云端任务 #{task.TaskId}（{task.FileName}）开始下载");
            var download = await runtime.DownloadTaskAsync(task.TaskId).ConfigureAwait(true);
            if (!download.Success || string.IsNullOrWhiteSpace(download.LocalPath))
            {
                var error = "下载失败: " + (download.Error ?? "未知错误");
                DispatchLog($"⚡ 自动打印：任务 #{task.TaskId} {error}");
                await runtime.FailTaskAsync(task.TaskId, error).ConfigureAwait(true);
                continue;
            }

            downloaded.Add((task, download.LocalPath!));
        }

        if (downloaded.Count == 0) return;
        var orderId = tasks[0].OrderId;
        if (orderId is > 0)
        {
            var outcome = await runtime.Http.PostAcceptOrderAsync(orderId.Value).ConfigureAwait(true);
            if (outcome == CloudStatusSendOutcome.Rejected)
            {
                DispatchLog($"⚡ 自动打印：订单 #{orderId} 被后端拒绝接受（可能已取消），跳过打印。");
                return;
            }

            if (outcome != CloudStatusSendOutcome.Delivered)
            {
                DispatchLog($"⚡ 自动打印：订单 #{orderId} accept_order 未送达（{outcome}），继续按任务尝试打印。");
            }
        }

        await _printOperationGate.WaitAsync().ConfigureAwait(true);
        try
        {
            var gate = ReadCloudAutoPrintGate();
            var jobs = new List<PrintSprintJob>();
            var index = 0;
            foreach (var item in downloaded)
            {
                index++;
                var row = new FileRow(item.LocalPath);
                var job = await BuildPrintJobAsync(
                    row, item.Task, gate, MapCloudDuplex(item.Task.Duplex), index, CancellationToken.None).ConfigureAwait(true);
                if (job is null)
                {
                    var error = "自动打印：无法构造打印任务（文件类型/页数未就绪）";
                    DispatchLog($"⚡ {error}：任务 #{item.Task.TaskId}");
                    await runtime.FailTaskAsync(item.Task.TaskId, error).ConfigureAwait(true);
                    continue;
                }

                jobs.Add(job);
            }

            if (jobs.Count == 0) return;
            DispatchLog($"⚡ 自动打印：订单 {downloaded[0].Task.OrderNumber} 共 {jobs.Count} 个文件，backend={(gate.IsPhysical ? "win-gdi" : "record-only")}");
            var snapshot = await RunPrintJobsAsync(jobs, gate, CancellationToken.None, interactive: false).ConfigureAwait(true);
            DispatchLog($"⚡ 自动打印：订单 {downloaded[0].Task.OrderNumber} phase={snapshot.Phase} pages={snapshot.PagesSent}"
                + (snapshot.Error is null ? "" : " error=" + snapshot.Error));
        }
        finally
        {
            _printOperationGate.Release();
        }
    }
}
