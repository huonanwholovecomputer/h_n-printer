using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Hn.Desktop.Engine;
using Hn.Desktop.ViewModels;
using Hn.Engine.Client;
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

    public StackWindow(EngineGateway gateway)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        InitializeComponent();
        EntryList.ItemsSource = Entries;
        PlanList.ItemsSource = Plans;
        QueueList.ItemsSource = QueueItems;
        Loaded += async (_, _) => await RefreshAsync().ConfigureAwait(true);
    }

    /// <summary>可操作攒批窗：读/续打/继续第 2 趟/确认取走对账全部落到 DuplexStackCoordinator（无自动第 2 趟）。</summary>
    public StackWindow(DuplexStackCoordinator coordinator, Func<PrintSafetyGate>? gateProvider = null, Action<string>? log = null)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _gateProvider = gateProvider;
        _log = log;
        InitializeComponent();
        Title = "攒批窗（整叠操作；第 2 趟仅由操作员点击）";
        HeaderText.Text = "攒批模式 · 整叠操作（复用 DuplexStack 落盘清单）";
        ReloadButton.Visibility = Visibility.Visible;
        ContinuePass2Button.Visibility = Visibility.Visible;
        CollectButton.Visibility = Visibility.Visible;
        EntryList.ItemsSource = Entries;
        PlanList.ItemsSource = Plans;
        QueueList.ItemsSource = QueueItems;
        Loaded += async (_, _) => await RefreshStackAsync().ConfigureAwait(true);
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
        await Task.CompletedTask;
    }

    public void ApplyCoordinatorSnapshot(DuplexStackSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        LastError = snapshot.Phase is StackRunPhase.Failed or StackRunPhase.Busy or StackRunPhase.Tainted ? snapshot.Error : null;
        ContinuePass2Button.IsEnabled = snapshot.Phase == StackRunPhase.AwaitingFlip && snapshot.LockHeld;
        CollectButton.IsEnabled = snapshot.Phase == StackRunPhase.AwaitingPickup && snapshot.LockHeld;
        var stack = _coordinator?.Stack;
        var lines = stack is null ? string.Empty : Environment.NewLine + string.Join(Environment.NewLine, stack.DescribeLines(20));
        SummaryBlock.Text =
            $"阶段：{snapshot.Phase} · 批次 {snapshot.BatchId} · {snapshot.EntryCount} 单 / 在叠 {snapshot.PresentSheets} 张 / 原始 {snapshot.TotalSheets} 张 / 已取走 {snapshot.TakenSheets} 张"
            + $" · 容量 {snapshot.Capacity} · 锁 {(snapshot.LockHeld ? "持有" : "未持有")} · 第 2 趟 {(snapshot.SecondPassCompleted ? "已完成" : "未完成")}"
            + (snapshot.Error is null ? string.Empty : Environment.NewLine + "⚠ " + snapshot.Error)
            + lines;
        Entries.Clear();
        Plans.Clear();
    }

    private async void OnContinuePass2Click(object sender, RoutedEventArgs e)
    {
        if (_coordinator is null) return;
        try
        {
            var gate = _gateProvider?.Invoke() ?? new PrintSafetyGate();
            if (gate.IsPhysical && gate.PhysicalAllowed)
            {
                var confirm = MessageBox.Show(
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
            warnings.Add("清单存疑：" + (string.IsNullOrWhiteSpace(result.TaintReason) ? "页序需人工核对" : result.TaintReason));
        }

        if (result.Pass2Inflight)
        {
            warnings.Add("上次第 2 趟可能只打了一半 —— 绝不能整叠重打");
        }

        if (warnings.Count > 0)
        {
            warnings.Insert(0, "⚠");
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
                "打印队列为空（没有排队中的批次）" + $" · 攒批模式 {(result.StackMode ? "开" : "关")}";
            return;
        }

        var files = result.Items.Sum(item => item.JobCount);
        var pages = result.Items.Sum(item => item.PageCount);
        QueueSummaryBlock.Text =
            $"{result.Count} 个批次在排队 · {files} 个文件 · 共 {pages} 页"
            + $" · 攒批模式 {(result.StackMode ? "开" : "关")}"
            + (result.Truncated ? " · 已截断（超过 200 批）" : string.Empty);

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

    public string SourceText => string.IsNullOrWhiteSpace(Item.Tab) ? "—" : Item.Tab;

    public string JobsText
    {
        get
        {
            var labels = Item.Jobs
                .Select(job => string.IsNullOrWhiteSpace(job.Label) ? "（未命名）" : job.Label)
                .ToList();
            if (labels.Count == 0)
            {
                return "—";
            }

            var head = string.Join("、", labels.Take(3));
            return labels.Count > 3 ? $"{head}…（{labels.Count} 个）" : head;
        }
    }

    public string PagesText => Item.PageCount.ToString();

    public string StatusText => Item.Resume ? "待操作员点「继续队列」" : "排队中（前面打完自动接上）";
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

    public string OrderText => string.IsNullOrWhiteSpace(Entry.OrderNumber) ? "—" : Entry.OrderNumber;

    public string Title => string.IsNullOrWhiteSpace(Entry.Title) ? "（未命名）" : Entry.Title;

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

    public string Label => string.IsNullOrWhiteSpace(Plan.Label) ? "（未命名）" : Plan.Label;

    public string PagesText => Plan.Pages.Count == 0 ? "—" : string.Join(",", Plan.Pages);

    public string DuplexText => Plan.Duplex ? "双面" : "单面";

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
            return slots + (Plan.SecondRotate == true ? " · 转180°" : string.Empty);
        }
    }
}
