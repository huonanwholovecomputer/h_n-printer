using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;

namespace Hn.Station.Console;

/// <summary>
/// 主机控制台大屏 ViewModel：状态映射（完全走 Hn.Station.StationStatus.DescribeStatus）、
/// 五卡/双表/情境按钮、控制动作、主题切换与持久化、定时后台刷新与关闭取消。
/// </summary>
public sealed class StationConsoleViewModel : INotifyPropertyChanged
{
    public const string FooterHintText =
        "主机控制台与后台打印任务独立运行 · 与手机端同级同步 · 关闭窗口不影响出纸 · F11 全屏";

    private const string InitialFeedback = "就绪：可在上方直接启停接单或切换真机模式";

    private readonly IConsoleController _controller;
    private readonly string _configPath;
    private readonly int _refreshMs;
    private readonly Action<bool> _applyTheme;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private bool _closed;
    private bool _actionBusy;
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private StationStatusSnapshot? _lastSnapshot;
    private StationCloudState? _lastCloud;
    private StationPrinterQueueStatus? _lastPrinter;
    private bool _isDark;

    private string _headerRightText = "更新 —";
    private string _heroLevel = "info";
    private string _heroEyebrow = "当前状态";
    private string _heroTitle = "读取中…";
    private string _heroDetail = "";
    private string _claimStateText = "";
    private bool _isClaiming;
    private bool _isPaused;
    private bool _isConfigOk = true;
    private bool _hasFault;
    private bool _showFaultAction;
    private bool _showFlipActions;
    private long _awaitingTaskId;
    private long _awaitingOrderId;
    private string _awaitingBatchId = "";
    private string _awaitingFile = "";
    private int _awaitingSheets;

    private string _modeValue = "—";
    private string _modeDetail = "";
    private string _modeTone = "muted";
    private string _printerValue = "—";
    private string _printerDetail = "";
    private string _printerTone = "muted";
    private string _printerDetailTone = "muted";
    private string _cloudValue = "—";
    private string _cloudDetail = "";
    private string _cloudTone = "muted";
    private string _cloudDetailTone = "muted";
    private string _outboxValue = "—";
    private string _outboxDetail = "";
    private string _outboxTone = "muted";
    private string _outboxDetailTone = "muted";
    private string _systemValue = "—";
    private string _systemDetail = "";
    private string _systemTone = "muted";
    private string _systemDetailTone = "muted";

    private string _queueTitle = "云端待打队列";
    private string _todaySummary = "";
    private string _todaySummaryTone = "muted";
    private string _lastLogText = "最近日志：暂无";
    private string _feedbackMessage = InitialFeedback;
    private string _feedbackTone = "muted";
    private QueueRow? _selectedQueueItem;

    public StationConsoleViewModel(
        IConsoleController controller,
        string? configPath = null,
        bool? darkOverride = null,
        int refreshMs = 2000,
        Action<bool>? applyTheme = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _configPath = string.IsNullOrWhiteSpace(configPath) ? controller.ConfigPath : Path.GetFullPath(configPath);
        _refreshMs = Math.Max(0, refreshMs);
        _applyTheme = applyTheme ?? (dark => ThemeService.ApplyDark(Application.Current, dark));
        _isDark = darkOverride ?? ConsoleThemePreferences.LoadDark(string.IsNullOrWhiteSpace(_configPath) ? null : _configPath);
        _applyTheme(_isDark);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public IConsoleController Controller => _controller;
    public string ConfigPath => _configPath;
    public int RefreshIntervalMs => _refreshMs;
    public StationStatusSnapshot? LastSnapshot => _lastSnapshot;
    public StationCloudState? LastCloud => _lastCloud;
    public StationPrinterQueueStatus? LastPrinter => _lastPrinter;
    public bool IsClosed => _closed;
    public bool IsActionBusy => _actionBusy;

    public string HeaderRightText { get => _headerRightText; private set => Set(ref _headerRightText, value); }
    public string HeroLevel { get => _heroLevel; private set => Set(ref _heroLevel, value); }
    public string HeroEyebrow { get => _heroEyebrow; private set => Set(ref _heroEyebrow, value); }
    public string HeroTitle { get => _heroTitle; private set => Set(ref _heroTitle, value); }
    public string HeroDetail { get => _heroDetail; private set => Set(ref _heroDetail, value); }

    public string ClaimStateText { get => _claimStateText; private set => Set(ref _claimStateText, value); }
    public bool IsClaiming { get => _isClaiming; private set => Set(ref _isClaiming, value); }
    public bool IsPaused { get => _isPaused; private set => Set(ref _isPaused, value); }
    public bool IsConfigOk { get => _isConfigOk; private set => Set(ref _isConfigOk, value); }
    public bool HasFault { get => _hasFault; private set => Set(ref _hasFault, value); }
    public bool ShowFaultAction { get => _showFaultAction; private set => Set(ref _showFaultAction, value); }
    public bool ShowFlipActions { get => _showFlipActions; private set => Set(ref _showFlipActions, value); }
    public bool ShowHeroActions => ShowFaultAction || ShowFlipActions;
    public bool ShowClaimEnable => !IsClaiming;
    public bool ShowClaimStop => IsClaiming;
    public bool ShowPauseAction => !IsPaused;
    public bool ShowResumeAction => IsPaused;
    public bool CanClaim => IsConfigOk && !_actionBusy;
    public bool CanPause => IsConfigOk && !_actionBusy;
    public bool CanSettings => !_actionBusy;
    public bool CanLogs => IsConfigOk && !_actionBusy;
    public bool CanRefresh => !_actionBusy;
    public bool CanContextAction => IsConfigOk && !_actionBusy;

    public string ModeValue { get => _modeValue; private set => Set(ref _modeValue, value); }
    public string ModeDetail { get => _modeDetail; private set => Set(ref _modeDetail, value); }
    public string ModeTone { get => _modeTone; private set => Set(ref _modeTone, value); }
    public string PrinterValue { get => _printerValue; private set => Set(ref _printerValue, value); }
    public string PrinterDetail { get => _printerDetail; private set => Set(ref _printerDetail, value); }
    public string PrinterTone { get => _printerTone; private set => Set(ref _printerTone, value); }
    public string PrinterDetailTone { get => _printerDetailTone; private set => Set(ref _printerDetailTone, value); }
    public string CloudValue { get => _cloudValue; private set => Set(ref _cloudValue, value); }
    public string CloudDetail { get => _cloudDetail; private set => Set(ref _cloudDetail, value); }
    public string CloudTone { get => _cloudTone; private set => Set(ref _cloudTone, value); }
    public string CloudDetailTone { get => _cloudDetailTone; private set => Set(ref _cloudDetailTone, value); }
    public string OutboxValue { get => _outboxValue; private set => Set(ref _outboxValue, value); }
    public string OutboxDetail { get => _outboxDetail; private set => Set(ref _outboxDetail, value); }
    public string OutboxTone { get => _outboxTone; private set => Set(ref _outboxTone, value); }
    public string OutboxDetailTone { get => _outboxDetailTone; private set => Set(ref _outboxDetailTone, value); }
    public string SystemValue { get => _systemValue; private set => Set(ref _systemValue, value); }
    public string SystemDetail { get => _systemDetail; private set => Set(ref _systemDetail, value); }
    public string SystemTone { get => _systemTone; private set => Set(ref _systemTone, value); }
    public string SystemDetailTone { get => _systemDetailTone; private set => Set(ref _systemDetailTone, value); }

    public ObservableCollection<QueueRow> QueueRows { get; } = new();
    public ObservableCollection<BatchRow> BatchRows { get; } = new();

    public QueueRow? SelectedQueueItem
    {
        get => _selectedQueueItem;
        set
        {
            if (ReferenceEquals(_selectedQueueItem, value)) return;
            _selectedQueueItem = value;
            OnPropertyChanged(nameof(SelectedQueueItem));
            OnPropertyChanged(nameof(CanStartPrint));
        }
    }

    public bool CanStartPrint
        => IsConfigOk && !_actionBusy && !HasFault && SelectedQueueItem is { IsPlaceholder: false };

    public string QueueTitle { get => _queueTitle; private set => Set(ref _queueTitle, value); }
    public string TodaySummary { get => _todaySummary; private set => Set(ref _todaySummary, value); }
    public string TodaySummaryTone { get => _todaySummaryTone; private set => Set(ref _todaySummaryTone, value); }
    public string LastLogText { get => _lastLogText; private set => Set(ref _lastLogText, value); }
    public string FooterHint => FooterHintText;
    public string FeedbackMessage { get => _feedbackMessage; private set => Set(ref _feedbackMessage, value); }
    public string FeedbackTone { get => _feedbackTone; private set => Set(ref _feedbackTone, value); }

    public bool IsDark
    {
        get => _isDark;
        private set
        {
            if (_isDark == value) return;
            _isDark = value;
            OnPropertyChanged(nameof(IsDark));
            OnPropertyChanged(nameof(ThemeButtonText));
        }
    }

    public string ThemeButtonText => IsDark ? "浅色主题" : "深色主题";

    // ------------------------------------------------------------------ 轮询

    public void StartPolling()
    {
        if (_closed || _loopTask is not null || _refreshMs <= 0) return;
        _loopCts = new CancellationTokenSource();
        _loopTask = PollLoopAsync(_loopCts.Token);
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_closed)
        {
            try
            {
                await RefreshAsync(ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!_closed) ApplyReadFailure(ex);
            }

            try
            {
                await Task.Delay(_refreshMs, ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    /// <summary>关闭：只停止控制台自身的刷新；取消在飞请求并丢弃晚到回调，绝不影响后台站点进程。</summary>
    public void Close()
    {
        if (_closed) return;
        _closed = true;
        try
        {
            _loopCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task StopAsync()
    {
        Close();
        var loop = _loopTask;
        _loopTask = null;
        if (loop is null) return;
        try
        {
            await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (_closed) return;
        try
        {
            await _refreshGate.WaitAsync(ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (_closed || ct.IsCancellationRequested) return;
            Task<StationStatusSnapshot>? snapshotTask = null;
            Task<StationCloudState>? cloudTask = null;
            Task<StationPrinterQueueStatus>? printerTask = null;
            try
            {
                snapshotTask = _controller.LoadSnapshotAsync(ct);
                cloudTask = _controller.FetchCloudStateAsync(ct);
                printerTask = _controller.CheckPrinterQueueAsync(ct);
                await Task.WhenAll(snapshotTask, cloudTask, printerTask).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (!_closed && !ct.IsCancellationRequested) ApplyReadFailure(ex);
                return;
            }

            if (_closed || ct.IsCancellationRequested) return;
            ApplyState(snapshotTask!.Result, cloudTask!.Result, printerTask!.Result);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    // ------------------------------------------------------------------ 状态映射

    public void ApplyState(StationStatusSnapshot snapshot, StationCloudState cloud, StationPrinterQueueStatus printer)
    {
        if (_closed) return;
        _lastSnapshot = snapshot;
        _lastCloud = cloud;
        _lastPrinter = printer;
        var configOk = snapshot.ConfigOk;
        var cloudOk = cloud.Success;
        var hasFault = !string.IsNullOrWhiteSpace(snapshot.Fault);
        var hasAwaiting = configOk && cloudOk && cloud.AwaitingFlip is not null
                          && !string.IsNullOrWhiteSpace(Str(cloud.AwaitingFlip, "batch_id"));
        var overrideWithFlip = hasAwaiting && !hasFault;

        IsConfigOk = configOk;
        HasFault = hasFault;
        ShowFaultAction = hasFault;
        ShowFlipActions = hasAwaiting;
        OnPropertyChanged(nameof(ShowHeroActions));
        if (hasAwaiting)
        {
            var af = cloud.AwaitingFlip!;
            _awaitingTaskId = Long(af["task_id"]);
            _awaitingOrderId = Long(af["order_id"]);
            _awaitingBatchId = Str(af, "batch_id");
            _awaitingFile = Str(af, "file_name");
            _awaitingSheets = Int(af["sheets_expected"], 0);
        }
        else
        {
            _awaitingTaskId = 0;
            _awaitingOrderId = 0;
            _awaitingBatchId = "";
            _awaitingFile = "";
            _awaitingSheets = 0;
        }

        var generated = snapshot.GeneratedAt > 0
            ? DateTimeOffset.FromUnixTimeSeconds((long)Math.Floor(snapshot.GeneratedAt)).ToLocalTime()
            : (DateTimeOffset?)null;
        var timeText = generated?.ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "—";
        if (!configOk)
        {
            HeaderRightText = "更新 " + timeText;
        }
        else
        {
            HeaderRightText = $"站点 {snapshot.StationId}   ·   {OnlineSummary(cloud)}   ·   更新 {timeText}";
        }

        StationPrinterQueueStatus? describePrinter = configOk ? printer : null;
        StatusDescription desc;
        if (!configOk)
        {
            desc = StationStatus.DescribeStatus(snapshot, null, null);
        }
        else if (overrideWithFlip)
        {
            var file = string.IsNullOrWhiteSpace(_awaitingFile) ? "双面文件" : _awaitingFile;
            desc = new StatusDescription(
                "warn",
                "待人工翻纸 · 等待第 2 趟确认",
                $"文件：{file} · 预计 {_awaitingSheets} 张纸。请翻面放回纸盘后点击右侧按钮（或在手机端点击继续第 2 趟）。");
        }
        else
        {
            desc = StationStatus.DescribeStatus(snapshot, cloudOk ? cloud : null, describePrinter);
        }

        HeroLevel = string.IsNullOrWhiteSpace(desc.Level) ? "info" : desc.Level;
        HeroEyebrow = HeroLevel == "ok" ? "当前状态 · 正常" : HeroLevel == "error" ? "当前状态 · 异常" : "当前状态";
        HeroTitle = desc.Title;
        HeroDetail = desc.Detail;

        IsClaiming = cloudOk && (cloud.Claiming ?? cloud.TakeOrders);
        IsPaused = cloudOk && cloud.Paused;
        ClaimStateText = IsClaiming ? "云端已启用接单" : "云端未启用接单";

        if (!configOk)
        {
            ResetCards();
            TodaySummary = "";
            TodaySummaryTone = "muted";
            ReplaceQueueRows(Array.Empty<QueueRow>(), preserveSelection: false);
            ReplaceBatchRows(Array.Empty<BatchRow>());
            LastLogText = "";
            RaiseActionFlags();
            return;
        }

        ApplyCards(snapshot, cloud, printer);

        var preserveKey = _selectedQueueItem is { IsPlaceholder: false } old ? old.SelectionKey : null;
        IReadOnlyList<QueueRow> queueRows = cloudOk
            ? cloud.QueuePreview.Take(12).Select(item => QueueRow.FromJson(item, cloud.AutoStart)).ToList()
            : Array.Empty<QueueRow>();
        QueueTitle = cloudOk && cloud.QueueDepth > 0
            ? $"云端待打队列（{cloud.QueueDepth} 单）"
            : "云端待打队列";
        ReplaceQueueRows(queueRows, preserveSelection: true, preserveKey);

        if (!snapshot.LedgerOk)
        {
            TodaySummary = "账本读取失败：" + Short(snapshot.LedgerError, 50);
            TodaySummaryTone = "warn";
        }
        else
        {
            TodaySummary = $"今日完成 {snapshot.TodayDone} · 失败 {snapshot.TodayFailed}";
            TodaySummaryTone = snapshot.TodayFailed > 0 ? "warn" : "muted";
        }

        ReplaceBatchRows(snapshot.LedgerOk
            ? snapshot.Recent.Take(12).Select(BatchRow.FromSnapshot).ToList()
            : Array.Empty<BatchRow>());

        LastLogText = string.IsNullOrWhiteSpace(snapshot.LastLogLine)
            ? "最近日志：暂无"
            : "最近日志：" + Tail(snapshot.LastLogLine.Trim(), 220);
        RaiseActionFlags();
    }

    private void ApplyCards(StationStatusSnapshot snapshot, StationCloudState cloud, StationPrinterQueueStatus printer)
    {
        var cloudOk = cloud.Success;
        var duplexRaw = "";
        if (cloudOk && cloud.Capabilities is not null)
        {
            duplexRaw = Str(cloud.Capabilities, "duplex").Trim().ToLowerInvariant();
        }
        if (duplexRaw is not ("none" or "auto" or "manual")) duplexRaw = "none";
        var duplexLabel = ConsoleStatusText.DuplexLabel(duplexRaw);
        var startAuto = cloudOk ? cloud.AutoStart : true;
        var startLabel = startAuto ? "自动出纸" : "人工点开始";
        var dry = snapshot.DryRun;

        ModeValue = dry ? "演练模式（不出纸）" : $"真机 · {duplexLabel}";
        ModeTone = dry ? "warn" : "ok";
        ModeDetail = dry
            ? $"云端申报：{duplexLabel} · {startLabel}"
            : $"起打：{startLabel}（dry_run=false）";

        var printerName = (snapshot.PrinterName ?? "").Trim();
        var paper = (snapshot.Paper ?? "").Trim();
        var paperLabel = paper.Length == 0 ? "驱动默认" : paper;
        if (printerName.Length == 0)
        {
            PrinterValue = "未设置";
            PrinterTone = dry ? "warn" : "error";
            PrinterDetail = dry ? "演练模式可留空" : "请在「站点设置」选择打印机";
            PrinterDetailTone = "muted";
        }
        else
        {
            PrinterValue = printerName;
            PrinterTone = "default";
            if (printer.Exists == true)
            {
                PrinterDetail = $"打印队列正常 · {paperLabel}";
                PrinterDetailTone = "ok";
            }
            else if (printer.Exists == false)
            {
                PrinterDetail = string.IsNullOrWhiteSpace(printer.Message) ? "找不到打印队列" : printer.Message;
                PrinterDetailTone = "error";
            }
            else
            {
                PrinterDetail = $"尚未检查打印队列 · {paperLabel}";
                PrinterDetailTone = "muted";
            }
        }

        if (!cloudOk)
        {
            CloudValue = "读取失败";
            CloudTone = "warn";
            CloudDetail = Short(string.IsNullOrWhiteSpace(cloud.Error) ? "云端状态读取失败" : cloud.Error, 44);
            CloudDetailTone = "muted";
        }
        else if (cloud.Paused)
        {
            CloudValue = "站点已暂停";
            CloudTone = "warn";
            CloudDetail = Short(string.IsNullOrWhiteSpace(cloud.PauseReason) ? "云端状态为 paused" : cloud.PauseReason, 44);
            CloudDetailTone = "muted";
        }
        else if (!cloud.Online)
        {
            CloudValue = "云端看不到在线";
            CloudTone = "error";
            CloudDetail = "等待下一轮站点心跳";
            CloudDetailTone = "muted";
        }
        else if (cloud.TakeOrders)
        {
            CloudValue = "在线 · 已启用接单";
            CloudTone = "ok";
            CloudDetail = cloud.MaxQueue > 0
                ? $"云端队列 {cloud.QueueDepth} 单 · 上限 {cloud.MaxQueue}"
                : $"云端队列 {cloud.QueueDepth} 单";
            CloudDetailTone = "muted";
        }
        else
        {
            CloudValue = "在线 · 未启用接单";
            CloudTone = "warn";
            CloudDetail = "点上方「启用接单」后工作台可见";
            CloudDetailTone = "warn";
        }

        if (!snapshot.LedgerOk)
        {
            OutboxValue = "账本不可用";
            OutboxTone = "warn";
            OutboxDetail = Short(string.IsNullOrWhiteSpace(snapshot.LedgerError) ? "无法读取本地账本" : snapshot.LedgerError, 44);
            OutboxDetailTone = "muted";
        }
        else if (snapshot.OutboxPending > 0)
        {
            OutboxValue = $"{snapshot.OutboxPending} 条待发";
            OutboxTone = "warn";
            OutboxDetail = Short(string.IsNullOrWhiteSpace(snapshot.OutboxLastError) ? "等待网络重试" : snapshot.OutboxLastError, 44);
            OutboxDetailTone = "muted";
        }
        else
        {
            OutboxValue = "0 条 · 已发完";
            OutboxTone = "ok";
            OutboxDetail = "outbox 正常";
            OutboxDetailTone = "muted";
        }

        var system = snapshot.System;
        if (system is null || !system.Ok)
        {
            SystemValue = "—";
            SystemTone = "muted";
            SystemDetail = "采集不可用";
            SystemDetailTone = "muted";
        }
        else
        {
            var cpuText = system.CpuPct.HasValue
                ? system.CpuPct.Value.ToString("0", CultureInfo.InvariantCulture)
                : "—";
            var memText = system.MemPct.HasValue
                ? system.MemPct.Value.ToString(CultureInfo.InvariantCulture)
                : "—";
            SystemValue = $"CPU {cpuText}% · 内存 {memText}%";
            var cpu = system.CpuPct ?? 0;
            var mem = system.MemPct ?? 0;
            SystemTone = cpu >= 85 || mem >= 88 ? "error" : cpu >= 65 || mem >= 75 ? "warn" : "ok";
            SystemDetail = $"已用 {system.UsedMb.ToString("N0", CultureInfo.InvariantCulture)} MB / 共 {system.TotalMb.ToString("N0", CultureInfo.InvariantCulture)} MB";
            SystemDetailTone = "muted";
        }
    }

    private void ResetCards()
    {
        foreach (var (setValue, setDetail, setTone, setDetailTone) in new (Action<string>, Action<string>, Action<string>, Action<string>)[]
                 {
                     (v => ModeValue = v, v => ModeDetail = v, v => ModeTone = v, _ => { }),
                     (v => PrinterValue = v, v => PrinterDetail = v, v => PrinterTone = v, v => PrinterDetailTone = v),
                     (v => CloudValue = v, v => CloudDetail = v, v => CloudTone = v, v => CloudDetailTone = v),
                     (v => OutboxValue = v, v => OutboxDetail = v, v => OutboxTone = v, v => OutboxDetailTone = v),
                     (v => SystemValue = v, v => SystemDetail = v, v => SystemTone = v, v => SystemDetailTone = v),
                 })
        {
            setValue("—");
            setDetail("");
            setTone("muted");
            setDetailTone("muted");
        }
    }

    private void ReplaceQueueRows(IReadOnlyList<QueueRow> rows, bool preserveSelection, string? preserveKey = null)
    {
        if (rows.Count == 0)
        {
            QueueRows.Clear();
            QueueRows.Add(QueueRow.Placeholder);
            SelectedQueueItem = null;
            OnPropertyChanged(nameof(CanStartPrint));
            return;
        }

        QueueRows.Clear();
        foreach (var row in rows) QueueRows.Add(row);
        if (preserveSelection && preserveKey is not null)
        {
            SelectedQueueItem = QueueRows.FirstOrDefault(r => !r.IsPlaceholder && r.SelectionKey == preserveKey);
        }
        else if (SelectedQueueItem is { IsPlaceholder: false } selected && !QueueRows.Contains(selected))
        {
            SelectedQueueItem = null;
        }
        OnPropertyChanged(nameof(CanStartPrint));
    }

    private void ReplaceBatchRows(IReadOnlyList<BatchRow> rows)
    {
        BatchRows.Clear();
        if (rows.Count == 0)
        {
            BatchRows.Add(BatchRow.Placeholder);
            return;
        }
        foreach (var row in rows) BatchRows.Add(row);
    }

    private void ApplyReadFailure(Exception ex)
    {
        HeroLevel = "error";
        HeroEyebrow = "当前状态 · 异常";
        HeroTitle = "控制台读取失败";
        HeroDetail = $"{ex.GetType().Name}: {Short(ex.Message, 220)}";
        OnPropertyChanged(nameof(HeroLevel));
        OnPropertyChanged(nameof(HeroEyebrow));
        OnPropertyChanged(nameof(HeroTitle));
        OnPropertyChanged(nameof(HeroDetail));
    }

    // ------------------------------------------------------------------ 主题

    public void ToggleTheme()
    {
        if (_closed) return;
        ApplyThemeState(!IsDark, persist: true);
    }

    internal void ApplyThemeState(bool dark, bool persist)
    {
        IsDark = dark;
        _applyTheme(dark);
        if (persist)
        {
            ConsoleThemePreferences.TrySave(_configPath, dark);
        }

        SetFeedback(dark ? "已切换为 VS Code Modern 深色主题" : "已切换为中性浅色主题", "info");
        if (_lastSnapshot is not null && _lastCloud is not null && _lastPrinter is not null)
        {
            ApplyState(_lastSnapshot, _lastCloud, _lastPrinter);
        }
    }

    // ------------------------------------------------------------------ 控制动作

    public async Task SetClaimingAsync(bool enable)
    {
        if (_closed) return;
        var label = enable ? "启用接单" : "停止接单";
        await ExecuteActionAsync(label, $"正在{label}…", ct => _controller.SetClaimingAsync(enable, ct)).ConfigureAwait(true);
    }

    public async Task PauseAsync(string reason)
    {
        if (_closed) return;
        var clean = (reason ?? "").Trim();
        await ExecuteActionAsync("暂停接单", "正在暂停接单…", ct => _controller.PauseStationAsync(clean, ct)).ConfigureAwait(true);
    }

    public async Task ResumeAsync()
    {
        if (_closed) return;
        await ExecuteActionAsync("恢复接单", "正在恢复接单…", ct => _controller.ResumeStationAsync(ct)).ConfigureAwait(true);
    }

    public async Task ManualRefreshAsync()
    {
        if (_closed) return;
        if (_actionBusy)
        {
            SetFeedback("上一项操作还在进行中，请稍候…", "warn");
            return;
        }
        SetFeedback("正在刷新站点状态…", "info");
        await RefreshAsync().ConfigureAwait(true);
        if (!_closed) SetFeedback("已刷新站点状态", "ok");
    }

    public async Task StartSelectedPrintAsync()
    {
        if (_closed) return;
        if (_actionBusy)
        {
            SetFeedback("上一项操作还在进行中，请稍候…", "warn");
            return;
        }
        if (!IsConfigOk)
        {
            SetFeedback("读取配置失败，无法下发指令", "error");
            return;
        }
        if (HasFault)
        {
            SetFeedback("当前存在 FAULT，请先清除故障后再开始出纸", "warn");
            return;
        }
        var row = SelectedQueueItem;
        if (row is null || row.IsPlaceholder)
        {
            SetFeedback("请先在云端待打队列中选择要起打的任务", "warn");
            return;
        }

        await ExecuteActionAsync(
            "开始出纸",
            "正在下发「开始出纸」指令…",
            ct => _controller.SendStationCommandAsync("start_print", row.TaskId, row.OrderId, "", "", ct)).ConfigureAwait(true);
    }

    public async Task ConfirmFlipAsync()
    {
        if (_closed) return;
        if (!ShowFlipActions || string.IsNullOrWhiteSpace(_awaitingBatchId))
        {
            SetFeedback("当前没有等待翻纸的批次", "warn");
            return;
        }
        await ExecuteActionAsync(
            "确认翻纸",
            "正在确认翻纸并放行第 2 趟…",
            ct => _controller.SendStationCommandAsync("flip_confirm", _awaitingTaskId, _awaitingOrderId, _awaitingBatchId, "", ct))
            .ConfigureAwait(true);
    }

    public async Task SkipFlipAsync()
    {
        if (_closed) return;
        if (!ShowFlipActions || string.IsNullOrWhiteSpace(_awaitingBatchId))
        {
            SetFeedback("当前没有等待翻纸的批次", "warn");
            return;
        }
        await ExecuteActionAsync(
            "跳过第 2 趟",
            "正在下发「跳过第 2 趟（进补救）」指令…",
            ct => _controller.SendStationCommandAsync("flip_skip", _awaitingTaskId, _awaitingOrderId, _awaitingBatchId, "", ct))
            .ConfigureAwait(true);
    }

    public async Task ClearFaultAsync()
    {
        if (_closed) return;
        await ExecuteActionAsync("清除 FAULT", "正在清除 FAULT…", ct => _controller.ClearFaultAsync(ct)).ConfigureAwait(true);
    }

    public async Task HandleSettingsSavedAsync(string message)
    {
        if (_closed) return;
        SetFeedback(string.IsNullOrWhiteSpace(message) ? "站点设置已保存" : message, "ok");
        await RefreshAsync().ConfigureAwait(true);
    }

    private async Task ExecuteActionAsync(string label, string progress, Func<CancellationToken, Task<ControlResult>> action)
    {
        if (_closed) return;
        if (_actionBusy)
        {
            SetFeedback("上一项操作还在进行中，请稍候…", "warn");
            return;
        }
        if (!IsConfigOk && label is not "清除 FAULT")
        {
            SetFeedback($"读取配置失败，无法{label}", "error");
            return;
        }

        _actionBusy = true;
        RaiseActionFlags();
        SetFeedback(progress, "info");
        ControlResult result;
        try
        {
            result = await action(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            result = new ControlResult(false, "操作失败：" + ex.Message, "UI_ERROR");
        }

        if (_closed) return;
        SetFeedback(string.IsNullOrWhiteSpace(result.Message) ? (result.Ok ? "操作成功" : "操作失败") : result.Message,
            result.Ok ? "ok" : "error");
        if (result.Ok)
        {
            await RefreshAsync().ConfigureAwait(true);
        }
        _actionBusy = false;
        RaiseActionFlags();
    }

    public void SelectFirstQueueRow()
    {
        SelectedQueueItem = QueueRows.FirstOrDefault(row => !row.IsPlaceholder);
    }

    private void SetFeedback(string message, string tone)
    {
        FeedbackMessage = message;
        FeedbackTone = tone;
    }

    private void RaiseActionFlags()
    {
        OnPropertyChanged(nameof(IsActionBusy));
        OnPropertyChanged(nameof(CanClaim));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanSettings));
        OnPropertyChanged(nameof(CanLogs));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanContextAction));
        OnPropertyChanged(nameof(CanStartPrint));
        OnPropertyChanged(nameof(ShowClaimEnable));
        OnPropertyChanged(nameof(ShowClaimStop));
        OnPropertyChanged(nameof(ShowPauseAction));
        OnPropertyChanged(nameof(ShowResumeAction));
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private static string OnlineSummary(StationCloudState cloud)
    {
        if (!cloud.Success) return "未连接";
        if (cloud.Paused) return "已暂停";
        return cloud.Online ? "在线" : "离线";
    }

    private static string Str(JsonObject obj, string key)
        => obj.TryGetPropertyValue(key, out var node) ? ConsoleJson.Text(node) : "";

    private static long Long(JsonNode? node) => ConsoleJson.Long(node);

    private static int Int(JsonNode? node, int defaultValue) => ConsoleJson.Int(node, defaultValue);

    private static string Short(string? text, int max)
    {
        var value = (text ?? "").Trim();
        return value.Length <= max ? value : value[..max];
    }

    private static string Tail(string text, int max)
        => text.Length <= max ? text : text[^max..];
}
