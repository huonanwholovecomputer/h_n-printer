using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Core.Printing;
using Hn.Desktop.Batch;
using Hn.Desktop.Cloud;
using Hn.Desktop.Preferences;
using Hn.Desktop.Settings;
using Hn.Desktop.ViewModels;
using Hn.LocalServer;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop;

/// <summary>
/// 主窗口云端连接、任务接收、暂停接单、定价/能力同步闭环（对齐 Python cloud_sync_mixin.py）：
///   · 启动时只要 cloud_enabled 且配置完整即自动连接（不以 cloud_take_orders 为前提）；
///   · 文件菜单「云端…」打开设置窗第 1 页（云端连接）；托盘「设置」打开设置窗默认页；状态栏「连接云端 / 断开云端」直接切换连接状态，绝不误弹任务窗；
///   · 收到手动云单（auto_print=false）且未处于暂停态 → 后台自动下载 → 非模态弹出/刷新 CloudTasksWindow；
///   · 接单「添加到新标签页」调 POST /api/accept_order → 新建独立标签页并完整写入订单/文件元数据；打回走 POST /api/reject_order；
///   · 暂停接单每 5 秒评估规则并通过 device_mode_state + /api/printer/mode 同步；
///   · 连接成功同步定价（刷新主窗单价）与打印队列双面能力（硬规矩 20：仅 source=manual 回填本地档案）。
/// </summary>
public partial class MainWindow
{
    private readonly SemaphoreSlim _cloudRuntimeGate = new(1, 1);
    private readonly List<CloudPrintTask> _cloudAutoQueue = new();
    private readonly HashSet<int> _cloudAutoSeen = new();
    private readonly HashSet<int> _cloudManualDownloading = new();
    private bool _cloudAutoPumping;
    private CloudTasksWindow? _cloudTasksWindow;
    private DispatcherTimer? _pauseTickTimer;
    private bool? _lastReportedPaused;
    private int _localOrderSubmittedSuppress;

    /// <summary>同订单多文件等待窗口（对齐 Python AUTO_PRINT_DEBOUNCE_MS 的防抖意图）；测试可缩短。</summary>
    internal TimeSpan CloudAutoPrintDebounce { get; set; } = TimeSpan.FromMilliseconds(2000);
    internal CloudDesktopRuntime? CloudRuntimeForTest => _ownedCloudRuntime;
    internal CloudTasksWindow? CloudTasksWindowForTest => _cloudTasksWindow;
    /// <summary>测试注入已构造的运行时（正常流程走 EnsureCloudRuntimeAsync）。</summary>
    internal void SetCloudRuntimeForTest(CloudDesktopRuntime? runtime)
    {
        _ownedCloudRuntime = runtime;
        _cloudRuntime = runtime;
    }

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

    private (bool AcceptOrders, bool ConvertWorker, string PauseSource, string PauseReason, string PauseUntil) ComputeCurrentDeviceMode()
    {
        var options = ReadCloudOptions();
        var pauseState = OrderSchedule.Evaluate(ReadCloudOrderSchedule(), DateTime.Now);
        var acceptOrders = options.TakeOrders && !pauseState.Paused;
        return (
            AcceptOrders: acceptOrders,
            ConvertWorker: options.ConvertWorker,
            PauseSource: pauseState.Paused ? pauseState.Source : "",
            PauseReason: pauseState.Paused ? pauseState.Reason : "",
            PauseUntil: pauseState.Paused ? pauseState.UntilIso : "");
    }

    private void EnsurePauseTickTimer()
    {
        if (_pauseTickTimer is not null) return;
        _pauseTickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _pauseTickTimer.Tick += async (_, _) => await OnPauseScheduleTickAsync().ConfigureAwait(true);
        _pauseTickTimer.Start();
    }

    private void StopPauseTickTimer()
    {
        if (_pauseTickTimer is null) return;
        _pauseTickTimer.Stop();
        _pauseTickTimer = null;
    }

    /// <summary>无头/测试覆盖自动打印闸门（生产默认 null，未配置真机时拒绝静默降级为 RecordOnly 假报成功）。</summary>
    internal Func<PrintSafetyGate?>? CloudAutoPrintGateOverride { get; set; }

    private readonly Dictionary<int, CloudPrintTask> _scheduledTasks = new();
    private bool _scheduledLoaded;

    private string ScheduledOrdersPath => Path.Combine(SprintDataDirectory, "scheduled_orders.json");

    private void LoadScheduledTasksIfNeeded()
    {
        if (_scheduledLoaded) return;
        _scheduledLoaded = true;
        try
        {
            if (!File.Exists(ScheduledOrdersPath)) return;
            var root = JsonNode.Parse(File.ReadAllText(ScheduledOrdersPath)) as JsonArray;
            if (root is null) return;
            foreach (var node in root)
            {
                if (node is JsonObject obj && CloudPrintTaskParser.TryParse(obj, out var task) && task is not null)
                {
                    _scheduledTasks[task.TaskId] = task;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException)
        {
        }
    }

    private void SaveScheduledTasks()
    {
        try
        {
            var arr = new JsonArray();
            foreach (var task in _scheduledTasks.Values)
            {
                if (task.Raw is not null) arr.Add(task.Raw.DeepClone());
            }

            Directory.CreateDirectory(SprintDataDirectory);
            var tmp = ScheduledOrdersPath + ".tmp";
            File.WriteAllText(tmp, arr.ToJsonString(), new System.Text.UTF8Encoding(false));
            File.Move(tmp, ScheduledOrdersPath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    internal async Task CheckDueScheduledTasksAsync()
    {
        LoadScheduledTasksIfNeeded();
        if (_scheduledTasks.Count == 0) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var due = _scheduledTasks.Values.Where(t => t.ScheduledTs <= now + 2).ToList();
        if (due.Count == 0) return;
        var changed = false;
        foreach (var task in due)
        {
            _scheduledTasks.Remove(task.TaskId);
            changed = true;
            DispatchLog($"预约单到期：任务 #{task.TaskId}（订单 {task.OrderNumber}，预约时间 {task.ScheduledAt}），开始进入处理流程。");
            if (task.AutoPrint)
            {
                if (_cloudAutoSeen.Add(task.TaskId))
                {
                    _cloudAutoQueue.Add(task);
                    _ = PumpCloudAutoPrintAsync();
                }
            }
            else if (_cloudManualDownloading.Add(task.TaskId))
            {
                _ = HandleIncomingManualCloudTaskAsync(task);
            }
        }

        if (changed) SaveScheduledTasks();
        await Task.CompletedTask;
    }

    private async Task OnPauseScheduleTickAsync()
    {
        try
        {
            var paused = IsOrderTakingPaused();
            if (_lastReportedPaused != paused)
            {
                _lastReportedPaused = paused;
                await SyncCloudModeAsync(report: true).ConfigureAwait(true);
            }
            else
            {
                UpdateCloudBadge();
            }

            await CheckDueScheduledTasksAsync().ConfigureAwait(true);
        }
        catch (Exception)
        {
        }
    }

    private async Task AutoStartCloudRuntimeAsync()
    {
        EnsurePauseTickTimer();
        var options = ReadCloudOptions();
        UpdateCloudBadge();
        // 对齐 Python cloud_sync_mixin.py:143-146：只要 cloud_enabled 且配置有效即自动连接（即使不接单也要同步定价/结算/转换/字体）。
        if (!options.IsConfigured) return;
        await EnsureCloudRuntimeAsync().ConfigureAwait(true);
    }

    /// <summary>按配置建立（或复用）并启动云运行时。</summary>
    internal async Task EnsureCloudRuntimeAsync()
    {
        await _cloudRuntimeGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (_ownedCloudRuntime is not null)
            {
                if (!_ownedCloudRuntime.IsRunning) _ownedCloudRuntime.Start();
                UpdateCloudBadge();
                return;
            }

            var document = PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json"));
            var options = CloudClientOptions.FromConfig(document.Root, SprintDataDirectory);
            if (!options.IsConfigured)
            {
                UpdateCloudBadge();
                return;
            }

            var runtime = new CloudDesktopRuntime(options, SprintDataDirectory, onTokenIssued: PersistCloudDeviceTokenAsync);
            runtime.Http.MdEnginesReport = () => Hn.Documents.External.MarkdownEngineCatalog.AvailableCsv();
            runtime.DeviceModeProvider = ComputeCurrentDeviceMode;
            runtime.OnOfflineOrdersFlushAsync = FlushOfflineLocalOrdersAsync;
            runtime.LocalOrderSubmitted += OnLocalOrderSubmitted;
            runtime.StorageRetentionChanged += OnStorageRetentionChanged;
            runtime.ClearLocalCacheRequested += OnClearLocalCacheRequested;
            runtime.TaskReceived += OnCloudRuntimeTaskReceived;
            runtime.TakeOrdersMessage += (_, message) => DispatchLog(message);
            runtime.ConnectionStateChanged += OnCloudRuntimeConnectionStateChanged;
            runtime.ConnectionLost += (_, err) => Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateCloudBadge();
                PushLog("云端连接中断：" + err.Message);
            }));
            runtime.ReconnectScheduled += (_, decision) => Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateCloudBadge();
                if (decision.ShouldStop)
                {
                    PushLog("云端认证多次失败，已停止自动重连；请在 文件 → 云端… 检查令牌。");
                }
            }));
            runtime.PricingUpdated += (_, pricing) => Dispatcher.BeginInvoke(new Action(() => ApplyCloudPricingJson(pricing)));
            runtime.PrinterStateReceived += (_, state) => Dispatcher.BeginInvoke(new Action(() => HandlePrinterStateFromCloud(state)));
            runtime.OrderCanceled += (_, cancelObj) => Dispatcher.BeginInvoke(new Action(() =>
            {
                var label = cancelObj["order_number"]?.ToString() ?? cancelObj["order_id"]?.ToString() ?? "";
                PushLog($"云端通知：订单 {label} 已取消。");
                _cloudTasksWindow?.RefreshFromRuntime($"订单 {label} 已取消，已从列表移出。");
            }));

            _ownedCloudRuntime = runtime;
            _cloudRuntime = runtime;
            runtime.Start();
            _lastReportedPaused = IsOrderTakingPaused();
            UpdateCloudBadge();
            DispatchLog($"云端运行时已启动（{options.ApiUrl}，设备 {options.ClientId}，协议 {options.RealtimeProtocol}，接单={options.TakeOrders}）");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            DispatchLog("云端运行时未就绪：" + exception.Message);
            UpdateCloudBadge();
        }
        finally
        {
            _cloudRuntimeGate.Release();
        }
    }

    /// <summary>断开并释放当前云端运行时（会向后端 release 接单权）。</summary>
    internal async Task DisconnectCloudRuntimeAsync()
    {
        await _cloudRuntimeGate.WaitAsync().ConfigureAwait(true);
        CloudDesktopRuntime? old;
        try
        {
            old = _ownedCloudRuntime;
            _ownedCloudRuntime = null;
            if (ReferenceEquals(_cloudRuntime, old)) _cloudRuntime = null;
        }
        finally
        {
            _cloudRuntimeGate.Release();
        }

        if (old is not null)
        {
            try
            {
                await old.DisposeAsync().ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                DispatchLog("断开云端异常：" + exception.Message);
            }
            DispatchLog("云端已断开连接。");
        }

        UpdateCloudBadge();
    }

    /// <summary>状态栏「连接云端 / 断开云端」切换（对齐 Python _toggle_cloud_connection：绝不误弹任务窗）。</summary>
    internal async Task ToggleCloudConnectionAsync()
    {
        var options = ReadCloudOptions();
        if (!options.IsConfigured)
        {
            OpenSettingsDialog(initialPage: 1);
            return;
        }

        if (_ownedCloudRuntime is { IsRunning: true })
        {
            await DisconnectCloudRuntimeAsync().ConfigureAwait(true);
            StatusBlock.Text = "已断开云端连接。";
        }
        else
        {
            await DisconnectCloudRuntimeAsync().ConfigureAwait(true);
            await EnsureCloudRuntimeAsync().ConfigureAwait(true);
            StatusBlock.Text = _ownedCloudRuntime is { IsRunning: true }
                ? "正在连接云端…"
                : "云端连接启动失败，请查看日志或检查云端设置。";
        }
    }

    /// <summary>设置页/暂停页保存后即时应用到运行态（对齐 Python _apply_cloud_settings）。</summary>
    internal async Task ApplySettingsChangesAsync(IReadOnlyList<string> writtenKeys)
    {
        var keys = writtenKeys ?? Array.Empty<string>();
        var cloudTouched = keys.Any(k => k.StartsWith("cloud_", StringComparison.Ordinal));
        var profilesTouched = keys.Any(k => k.StartsWith("profiles:", StringComparison.Ordinal) || k == "printer_profiles");

        LoadPricesFromConfig();
        RefreshTotals();
        UpdatePrinterDependentUi();

        if (cloudTouched)
        {
            var options = ReadCloudOptions();
            await DisconnectCloudRuntimeAsync().ConfigureAwait(true);
            if (options.IsConfigured)
            {
                await EnsureCloudRuntimeAsync().ConfigureAwait(true);
            }
            else
            {
                UpdateCloudBadge();
            }
        }

        if (profilesTouched)
        {
            await SyncLocalCapabilitiesToCloudAsync().ConfigureAwait(true);
        }

        UpdateCloudBadge();
    }

    /// <summary>同步当前暂停/接单模式到云端与界面（暂停窗保存、托盘切换、5s 定时评估共用）。</summary>
    internal async Task SyncCloudModeAsync(bool report)
    {
        UpdateCloudBadge();
        var runtime = _ownedCloudRuntime;
        if (!report || runtime is null || !runtime.IsRunning) return;
        try
        {
            await runtime.ReportDeviceModeAsync().ConfigureAwait(true);
            await runtime.EnsureTakeOrdersAsync().ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DispatchLog("同步接单模式失败：" + exception.Message);
        }
        UpdateCloudBadge();
    }

    internal async void ApplyTrayPauseAction(string action)
    {
        if (action == "schedule")
        {
            OnPauseScheduleClick(this, new RoutedEventArgs());
            return;
        }

        try
        {
            var cfg = ReadCloudOrderSchedule();
            JsonObject updated = action switch
            {
                "manual" => OrderSchedule.SetManualPause(cfg, minutes: null, reason: "托盘手动暂停"),
                "30m" => OrderSchedule.SetManualPause(cfg, minutes: 30, reason: "托盘暂停 30 分钟"),
                "60m" => OrderSchedule.SetManualPause(cfg, minutes: 60, reason: "托盘暂停 1 小时"),
                "resume" => OrderSchedule.SetManualResume(cfg),
                _ => cfg,
            };
            SaveCloudOrderSchedule(updated);
            _lastReportedPaused = IsOrderTakingPaused();
            await SyncCloudModeAsync(report: true).ConfigureAwait(true);
            var desc = CloudOrderScheduleDescription();
            PushLog("接单模式已更新：" + desc);
            _tray?.ShowBalloon("接单模式", desc);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            PushLog("切换暂停接单失败：" + exception.Message);
        }
    }

    private void OnCloudRuntimeConnectionStateChanged(object? sender, RealtimeChannelStateChanged e)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateCloudBadge();
            if (e.State == RealtimeChannelState.Connected)
            {
                StatusBlock.Text = "云端已连接。";
                PushLog("云端已连接。");
                _ = SyncLocalCapabilitiesToCloudAsync();
                _ = RefreshCloudMembersAsync();
                _ = FlushOfflineLocalOrdersAsync();
            }
        }));
    }

    // ---------------- 硬规矩 20：打印机双面能力双向同步 ----------------

    internal async Task SyncLocalCapabilitiesToCloudAsync()
    {
        var runtime = _ownedCloudRuntime;
        if (runtime is null || runtime.Session.State != RealtimeChannelState.Connected) return;
        try
        {
            var profilesPath = PrinterProfileStore.ProfilesPathFor(Path.Combine(SprintDataDirectory, "print_config.json"));
            var read = PrinterProfileStore.ReadFile(profilesPath);
            if (!read.Healthy || read.Profiles.Count == 0) return;

            var list = new JsonArray();
            foreach (var (queueName, profile) in read.Profiles)
            {
                if (!profile.AutoDuplex.HasValue) continue;
                var source = string.IsNullOrWhiteSpace(profile.CapabilitySource) ? "probe" : profile.CapabilitySource;
                var item = new JsonObject
                {
                    ["printer_name"] = queueName,
                    ["auto_duplex"] = profile.AutoDuplex.Value,
                    ["source"] = source,
                };
                if (!string.IsNullOrWhiteSpace(profile.VerifiedBy)) item["by"] = profile.VerifiedBy;
                if (!string.IsNullOrWhiteSpace(profile.VerifiedAt)) item["verified_at"] = profile.VerifiedAt;
                list.Add(item);
            }

            if (list.Count == 0) return;
            await runtime.ReportCapabilitiesAsync(new JsonObject { ["capabilities"] = list }).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DispatchLog("双面能力上报跳过：" + exception.Message);
        }
    }

    /// <summary>
    /// 云端 printer_state.owner_name 是本机所属人的权威来源（授权页绑定/换绑后后端下发）：
    /// 缓存并落盘 cloud_owner_name；仍是默认归属的可编辑标签页跟随更新（用户手动选过成员的不覆盖）。
    /// </summary>
    private void HandleCloudDeviceOwnerFromState(JsonObject state)
    {
        var owner = state["owner_name"] is JsonValue ownerValue && ownerValue.TryGetValue<string>(out var rawOwner)
            ? rawOwner.Trim()
            : "";
        if (owner.Length == 0) return;
        var changed = !string.Equals(owner, _cloudStateOwnerName, StringComparison.Ordinal);
        _cloudStateOwnerName = owner;
        try
        {
            var configPath = Path.Combine(SprintDataDirectory, "print_config.json");
            var document = PrintConfigStore.Read(configPath);
            if (!string.Equals((document.GetString("cloud_owner_name") ?? "").Trim(), owner, StringComparison.Ordinal))
            {
                document.Root["cloud_owner_name"] = JsonValue.Create(owner);
                PrintConfigStore.Save(configPath, document);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
        }

        if (!changed) return;
        foreach (var tab in _tabs)
        {
            if (tab.IsFrozen || IsTabFromCloud(tab)) continue;
            if (tab.OwnerAutoAssigned || string.IsNullOrWhiteSpace(tab.OwnerName))
            {
                tab.OwnerName = owner;
                tab.OwnerAutoAssigned = true;
            }
        }

        ApplyCloudMembers(_cloudMembers.ToList(), saveToConfig: false, preferredOwner: owner);
    }

    /// <summary>硬规矩 20：云端 printer_state 下发能力字典时，只把 source="manual" 的结论写回本地档案（且不覆盖本地更新的章）。</summary>
    internal void HandlePrinterStateFromCloud(JsonObject state)
    {
        try
        {
            HandleCloudDeviceOwnerFromState(state);
            if (state["capabilities"] is not JsonObject caps || caps.Count == 0) return;
            var profilesPath = PrinterProfileStore.ProfilesPathFor(Path.Combine(SprintDataDirectory, "print_config.json"));
            var read = PrinterProfileStore.ReadFile(profilesPath);
            if (!read.Healthy) return;

            var changed = false;
            foreach (var kv in caps)
            {
                if (kv.Value is not JsonObject entry) continue;
                var source = entry["source"]?.ToString()?.Trim().ToLowerInvariant() ?? "";
                if (source != "manual") continue; // 探测值绝不回流

                bool? autoDuplex = null;
                if (entry["auto_duplex"] is JsonValue av)
                {
                    if (av.TryGetValue<bool>(out var b)) autoDuplex = b;
                    else if (av.TryGetValue<int>(out var i)) autoDuplex = i != 0;
                }
                if (!autoDuplex.HasValue) continue;

                var queueName = entry["printer_name"]?.ToString()?.Trim();
                if (string.IsNullOrWhiteSpace(queueName)) queueName = kv.Key;
                var remoteAt = entry["verified_at"]?.ToString()?.Trim() ?? "";
                var remoteBy = entry["by"]?.ToString()?.Trim() ?? "";

                if (!read.Profiles.TryGetValue(queueName, out var existing))
                {
                    existing = new PrinterProfile();
                    read.Profiles[queueName] = existing;
                }

                // 本机有更新的 manual 章不被云端旧章翻案
                if (string.Equals(existing.CapabilitySource, "manual", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(existing.VerifiedAt)
                    && !string.IsNullOrWhiteSpace(remoteAt)
                    && string.CompareOrdinal(existing.VerifiedAt, remoteAt) > 0)
                {
                    continue;
                }

                if (existing.AutoDuplex == autoDuplex.Value
                    && string.Equals(existing.CapabilitySource, "manual", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                existing.AutoDuplex = autoDuplex.Value;
                existing.ManualDuplex = !autoDuplex.Value;
                existing.CapabilitySource = "manual";
                if (remoteAt.Length > 0) existing.VerifiedAt = remoteAt;
                if (remoteBy.Length > 0) existing.VerifiedBy = remoteBy;
                changed = true;
            }

            if (changed)
            {
                PrinterProfileStore.WriteFileWithBackup(profilesPath, read.Profiles, read.TopLevelExtra);
                UpdatePrinterDependentUi();
                PushLog("已从云端回填人工确认的打印机双面能力档案。");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            PushLog("云端能力回填失败：" + exception.Message);
        }
    }

    // ---------------- 非模态云端任务窗 + 手动接单建独立标签页 ----------------

    /// <summary>非模态展示/激活云端任务列表窗（收到新云单时自动弹出；绝不阻塞主窗）。</summary>
    internal void ShowCloudTasksWindowNonModal(string? statusMessage = null)
    {
        if (IsHeadlessInvocation()) return;
        if (_cloudTasksWindow is { IsLoaded: true })
        {
            _cloudTasksWindow.RefreshFromRuntime(statusMessage);
            if (!_cloudTasksWindow.IsVisible) _cloudTasksWindow.Show();
            _cloudTasksWindow.Activate();
            return;
        }

        var options = ReadCloudOptions();
        var window = new CloudTasksWindow(
            options,
            SprintDataDirectory,
            _ownedCloudRuntime,
            autoStart: false,
            disposeRuntimeOnClose: false,
            acceptOrderHandler: AcceptCloudOrderToNewTabAsync)
        {
            Owner = IsVisible ? this : null,
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_cloudTasksWindow, window)) _cloudTasksWindow = null;
        };
        _cloudTasksWindow = window;
        window.Show();
        if (!string.IsNullOrWhiteSpace(statusMessage))
        {
            window.RefreshFromRuntime(statusMessage);
        }
    }

    /// <summary>接单：先调 POST /api/accept_order（409 取消则拦住），再建独立标签页并完整回填订单/文件元数据。</summary>
    internal async Task<(bool Ok, string? Error)> AcceptCloudOrderToNewTabAsync(
        CloudOrderRow order,
        IReadOnlyList<DownloadedCloudTask> downloaded)
    {
        if (downloaded.Count == 0) return (false, "订单没有已下载的文件");
        var runtime = _ownedCloudRuntime;
        if (runtime is not null && order.OrderId is > 0)
        {
            var outcome = await runtime.Http.PostAcceptOrderAsync(order.OrderId.Value).ConfigureAwait(true);
            if (outcome == CloudStatusSendOutcome.Rejected)
            {
                return (false, "该订单已被云端取消或不再可接单，已跳过");
            }
            if (outcome != CloudStatusSendOutcome.Delivered)
            {
                // 离线/网络抖动：写入 outbox 稍后补报，仍允许操作员把已下载文件入列
                runtime.Outbox.Enqueue(order.OrderId.Value, "accepted", order.FirstTaskId, new JsonObject { ["order_id"] = order.OrderId.Value });
            }
        }

        var firstTask = downloaded[0].Task;
        // 若当前活动标签页完全空白且未冻结、未分配单号，直接复用；否则为本云端订单新建独立标签页。
        MainTab targetTab;
        if (_activeTab is { IsFrozen: false } && _activeTab.Files.Count == 0 && string.IsNullOrWhiteSpace(_activeTab.OrderNumber))
        {
            targetTab = _activeTab;
        }
        else
        {
            targetTab = CreateAndActivateTab();
        }

        targetTab.OrderNumber = firstTask.OrderNumber ?? "";
        targetTab.DeliveryEnabled = firstTask.DeliveryEnabled;
        if (!string.IsNullOrWhiteSpace(firstTask.DeliveryLocation))
        {
            targetTab.DeliveryLocation = firstTask.DeliveryLocation;
        }
        targetTab.Urgency = string.IsNullOrWhiteSpace(firstTask.Urgency) ? "低" : firstTask.Urgency;
        targetTab.CoverPageEnabled = firstTask.CoverPage;
        targetTab.Remark = firstTask.Remark ?? "";
        var member = !string.IsNullOrWhiteSpace(firstTask.BoundOwnerName) ? firstTask.BoundOwnerName : firstTask.OwnerName;
        if (!string.IsNullOrWhiteSpace(member)) targetTab.OwnerName = member;
        targetTab.IsAdminPrint = firstTask.IsAdminPrint;

        foreach (var item in downloaded)
        {
            var before = Files.Count;
            var t = item.Task;
            await AddPathsAsync(new[] { item.LocalPath }, row =>
            {
                // 转换前先落云端版式/引擎选项，确保云订单预览按云端版式转换。
                row.AgentImageOrientation = string.IsNullOrWhiteSpace(t.ImageOrientation) ? "auto" : t.ImageOrientation;
                row.AgentMdEngine = t.MdEngine ?? "";
                row.AgentPptOptionsJson = string.IsNullOrWhiteSpace(t.PptOptionsJson) ? "{}" : t.PptOptionsJson;
            }).ConfigureAwait(true);
            var row = Files.Skip(before).FirstOrDefault();
            if (row is null) continue;
            row.CopiesText = Math.Max(1, t.Copies).ToString(CultureInfo.InvariantCulture);
            row.AgentDuplex = string.Equals(t.Duplex, "off", StringComparison.OrdinalIgnoreCase) ? "off" : "on";
            row.PageRange = t.PageRange ?? "";
            row.SimplexPages = t.SimplexPages ?? "";
            row.PagesPerSheet = row.NupApplies ? NupLayout.NormalizePagesPerSheet(t.PagesPerSheet) : 1;
            row.Collate = t.Collate;
            row.ColorMode = ColorModes.Normalize(t.ColorMode);
            row.BlankTailExclude = t.BlankTailExclude;
            row.AgentImageOrientation = string.IsNullOrWhiteSpace(t.ImageOrientation) ? "auto" : t.ImageOrientation;
            row.AgentMdEngine = t.MdEngine ?? "";
            row.AgentPptOptionsJson = string.IsNullOrWhiteSpace(t.PptOptionsJson) ? "{}" : t.PptOptionsJson;
            if (row.IsPresentation) InitializePptRowState(row);
            _rowCloudTasks[row] = t;
        }

        ActivateTab(targetTab);
        RefreshTotals();
        PushLog($"云端订单 {order.DisplayOrder}（{downloaded.Count} 个文件）：已接单并添加到新标签页，等待操作员点击打印。");
        return (true, null);
    }

    /// <summary>从云端收支配置（GET /api/finance/config → data.config.members）同步全部成员并刷新归属下拉。</summary>
    internal async Task RefreshCloudMembersAsync()
    {
        var runtime = _ownedCloudRuntime;
        if (runtime is null || runtime.Session.State != RealtimeChannelState.Connected)
        {
            // 本地模式/云端尚未连上：按 Python 口径改读本地 print_data.json 的收支成员。
            RefreshLocalMembersFromDataFile();
            return;
        }

        if (_membersRefreshInFlight) return;
        _membersRefreshInFlight = true;
        try
        {
            var members = await runtime.FetchMembersAsync().ConfigureAwait(true);
            if (members is not null)
            {
                ApplyCloudMembers(members, saveToConfig: true, preferredOwner: GetDeviceOwnerName());
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DispatchLog("云端成员列表同步失败：" + exception.Message);
        }
        finally
        {
            _membersRefreshInFlight = false;
        }
    }

    /// <summary>重放 SQLite offline_orders.db 中的全部本地未同步订单（POST /api/local_orders）。</summary>
    internal async Task<int> FlushOfflineLocalOrdersAsync(CancellationToken cancellationToken = default)
    {
        var runtime = _ownedCloudRuntime;
        if (runtime is null) return 0;
        var thumbs = new LocalThumbStore(SprintDataDirectory);
        var synced = 0;
        try
        {
            var store = OfflineOrderStore.ForDataDirectory(SprintDataDirectory);
            var pending = store.ListPending();
            foreach (var record in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                JsonObject? payload = null;
                try { payload = JsonNode.Parse(record.PayloadJson) as JsonObject; }
                catch (System.Text.Json.JsonException) { }
                if (payload is null)
                {
                    store.MarkAttemptFailed(record.Id, "载荷 JSON 无效");
                    continue;
                }

                var payloadOrderNumber = payload["order_number"] is JsonValue numberValue && numberValue.TryGetValue<string>(out var numberText)
                    ? numberText.Trim()
                    : record.LocalOrderNumber.Trim();
                // 本方法成功后显式补传本机缩略图；暂时抑制运行时事件回调，避免同一单重复上传。
                Interlocked.Increment(ref _localOrderSubmittedSuppress);
                CloudLocalOrderResult result;
                try
                {
                    result = await runtime.SubmitLocalOrderAsync(payload, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _localOrderSubmittedSuppress);
                }
                if (result.Success)
                {
                    var targetOrderNumber = !string.IsNullOrWhiteSpace(result.OrderNumber) ? result.OrderNumber.Trim() : payloadOrderNumber;
                    if (payloadOrderNumber.Length > 0 && targetOrderNumber.Length > 0
                        && !string.Equals(payloadOrderNumber, targetOrderNumber, StringComparison.Ordinal))
                    {
                        thumbs.RenameOrder(payloadOrderNumber, targetOrderNumber);
                    }
                    store.MarkSynced(record.Id, targetOrderNumber);
                    synced++;
                    DispatchLog($"离线补报成功：{record.LocalOrderNumber}" + (result.OrderNumber.Length > 0 ? $" → {result.OrderNumber}" : ""));
                    if (targetOrderNumber.Length > 0)
                    {
                        try
                        {
                            var uploaded = await LocalOrderThumbUploader.UploadOrderThumbsAsync(
                                thumbs, targetOrderNumber, payload, runtime, DispatchLog, cancellationToken).ConfigureAwait(false);
                            if (uploaded > 0) DispatchLog($"离线单缩略图补传：{targetOrderNumber} 共 {uploaded} 页");
                        }
                        catch (Exception uploadException) when (uploadException is not OutOfMemoryException and not OperationCanceledException)
                        {
                            DispatchLog("离线单缩略图补传异常：" + uploadException.Message);
                        }
                    }
                }
                else
                {
                    store.MarkAttemptFailed(record.Id, result.Message);
                    DispatchLog($"离线补报稍后重试：{record.LocalOrderNumber}（{result.Message}）");
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not OperationCanceledException)
        {
            DispatchLog("离线本地单补报异常：" + exception.Message);
        }

        if (synced > 0)
        {
            try { _ = Dispatcher.BeginInvoke(new Action(UpdateCloudBadge)); }
            catch (InvalidOperationException) { }
        }

        return synced;
    }

    /// <summary>本地单上报成功后补传本机 LocalThumbStore 中该单缩略图（在线收尾路径；离线补报在 Flush 内显式等待）。</summary>
    private void OnLocalOrderSubmitted(object? sender, CloudLocalOrderSubmitted submitted)
    {
        if (Volatile.Read(ref _localOrderSubmittedSuppress) != 0) return;
        var orderNumber = (submitted.OrderNumber ?? "").Trim();
        if (orderNumber.Length == 0) return;
        var runtime = sender as CloudDesktopRuntime ?? _ownedCloudRuntime;
        if (runtime is null) return;
        var payload = submitted.Payload;
        _ = Task.Run(async () =>
        {
            try
            {
                var thumbs = new LocalThumbStore(SprintDataDirectory);
                var payloadOrderNumber = payload["order_number"] is JsonValue nv && nv.TryGetValue<string>(out var numberText)
                    ? numberText.Trim()
                    : "";
                if (payloadOrderNumber.Length > 0 && !string.Equals(payloadOrderNumber, orderNumber, StringComparison.Ordinal))
                {
                    thumbs.RenameOrder(payloadOrderNumber, orderNumber);
                }
                await LocalOrderThumbUploader.UploadOrderThumbsAsync(thumbs, orderNumber, payload, runtime, DispatchLog).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                DispatchLog("本地单缩略图补传异常：" + exception.Message);
            }
        });
    }

    private void OnStorageRetentionChanged(object? sender, int hours)
    {
        try
        {
            DesktopLog.StoreThumbRetentionHours(SprintDataDirectory, hours);
            var removed = LocalThumbStore.PruneExpired(SprintDataDirectory, hours);
            DispatchLog(removed > 0
                ? $"缓存保留期已同步为 {hours}h：已清理 {removed} 个过期本地单缩略图目录"
                : $"缓存保留期已同步为 {hours}h：没有过期的本地单缩略图");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DispatchLog("同步缓存保留期清理缩略图失败：" + exception.Message);
        }
    }

    internal void OnClearLocalCacheRequested(object? sender, string message)
    {
        try
        {
            var removed = LocalThumbStore.ClearAll(SprintDataDirectory);
            DispatchLog($"收到清空缓存指令（{message}）：已清空本地单缩略图 {removed} 张");
            try
            {
                var pruned = NupCacheCleaner.Prune(SprintDataDirectory);
                DispatchLog($"缓存清理：已清理 N-up 拼版缓存 {pruned.DeletedCount} 个（{pruned.DeletedBytes} 字节），保留 {pruned.KeptCount} 个（{pruned.RemainingBytes} 字节）");
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                DispatchLog("缓存清理：N-up 拼版缓存清理失败：" + exception.Message);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DispatchLog("清空本地单缩略图失败：" + exception.Message);
        }
    }

    internal PrintSafetyGate? ReadCloudAutoPrintGate()
    {
        if (CloudAutoPrintGateOverride is not null) return CloudAutoPrintGateOverride();
        var printer = "";
        try
        {
            printer = (PrintConfigStore.Read(Path.Combine(SprintDataDirectory, "print_config.json")).GetString("printer_name") ?? "").Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            DispatchLog("自动打印：读取打印队列失败：" + exception.Message);
        }

        // 若配置未指定，优先使用顶栏已选打印机或系统默认打印机
        if (printer.Length == 0)
        {
            printer = ResolveActivePrinterName();
        }

        // 显式写 record-only（供测试/无头验证）仍允许返回 RecordOnly；空值绝不静默假打并伪造 print_success！
        if (printer.Equals("record-only", StringComparison.OrdinalIgnoreCase)
            || printer.Equals("recordonly", StringComparison.OrdinalIgnoreCase)
            || printer.Equals("record", StringComparison.OrdinalIgnoreCase))
        {
            return new PrintSafetyGate(PrintExecutionBackend.RecordOnly, false, "");
        }

        if (printer.Length == 0)
        {
            return null;
        }

        return new PrintSafetyGate(PrintExecutionBackend.WinGdi, PhysicalPrintConfirmed: true, PrinterName: printer);
    }

    private void OnCloudRuntimeTaskReceived(object? sender, CloudPrintTask task)
    {
        // 暂停接单闸门（对齐 Python cloud_sync_mixin.py:926-933）：暂停期退回服务端排队
        var pause = OrderSchedule.Evaluate(ReadCloudOrderSchedule(), DateTime.Now);
        if (pause.Paused)
        {
            var rt = _ownedCloudRuntime;
            if (rt is not null)
            {
                _ = Task.Run(async () =>
                {
                    try { await rt.DeferPausedTaskAsync(task, pause.Reason).ConfigureAwait(false); }
                    catch (Exception) { }
                });
            }
            DispatchLog($"暂停接单期间收到任务 #{task.TaskId}，已退回云端排队（原因：{pause.Reason}）。");
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var isScheduled = (!string.Equals(task.ScheduleMode, "now", StringComparison.OrdinalIgnoreCase) && task.ScheduleMode.Length > 0)
            || task.ScheduledTs > now + 5;
        if (isScheduled)
        {
            LoadScheduledTasksIfNeeded();
            if (!_scheduledTasks.ContainsKey(task.TaskId))
            {
                _scheduledTasks[task.TaskId] = task;
                SaveScheduledTasks();
                DispatchLog($"云端任务 #{task.TaskId}（订单 {task.OrderNumber}）为预约单（{task.ScheduleMode} / {task.ScheduledAt}），已预下载并排入预约队列，到点自动处理。");
                var rt = _ownedCloudRuntime;
                if (rt is not null)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await rt.DownloadTaskAsync(task.TaskId).ConfigureAwait(false); }
                        catch (Exception) { }
                    });
                }
            }

            return;
        }

        if (!task.AutoPrint)
        {
            // 手动云端单：后台自动下载完成后非模态自动弹出/刷新「云端任务列表」（对齐 Python）
            if (!_cloudManualDownloading.Add(task.TaskId)) return;
            _ = HandleIncomingManualCloudTaskAsync(task);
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
        }
    }

    private async Task HandleIncomingManualCloudTaskAsync(CloudPrintTask task)
    {
        try
        {
            var runtime = _ownedCloudRuntime;
            if (runtime is null) return;
            DispatchLog($"收到云端任务 #{task.TaskId}（{task.FileName}），后台下载中…");
            var dl = await runtime.DownloadTaskAsync(task.TaskId).ConfigureAwait(false);
            var msg = dl.Success
                ? $"收到云端订单 {task.OrderNumber}（{task.FileName} 已下载，等待确认）。"
                : $"云端任务 #{task.TaskId} 下载失败：{dl.Error}";
            await Dispatcher.InvokeAsync(() => ShowCloudTasksWindowNonModal(msg));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            DispatchLog($"处理云端任务 #{task.TaskId} 异常：" + exception.Message);
        }
        finally
        {
            _cloudManualDownloading.Remove(task.TaskId);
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
            DispatchLog("自动打印队列异常：" + exception.Message);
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
            DispatchLog($"自动打印：云端任务 #{task.TaskId}（{task.FileName}）开始下载");
            var download = await runtime.DownloadTaskAsync(task.TaskId).ConfigureAwait(true);
            if (!download.Success || string.IsNullOrWhiteSpace(download.LocalPath))
            {
                var error = "下载失败: " + (download.Error ?? "未知错误");
                DispatchLog($"自动打印：任务 #{task.TaskId} {error}");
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
                DispatchLog($"自动打印：订单 #{orderId} 被后端拒绝接受（可能已取消），跳过打印。");
                return;
            }

            if (outcome != CloudStatusSendOutcome.Delivered)
            {
                runtime.Outbox.Enqueue(orderId.Value, "accepted", tasks[0].TaskId, new JsonObject { ["order_id"] = orderId.Value });
                DispatchLog($"自动打印：订单 #{orderId} accept_order 未送达（{outcome}），已入离线队列并继续打印。");
            }
        }

        await _printOperationGate.WaitAsync().ConfigureAwait(true);
        try
        {
            // 攒批出纸槽独占守卫：活动纸叠未释放时延后重试，绝不与纸叠抢物理打印机。
            if (_stackCoordinator is { Phase: StackRunPhase.AwaitingFlip or StackRunPhase.Running or StackRunPhase.AwaitingPickup })
            {
                DispatchLog($"自动打印：当前攒批纸叠占用出纸槽（{_stackCoordinator.Phase}），订单 {downloaded[0].Task.OrderNumber} 延后 5 秒重试。");
                var retryTimer = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ =>
                {
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            _cloudAutoQueue.AddRange(tasks);
                            _ = PumpCloudAutoPrintAsync();
                        }));
                    }
                    catch (InvalidOperationException) { }
                });
                _ = retryTimer;
                return;
            }

            var gate = ReadCloudAutoPrintGate();
            if (gate is null)
            {
                var err = "自动打印被拒绝：未配置或选择可用物理打印机（拒绝静默伪造打印成功）。";
                DispatchLog(err);
                foreach (var item in downloaded)
                {
                    await runtime.FailTaskAsync(item.Task.TaskId, err).ConfigureAwait(true);
                }

                return;
            }

            var jobs = new List<PrintSprintJob>();
            var index = 0;
            foreach (var item in downloaded)
            {
                index++;
                var row = new FileRow(item.LocalPath);
                row.AgentPptOptionsJson = string.IsNullOrWhiteSpace(item.Task.PptOptionsJson) ? "{}" : item.Task.PptOptionsJson;
                if (row.IsPresentation) InitializePptRowState(row);
                if (BlockedByPendingPptReconvert(new[] { row }, "自动打印"))
                {
                    await runtime.FailTaskAsync(item.Task.TaskId, PptPendingGateMessage).ConfigureAwait(true);
                    continue;
                }

                var job = await BuildPrintJobAsync(
                    row, item.Task, gate, MapCloudDuplex(item.Task.Duplex, IsManualDuplexPrinter()), index, CancellationToken.None).ConfigureAwait(true);
                if (job is null)
                {
                    var error = "自动打印：无法构造打印任务（文件类型/页数未就绪）";
                    DispatchLog($"{error}：任务 #{item.Task.TaskId}");
                    await runtime.FailTaskAsync(item.Task.TaskId, error).ConfigureAwait(true);
                    continue;
                }

                jobs.Add(job);
            }

            if (jobs.Count == 0) return;
            DispatchLog($"自动打印：订单 {downloaded[0].Task.OrderNumber} 共 {jobs.Count} 个文件，backend={(gate.IsPhysical ? "win-gdi": "record-only")}");
            var snapshot = await RunPrintJobsAsync(jobs, gate, CancellationToken.None, interactive: false).ConfigureAwait(true);
            DispatchLog($"自动打印：订单 {downloaded[0].Task.OrderNumber} phase={snapshot.Phase} pages={snapshot.PagesSent}"
                + (snapshot.Error is null ? "": " error=" + snapshot.Error));
        }
        finally
        {
            _printOperationGate.Release();
        }
    }
}
