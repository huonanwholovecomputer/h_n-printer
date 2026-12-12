using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Hn.Desktop.Engine;
using Hn.Engine.Client;

namespace Hn.Desktop.Interaction;

/// <summary>
/// 攒批窗（**只读**）：显示「还欠第 2 趟」的那一叠纸。
///
/// 数据只来自引擎 <c>stack.inspect</c>（Python `duplex_stack` 账本）；本窗不打印、不改账本、
/// 不写配置，也不自己算张数/页序。真正的第 2 趟仍由人在机器前确认，程序不会自动补打。
/// </summary>
public partial class StackWindow : Window
{
    private readonly EngineGateway _gateway;

    public StackWindow(EngineGateway gateway)
    {
        _gateway = gateway ?? throw new ArgumentNullException(nameof(gateway));
        InitializeComponent();
        EntryList.ItemsSource = Entries;
        PlanList.ItemsSource = Plans;
        Loaded += async (_, _) => await RefreshAsync().ConfigureAwait(true);
    }

    public ObservableCollection<StackEntryRow> Entries { get; } = new();

    public ObservableCollection<StackPlanRow> Plans { get; } = new();

    public StackInspectResult? Result { get; private set; }

    public string? LastError { get; private set; }

    public bool HasBatch => Result?.HasBatch ?? false;

    public int EntryCount => Entries.Count;

    public string SummaryText => SummaryBlock.Text;

    public string StatusText => SummaryBlock.Text;

    /// <summary>经引擎读一次账本；读失败只显示人话，不弹异常。</summary>
    public async Task RefreshAsync(string? storeRoot = null)
    {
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
        await RefreshAsync().ConfigureAwait(true);
    }

    private void OnEntrySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EntryList.SelectedItem is StackEntryRow row)
        {
            ShowPlans(row);
        }
    }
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
