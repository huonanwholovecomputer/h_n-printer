using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Hn.Contracts;
using Hn.Desktop.Engine;
using Hn.Desktop.ViewModels;
using Hn.Engine.Client;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop.Interaction;

/// <summary>
/// 攒批窗（**只读**）：显示「还欠第 2 趟」的那一叠纸。
///
/// 数据只来自引擎 <c>stack.inspect</c>（Python `duplex_stack` 账本）；本窗不打印、不改账本、
/// 不写配置，也不自己算张数/页序。真正的第 2 趟仍由人在机器前确认，程序不会自动补打。
/// </summary>
public partial class StackWindow : Window
{
    private readonly EngineGateway? _gateway;
    private readonly DuplexStackCoordinator? _coordinator;
    private readonly Func<PrintSafetyGate>? _gateProvider;
    private readonly Action<string>? _log;
    private DuplexStackSnapshot? _snapshot;
    private readonly string? _configPath;
    private readonly Func<PrintSafetyGate, Task>? _resumeQueue;
    private bool _queueBusy;

    public StackWindow(EngineGateway gateway)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        InitializeComponent();
        EntryList.ItemsSource = Entries;
        PlanList.ItemsSource = Plans;
        QueueList.ItemsSource = QueueItems;
        HookAdaptiveColumns();
        Loaded += async (_, _) => await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>可操作攒批窗：读/续打/继续第 2 趟/确认取走对账全部落到 DuplexStackCoordinator（无自动第 2 趟）。</summary>
    public StackWindow(
        DuplexStackCoordinator coordinator,
        Func<PrintSafetyGate>? gateProvider = null,
        Action<string>? log = null,
        string? configPath = null,
        Func<PrintSafetyGate, Task>? resumeQueue = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _gateProvider = gateProvider;
        _log = log;
        _configPath = string.IsNullOrWhiteSpace(configPath) ? null : configPath;
        _resumeQueue = resumeQueue;
        InitializeComponent();
        Title = "攒批窗（整叠操作；第 2 趟仅由操作员点击）";
        HeaderText.Text = "攒批模式 · 整叠操作（复用 DuplexStack 落盘清单）";
        ReloadButton.Visibility = Visibility.Visible;
        ContinuePass2Button.Visibility = Visibility.Visible;
        CollectButton.Visibility = Visibility.Visible;
        AbandonStackButton.Visibility = Visibility.Visible;
        EntryList.ItemsSource = Entries;
        PlanList.ItemsSource = Plans;
        QueueList.ItemsSource = QueueItems;
        HookAdaptiveColumns();
        if (_configPath is not null && _resumeQueue is not null)
        {
            QueueActionsPanel.Visibility = Visibility.Visible;
        }
        Closing += OnStackWindowClosing;
        Loaded += async (_, _) => await RefreshStackAsync().ConfigureAwait(true);
    }

    // 三张 GridView 列表的列宽按可用宽度自适应：默认/最小窗口都不出现横向滚动条，列头与内容不被裁切。
    private static readonly (double Weight, double Min)[] EntryColumnSpecs =
    {
        (0.75, 44), (2.2, 128), (2.0, 50), (1.5, 92), (1.1, 70),
    };

    private static readonly (double Weight, double Min)[] PlanColumnSpecs =
    {
        (1.7, 60), (1.0, 55), (0.75, 42), (1.5, 85),
    };

    private static readonly (double Weight, double Min)[] QueueColumnSpecs =
    {
        (0.6, 44), (1.8, 70), (3.1, 150), (0.75, 55), (2.4, 150),
    };

    private void HookAdaptiveColumns()
    {
        Hook(EntryList, EntryColumnSpecs);
        Hook(PlanList, PlanColumnSpecs);
        Hook(QueueList, QueueColumnSpecs);

        void Hook(ListView list, (double Weight, double Min)[] specs)
        {
            list.SizeChanged += (_, _) => FitColumns(list, specs);
            list.Loaded += (_, _) => FitColumns(list, specs);
        }
    }

    /// <summary>把 GridView 列宽按权重分配到列表实际宽度：优先满足最小列宽，剩余空间按权重放大。</summary>
    private static void FitColumns(ListView list, (double Weight, double Min)[] specs)
    {
        if (list.View is not GridView grid || grid.Columns.Count != specs.Length) return;
        // 预留列表边框与可能出现的纵向滚动条，避免刚好贴边触发横向滚动条。
        var available = list.ActualWidth - 20;
        if (available <= 0) return;

        double totalMin = 0;
        double totalWeight = 0;
        foreach (var spec in specs)
        {
            totalMin += spec.Min;
            totalWeight += spec.Weight;
        }

        var extra = Math.Max(0, available - totalMin);
        var widths = new double[specs.Length];
        double assigned = 0;
        for (var i = 0; i < specs.Length; i++)
        {
            var weightShare = totalWeight > 0 ? extra * specs[i].Weight / totalWeight : 0;
            widths[i] = Math.Floor(specs[i].Min + weightShare);
            assigned += widths[i];
        }

        // 取整剩下的零头补给最宽的列，尽量占满视口。
        if (extra > 0 && widths.Length > 0)
        {
            var widest = 0;
            for (var i = 1; i < widths.Length; i++)
            {
                if (widths[i] > widths[widest]) widest = i;
            }

            widths[widest] += Math.Max(0, Math.Floor(available - assigned));
        }

        for (var i = 0; i < widths.Length; i++)
        {
            grid.Columns[i].Width = widths[i];
        }
    }

    public StackRunPhase StackPhase => _snapshot?.Phase ?? StackRunPhase.Empty;
    public bool CanContinuePass2 => _coordinator is not null && _snapshot?.Phase == StackRunPhase.AwaitingFlip;
    public bool CanCollect => _coordinator is not null && _snapshot?.Phase == StackRunPhase.AwaitingPickup;
    public bool IsOperableMode => _coordinator is not null;

    public async Task RefreshStackAsync()
    {
        if (_coordinator is null) return;
        var snapshot = _coordinator.Stack is null ? _coordinator.Resume() : _coordinator.CurrentSnapshot;
        ApplyCoordinatorSnapshot(snapshot);
        RefreshCoordinatorQueue();
        await Task.CompletedTask;
    }

    /// <summary>
    /// 直接读 print_config.json 的 print_queue（与工程师打印后台同一份落盘队列），
    /// 供「继续队列 / 上移 / 置顶 / 移出」操作；未知字段由 PrintQueueStore.Write 原样保留。
    /// </summary>
    private void RefreshCoordinatorQueue()
    {
        if (_configPath is null) return;
        try
        {
            var snapshot = PrintQueueStore.Read(_configPath);
            QueueItems.Clear();
            if (!snapshot.Exists)
            {
                QueueSummaryBlock.Text = "尚未创建打印队列配置文件。";
                return;
            }

            if (!snapshot.Readable)
            {
                QueueSummaryBlock.Text = "读取打印队列失败：" + (snapshot.Error ?? "未知原因");
                return;
            }

            if (!snapshot.HasQueue)
            {
                QueueSummaryBlock.Text = "本机打印列表为空（忙时若已有任务在打，会自动排到这里等操作员继续）。";
                return;
            }

            var position = 0;
            foreach (var batch in snapshot.Items)
            {
                var info = new QueueItemInfo
                {
                    Id = batch.Id,
                    Tab = batch.Tab,
                    Created = batch.Created,
                    Resume = batch.Resume,
                    JobCount = batch.Jobs.Count,
                    PageCount = batch.Jobs.Sum(EstimateQueuedPages),
                    Jobs = batch.Jobs.Select(QueuedJobInfo).ToList(),
                };
                QueueItems.Add(new QueueRow(++position, info));
            }

            QueueSummaryBlock.Text = $"{snapshot.Items.Count} 个批次在排队 · {snapshot.Items.Sum(b => b.Jobs.Count)} 个文件 · 等操作员「继续队列」逐批续打。";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            QueueItems.Clear();
            QueueSummaryBlock.Text = "读取打印队列失败：" + exception.Message;
        }
        finally
        {
            UpdateQueueButtons();
        }
    }

    private static QueueJobInfo QueuedJobInfo(JsonElement element)
    {
        string Str(string key) => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
        var label = Str("display_name");
        if (label.Length == 0) label = Str("label");
        if (label.Length == 0)
        {
            var path = Str("file_path");
            label = path.Length > 0 ? Path.GetFileName(path) : "";
        }

        return new QueueJobInfo
        {
            Label = label,
            Copies = element.ValueKind == JsonValueKind.Object && element.TryGetProperty("copies", out var copies) && copies.TryGetInt32(out var c) ? c : 1,
            Duplex = Str("duplex"),
        };
    }

    private static int EstimateQueuedPages(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return 0;
        if (element.TryGetProperty("page_count", out var pages) && pages.TryGetInt32(out var count) && count > 0) return count;
        if (element.TryGetProperty("sprint_job", out var descriptor) && descriptor.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var document = JsonDocument.Parse(descriptor.GetString() ?? "");
                if (document.RootElement.TryGetProperty("pages", out var arr) && arr.ValueKind == JsonValueKind.Array) return arr.GetArrayLength();
                if (document.RootElement.TryGetProperty("Pages", out var pagesArr) && pagesArr.ValueKind == JsonValueKind.Array) return pagesArr.GetArrayLength();
            }
            catch (JsonException)
            {
            }
        }

        return 0;
    }

    private void UpdateQueueButtons()
    {
        var selected = QueueList.SelectedItem as QueueRow;
        var index = QueueList.SelectedIndex;
        var enabled = !_queueBusy && selected is not null && _configPath is not null && _resumeQueue is not null;
        ResumeQueueButton.IsEnabled = enabled;
        QueueUpButton.IsEnabled = enabled && index > 0;
        QueueTopButton.IsEnabled = enabled && index > 0;
        QueueRemoveButton.IsEnabled = enabled;
    }

    private void OnQueueSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateQueueButtons();

    private async void OnResumeQueueClick(object sender, RoutedEventArgs e)
    {
        if (_queueBusy || _resumeQueue is null) return;
        var gate = _gateProvider?.Invoke() ?? new PrintSafetyGate();
        if (gate.IsPhysical && gate.PhysicalAllowed)
        {
            var answer = AppMessageBox.Show(
                this,
                $"将按排队顺序向打印机「{gate.PrinterName}」继续打印本机打印列表（真实出纸）。\n\n只续打 resume=true 且不含待补救任务的批次；确定继续吗？",
                "确认继续打印队列",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
        }

        _queueBusy = true;
        UpdateQueueButtons();
        try
        {
            await _resumeQueue(gate).ConfigureAwait(true);
            _log?.Invoke("攒批窗：操作员已点「继续队列」续打本机打印队列。");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            QueueSummaryBlock.Text = "继续队列异常：" + exception.Message;
        }
        finally
        {
            _queueBusy = false;
        }

        await RefreshStackAsync().ConfigureAwait(true);
    }

    private void MoveSelectedQueue(int delta, bool toTop)
    {
        if (_configPath is null || _queueBusy || QueueList.SelectedItem is not QueueRow row) return;
        try
        {
            var snapshot = PrintQueueStore.Read(_configPath);
            var list = snapshot.Items.ToList();
            var index = list.FindIndex(b => b.Id == row.Item.Id);
            if (index < 0) return;
            var target = toTop ? 0 : Math.Max(0, index - 1);
            if (target == index) return;
            var batch = list[index];
            list.RemoveAt(index);
            list.Insert(target, batch);
            PrintQueueStore.Write(_configPath, list);
            _log?.Invoke(toTop ? $"攒批窗：打印列表批次 #{batch.Id} 已置顶。": $"攒批窗：打印列表批次 #{batch.Id} 已上移。");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            QueueSummaryBlock.Text = "调整打印列表顺序失败：" + exception.Message;
        }

        RefreshCoordinatorQueue();
    }

    private void OnQueueUpClick(object sender, RoutedEventArgs e) => MoveSelectedQueue(-1, toTop: false);

    private void OnQueueTopClick(object sender, RoutedEventArgs e) => MoveSelectedQueue(-1, toTop: true);

    private void OnQueueRemoveClick(object sender, RoutedEventArgs e)
    {
        if (_configPath is null || _queueBusy || QueueList.SelectedItem is not QueueRow row) return;
        try
        {
            if (PrintQueueStore.Remove(_configPath, row.Item.Id))
            {
                _log?.Invoke($"攒批窗：已从打印列表移出批次 #{row.Item.Id}。");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            QueueSummaryBlock.Text = "移出打印列表失败：" + exception.Message;
        }

        RefreshCoordinatorQueue();
    }

    public void ApplyCoordinatorSnapshot(DuplexStackSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        LastError = snapshot.Phase is StackRunPhase.Failed or StackRunPhase.Busy or StackRunPhase.Tainted ? snapshot.Error : null;
        ContinuePass2Button.IsEnabled = snapshot.Phase == StackRunPhase.AwaitingFlip && snapshot.LockHeld;
        CollectButton.IsEnabled = snapshot.Phase == StackRunPhase.AwaitingPickup && snapshot.LockHeld;
        AbandonStackButton.IsEnabled = _coordinator is not null && snapshot.Phase is StackRunPhase.AwaitingFlip or StackRunPhase.AwaitingPickup or StackRunPhase.Tainted;
        var stack = _coordinator?.Stack;
        var lines = stack is null ? string.Empty : Environment.NewLine + string.Join(Environment.NewLine, stack.DescribeLines(20));
        SummaryBlock.Text =
            $"阶段：{snapshot.Phase} · 批次 {snapshot.BatchId} · {snapshot.EntryCount} 单 / 在叠 {snapshot.PresentSheets} 张 / 原始 {snapshot.TotalSheets} 张 / 已取走 {snapshot.TakenSheets} 张"
            + $" · 容量 {snapshot.Capacity} · 锁 {(snapshot.LockHeld ? "持有": "未持有")} · 第 2 趟 {(snapshot.SecondPassCompleted ? "已完成": "未完成")}"
            + (snapshot.Error is null ? string.Empty : Environment.NewLine + snapshot.Error)
            + lines;
        Entries.Clear();
        Plans.Clear();
        ToggleTakenButton.Visibility = Visibility.Visible;
        if (stack is not null)
        {
            foreach (var entry in stack.Entries)
            {
                Entries.Add(new StackEntryRow(CoordinatorEntryInfo(entry)));
            }

            if (Entries.Count > 0)
            {
                EntryList.SelectedIndex = 0;
                ShowPlans(Entries[0]);
            }
        }
    }

    private static StackEntryInfo CoordinatorEntryInfo(DuplexStackEntry entry)
    {
        var plans = new List<StackFilePlanInfo>();
        for (var i = 0; i < entry.FilePlans.Count; i++)
        {
            var plan = entry.FilePlans[i];
            plans.Add(new StackFilePlanInfo
            {
                Label = plan.Label,
                Pages = plan.Pages.ToList(),
                Duplex = plan.Duplex,
                SecondRotate = plan.SecondRotate,
                Taken = entry.IsPlanTaken(i),
                SecondBlank = entry.PlanBlankSecond(i),
                SecondPages = entry.PlanSecondPages(i),
            });
        }

        return new StackEntryInfo
        {
            Seq = entry.Seq,
            Title = entry.Title,
            OrderNumber = entry.OrderNumber,
            State = entry.State,
            PageCount = entry.PageCount,
            SheetCount = entry.SheetCount,
            OriginalSheets = entry.OriginalSheetValue(),
            PresentSheets = entry.PresentSheetValue(),
            FilePlans = plans,
        };
    }

    private void OnPlanSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PlanList.SelectedItem is StackPlanRow row)
        {
            ToggleTakenButton.IsEnabled = _coordinator?.Stack is not null;
            ToggleTakenButton.Content = row.Plan.Taken ? "↩ 恢复该份未取走": "✓ 标记该份已取走（第 2 趟不再送）";
        }
        else
        {
            ToggleTakenButton.IsEnabled = false;
            ToggleTakenButton.Content = "标记选中份已取走";
        }
    }

    private void OnTogglePlanTakenClick(object sender, RoutedEventArgs e)
    {
        if (_coordinator?.Stack is not { } stack || EntryList.SelectedItem is not StackEntryRow entryRow || PlanList.SelectedItem is not StackPlanRow planRow)
        {
            return;
        }

        var index = -1;
        for (var i = 0; i < entryRow.Entry.FilePlans.Count; i++)
        {
            if (ReferenceEquals(entryRow.Entry.FilePlans[i], planRow.Plan)) { index = i; break; }
        }

        if (index < 0) return;
        var wantTaken = !planRow.Plan.Taken;
        var seq = entryRow.Entry.Seq;
        var result = stack.ToggleTaken(seq, index, wantTaken);
        if (!result.Ok)
        {
            SummaryBlock.Text = "标记取走失败：" + result.Reason;
            return;
        }

        try
        {
            DuplexStackStore.SaveManifestFile(_coordinator.ManifestPath, stack);
            _log?.Invoke($"攒批窗：第 {seq} 单第 {index + 1} 份已{(wantTaken ? "标记取走（第 2 趟不再送）": "恢复未取走")}。");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            SummaryBlock.Text = "保存纸叠清单失败：" + exception.Message;
        }

        ApplyCoordinatorSnapshot(_coordinator.CurrentSnapshot);
        if (EntryList.Items.Count > 0)
        {
            EntryList.SelectedIndex = Math.Clamp(seq - 1, 0, EntryList.Items.Count - 1);
            if (EntryList.SelectedItem is StackEntryRow row) ShowPlans(row);
            if (index < PlanList.Items.Count) PlanList.SelectedIndex = index;
        }
    }

    private async void OnContinuePass2Click(object sender, RoutedEventArgs e)
    {
        if (_coordinator is null) return;
        try
        {
            var gate = _gateProvider?.Invoke() ?? new PrintSafetyGate();
            if (gate.IsPhysical && gate.PhysicalAllowed)
            {
                var confirm = AppMessageBox.Show(
                    this,
                    $"将向打印机「{gate.PrinterName}」发送整叠第 2 趟（真实出纸）。\n\n请确认第 1 趟纸张已按翻纸要求放回纸盒并确认出纸槽可用。确定继续吗？",
                    "确认攒批第 2 趟",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (confirm != MessageBoxResult.Yes) return;
            }

            var snapshot = await _coordinator.ContinuePass2Async(gate).ConfigureAwait(true);
            ApplyCoordinatorSnapshot(snapshot);
            _log?.Invoke(snapshot.Phase == StackRunPhase.AwaitingPickup
                ? $"攒批窗：操作员显式点击继续第 2 趟完成（{snapshot.LastPass2Sides} 面）→ 等待确认取走整叠。"
                : $"攒批窗：继续第 2 趟未完成 phase={snapshot.Phase} error={snapshot.Error}");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SummaryBlock.Text = "继续第 2 趟异常：" + exception.Message;
        }
    }

    private async void OnCollectClick(object sender, RoutedEventArgs e)
    {
        if (_coordinator is null) return;
        try
        {
            var snapshot = await _coordinator.CollectAndReconcileAsync().ConfigureAwait(true);
            ApplyCoordinatorSnapshot(snapshot);
            _log?.Invoke(snapshot.Phase == StackRunPhase.Completed
                ? "攒批窗：操作员确认取走整叠 → 对账清空并释放出纸槽锁。"
                : $"攒批窗：确认取走未完成 phase={snapshot.Phase} error={snapshot.Error}");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SummaryBlock.Text = "确认取走异常：" + exception.Message;
        }
    }

    private async void OnAbandonStackClick(object sender, RoutedEventArgs e)
    {
        if (_coordinator is null) return;
        var confirm = AppMessageBox.Show(
            this,
            "确定要放弃当前整叠纸吗？\n\n放弃将清空纸叠清单、释放出纸槽锁，并对未完成对账的云端任务上报打印失败。此操作不可撤销。",
            "确认放弃整叠",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            var snapshot = await _coordinator.AbandonStackAsync("操作员在攒批窗放弃整叠").ConfigureAwait(true);
            ApplyCoordinatorSnapshot(snapshot);
            _log?.Invoke("攒批窗：操作员已放弃整叠并清空清单与出纸槽锁。");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            SummaryBlock.Text = "放弃整叠异常：" + exception.Message;
        }
    }

    private void OnStackWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_coordinator is null || _snapshot?.Phase != StackRunPhase.AwaitingFlip) return;
        var confirm = AppMessageBox.Show(
            this,
            $"当前纸叠还有 {_snapshot.PresentSheets} 张第 1 趟纸在等待翻纸打第 2 趟。\n\n关闭窗口不会丢弃纸叠清单，可随时点「攒批列表」重新打开继续第 2 趟。\n确定先隐藏关闭攒批窗吗？",
            "纸叠仍在等待第 2 趟",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information,
            MessageBoxResult.Yes);
        if (confirm != MessageBoxResult.Yes)
        {
            e.Cancel = true;
        }
    }

    public ObservableCollection<StackEntryRow> Entries { get; } = new();

    public ObservableCollection<StackPlanRow> Plans { get; } = new();

    public ObservableCollection<QueueRow> QueueItems { get; } = new();

    public StackInspectResult? Result { get; private set; }

    public QueueInspectResult? QueueResult { get; private set; }

    public string? LastError { get; private set; }

    public bool HasBatch => Result?.HasBatch ?? false;

    public int EntryCount => Entries.Count;

    public int QueueCount => QueueItems.Count;

    public string SummaryText => SummaryBlock.Text;

    public string QueueSummary => QueueSummaryBlock.Text;

    public string StatusText => SummaryBlock.Text;

    /// <summary>
    /// 经引擎读一次账本 + 打印队列；任何一边失败只在该栏显示人话，不弹异常。
    /// </summary>
    public async Task RefreshAsync(string? storeRoot = null, string? queueConfigPath = null)
    {
        if (_coordinator is not null)
        {
            await RefreshStackAsync().ConfigureAwait(true);
            return;
        }

        if (_gateway is null) return;
        try
        {
            var result = await _gateway.InspectStackAsync(storeRoot).ConfigureAwait(true);
            LastError = null;
            ApplyResult(result);
        }
        catch (Exception exception)
        {
            LastError = UiErrorText.Describe(exception);
            Result = null;
            Entries.Clear();
            Plans.Clear();
            SummaryBlock.Text = "读取攒批账本失败：" + LastError;
        }

        try
        {
            var queue = await _gateway.InspectQueueAsync(queueConfigPath).ConfigureAwait(true);
            ApplyQueueResult(queue);
        }
        catch (Exception exception)
        {
            QueueResult = null;
            QueueItems.Clear();
            QueueSummaryBlock.Text = "读取打印队列失败：" + UiErrorText.Describe(exception);
        }
    }

    /// <summary>把一条 stack.inspect 结果套到界面（自检也走这里，不另写一套映射）。</summary>
    public void ApplyResult(StackInspectResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        Result = result;
        Entries.Clear();
        Plans.Clear();

        if (!result.HasBatch)
        {
            SummaryBlock.Text = $"没有待第 2 趟的纸叠（读取 {result.StoreRoot}）。";
            EntryList.SelectedIndex = -1;
            return;
        }

        var warnings = new List<string>();
        if (result.Tainted)
        {
            warnings.Add("清单存疑：" + (string.IsNullOrWhiteSpace(result.TaintReason) ? "页序需人工核对": result.TaintReason));
        }

        if (result.Pass2Inflight)
        {
            warnings.Add("上次第 2 趟可能只打了一半 —— 绝不能整叠重打");
        }

        if (warnings.Count > 0)
        {
            warnings.Insert(0, "");
        }

        SummaryBlock.Text =
            $"批次 {result.BatchId}：{result.EntryCount} 单 / 在叠 {result.PresentSheetCount} 张"
            + $"（原始 {result.OriginalSheetCount}，已取走 {result.TakenSheetCount}）"
            + $" · 容量 {result.Capacity}，余 {result.Remaining}"
            + (string.IsNullOrEmpty(result.First) ? string.Empty : $" · first={result.First}")
            + (warnings.Count > 0 ? Environment.NewLine + string.Join("；", warnings) : string.Empty);

        foreach (var entry in result.Entries.OrderBy(e => e.Seq))
        {
            Entries.Add(new StackEntryRow(entry));
        }

        EntryList.SelectedIndex = Entries.Count > 0 ? 0 : -1;
        if (Entries.Count > 0)
        {
            ShowPlans(Entries[0]);
        }
    }

    /// <summary>把一条 queue.inspect 结果套到界面（自检也走这里）。</summary>
    public void ApplyQueueResult(QueueInspectResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        QueueResult = result;
        QueueItems.Clear();

        if (!result.Exists)
        {
            QueueSummaryBlock.Text = $"没有找到配置文件：{result.ConfigPath}";
            return;
        }

        if (!result.Readable)
        {
            QueueSummaryBlock.Text = "读取配置失败：" + (result.Error ?? "未知原因");
            return;
        }

        if (!result.HasQueue)
        {
            QueueSummaryBlock.Text =
                "打印队列为空（没有排队中的批次）" + $" · 攒批模式 {(result.StackMode ? "开": "关")}";
            return;
        }

        var files = result.Items.Sum(item => item.JobCount);
        var pages = result.Items.Sum(item => item.PageCount);
        QueueSummaryBlock.Text =
            $"{result.Count} 个批次在排队 · {files} 个文件 · 共 {pages} 页"
            + $" · 攒批模式 {(result.StackMode ? "开": "关")}"
            + (result.Truncated ? " · 已截断（超过 200 批）": string.Empty);

        var position = 0;
        foreach (var item in result.Items)
        {
            position++;
            QueueItems.Add(new QueueRow(position, item));
        }
    }

    /// <summary>自检用：按序号选中一单（会刷新右侧文件计划）。</summary>
    public void SelectEntry(int index)
    {
        if (index < 0 || index >= Entries.Count)
        {
            return;
        }

        EntryList.SelectedIndex = index;
        ShowPlans(Entries[index]);
    }

    private void ShowPlans(StackEntryRow row)
    {
        Plans.Clear();
        foreach (var plan in row.Entry.FilePlans)
        {
            Plans.Add(new StackPlanRow(plan));
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_coordinator is not null) await RefreshStackAsync().ConfigureAwait(true);
        else await RefreshAsync().ConfigureAwait(true);
    }

    private void OnEntrySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EntryList.SelectedItem is StackEntryRow row)
        {
            ShowPlans(row);
        }
    }
}

/// <summary>队列里一批的显示行。</summary>
public sealed class QueueRow
{
    public QueueRow(int position, QueueItemInfo item)
    {
        Position = position;
        Item = item;
    }

    public int Position { get; }

    public QueueItemInfo Item { get; }

    public string PositionText => Position.ToString();

    public string SourceText => string.IsNullOrWhiteSpace(Item.Tab) ? "—": Item.Tab;

    public string JobsText
    {
        get
        {
            var labels = Item.Jobs
                .Select(job => string.IsNullOrWhiteSpace(job.Label) ? "（未命名）": job.Label)
                .ToList();
            if (labels.Count == 0)
            {
                return "—";
            }

            var head = string.Join("、", labels.Take(3));
            return labels.Count > 3 ? $"{head}…（{labels.Count} 个）": head;
        }
    }

    public string PagesText => Item.PageCount.ToString();

    public string StatusText => Item.Resume ? "待操作员点「继续队列」": "排队中（前面打完自动接上）";
}

/// <summary>一单的显示行（把 Python 状态码翻成人话；不参与任何计算）。</summary>
public sealed class StackEntryRow
{
    public StackEntryRow(StackEntryInfo entry)
    {
        Entry = entry;
    }

    public StackEntryInfo Entry { get; }

    public string SeqText => Entry.Seq.ToString();

    public string OrderText => string.IsNullOrWhiteSpace(Entry.OrderNumber) ? "—": Entry.OrderNumber;

    public string Title => string.IsNullOrWhiteSpace(Entry.Title) ? "（未命名）": Entry.Title;

    public string StateText => Entry.State switch
    {
        "pass1_done" => "第 1 趟已完成",
        "pass1_printing" => "第 1 趟打印中（崩溃存疑）",
        "pass1_failed" => "第 1 趟失败（存疑）",
        _ => Entry.State,
    };

    public string SheetsText => $"{Entry.PresentSheets}/{Entry.OriginalSheets}";
}

/// <summary>一份文件计划的显示行。</summary>
public sealed class StackPlanRow
{
    public StackPlanRow(StackFilePlanInfo plan)
    {
        Plan = plan;
    }

    public StackFilePlanInfo Plan { get; }

    public string Label => string.IsNullOrWhiteSpace(Plan.Label) ? "（未命名）": Plan.Label;

    public string PagesText => Plan.Pages.Count == 0 ? "—": string.Join(",", Plan.Pages);

    public string DuplexText => Plan.Duplex ? "双面": "单面";

    public string SecondText
    {
        get
        {
            if (Plan.Taken)
            {
                return "已取走（不再送）";
            }

            if (Plan.SecondBlank)
            {
                return "全空白（可整份取走）";
            }

            var slots = Plan.SecondPages.Count == 0
                ? "—"
                : string.Join(",", Plan.SecondPages.Select(page => page?.ToString() ?? "空"));
            return slots + (Plan.SecondRotate == true ? " · 转180°": string.Empty);
        }
    }
}
