using System.IO;
using System.Windows;
using System.Windows.Controls;
using Hn.Desktop.Cloud;
using Hn.Desktop.Diagnostics;
using Hn.Persistence;

namespace Hn.Desktop.Interaction;

/// <summary>补救台账一行（只读展示，带记录 id 供操作）。</summary>
public sealed record RemedyRow(DuplexRemedyRecord Record)
{
    public string OrderText => DuplexRemedyLedger.OrderText(Record);
    public string CreatedAt => string.IsNullOrWhiteSpace(Record.CreatedAt) ? "—" : Record.CreatedAt;
    public string StageText => DuplexRemedyLedger.StageLabel(Record);
    public string PrinterText => string.IsNullOrWhiteSpace(Record.Printer) ? "（未记录打印机）" : Record.Printer;
    public string SummaryText => DuplexRemedyLedger.SummaryLine(Record);
}

/// <summary>
/// D-6 半成品补救窗（硬规矩 13）：
///   · 列出补救台账待处理批次（订单号/时间/阶段/打印机/纸张与原因）；
///   · 「仅补打第 2 趟」复用 RemedyReprintCommand（win-gdi 真实出纸，必须记录内有打印队列名且阶段允许），
///     成功 Resolve 后才由 RemedyCloudOutcome 报 print_success；
///   · 「作废…」走 RemedyCloudOutcome.AbandonAndReportAsync（标 abandoned、删半成品快照 PDF、报 print_fail）；
///   · 「整单重打」当前如实提示需回原标签页重新打印（C# 未实现由台账快照重建整单打印）。
/// </summary>
public partial class DuplexRemedyDialog : Window
{
    private readonly MainWindow _window;
    private readonly string _stateDir;
    private bool _busy;

    public DuplexRemedyDialog(MainWindow window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _stateDir = window.SprintDataDirectory;
        InitializeComponent();
        RefreshRows();
    }

    private DuplexRemedyLedger Ledger => DuplexRemedyLedger.ForConfigDirectory(_stateDir);

    private void RefreshRows(string? selectId = null)
    {
        IReadOnlyList<DuplexRemedyRecord> records;
        try
        {
            records = Ledger.Pending();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            RemedyGrid.ItemsSource = Array.Empty<RemedyRow>();
            SummaryText.Text = "读取补救台账失败：" + exception.Message;
            UpdateButtons();
            return;
        }

        var rows = records.Select(record => new RemedyRow(record)).ToList();
        RemedyGrid.ItemsSource = rows;
        if (rows.Count > 0)
        {
            var index = selectId is null ? 0 : Math.Max(0, rows.FindIndex(r => r.Record.Id == selectId));
            RemedyGrid.SelectedIndex = index;
        }

        SummaryText.Text = rows.Count == 0
            ? "✅ 没有待补救批次。"
            : $"⚠ 有 {rows.Count} 个批次待补救（其中可仅补打第 2 趟 {rows.Count(r => CanSecondPass(r.Record))} 条）。";
        UpdateButtons();
        UpdateDetail();
    }

    private static bool CanSecondPass(DuplexRemedyRecord record)
    {
        if (!string.Equals(record.State, DuplexRemedyLedger.StatePending, StringComparison.Ordinal)) return false;
        if (!string.Equals(record.Stage, DuplexRemedyLedger.StagePass1Done, StringComparison.Ordinal)) return false;
        var build = DuplexRemedyLedger.BuildPlan(record);
        return build.CanReprintSecondPassOnly;
    }

    private void UpdateButtons()
    {
        var row = RemedyGrid.SelectedItem as RemedyRow;
        var record = row?.Record;
        var enabled = !_busy && record is not null;
        ReprintSecondButton.IsEnabled = enabled && record is not null && CanSecondPass(record);
        AbandonButton.IsEnabled = enabled && record is not null && string.Equals(record.State, DuplexRemedyLedger.StatePending, StringComparison.Ordinal);
        WholeReprintButton.IsEnabled = enabled;
        RefreshButton.IsEnabled = !_busy;
    }

    private void UpdateDetail()
    {
        if (RemedyGrid.SelectedItem is not RemedyRow row)
        {
            DetailText.Text = "选择一条待补救记录查看详情。";
            return;
        }

        var r = row.Record;
        var items = r.Items.Count > 0
            ? "文件：" + string.Join("、", r.Items.Select(i => $"{i.DisplayName}×{i.Copies}"))
            : "文件：（记录未含快照项）";
        var error = string.IsNullOrWhiteSpace(r.LastError) ? "" : $"　最后错误：{r.LastError}";
        DetailText.Text = $"记录 {r.Id} · 状态 {r.State} · 阶段 {DuplexRemedyLedger.StageLabel(r)} · 打印队列 {(string.IsNullOrWhiteSpace(r.Printer) ? "未记录" : r.Printer)} · "
                          + $"纸张 {r.SheetCount} 张 / {r.TotalSides} 面 · 尝试 {r.Attempts} 次\n{items}\n原因：{(string.IsNullOrWhiteSpace(r.Reason) ? "—" : r.Reason)}{error}";
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateButtons();
        UpdateDetail();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshRows((RemedyGrid.SelectedItem as RemedyRow)?.Record.Id);
        StatusText.Text = "已重新读取补救台账。";
    }

    private async void OnReprintSecondClick(object sender, RoutedEventArgs e)
    {
        if (RemedyGrid.SelectedItem is not RemedyRow row || _busy) return;
        var record = row.Record;
        if (!CanSecondPass(record))
        {
            StatusText.Text = $"该记录阶段（{DuplexRemedyLedger.StageLabel(record)}）不能仅补打第 2 趟；需整单重打或作废。";
            return;
        }

        if (string.IsNullOrWhiteSpace(record.Printer))
        {
            StatusText.Text = "该补救记录未保存打印队列名，无法补打第 2 趟（请作废或回原标签页整单重打）。";
            return;
        }

        var plan = DuplexRemedyLedger.BuildPlan(record);
        var slots = plan.Plan?.SecondPass.Count ?? 0;
        var confirm = MessageBox.Show(
            this,
            $"将向打印机「{record.Printer}」真实发送补救第 2 趟：\n\n订单：{DuplexRemedyLedger.OrderText(record)}\n"
            + $"槽位（面）：{slots}\n\n请确认打印机已装好第 1 趟取出的纸张且队列空闲。确定补打吗？",
            "确认仅补打第 2 趟",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        _busy = true;
        UpdateButtons();
        StatusText.Text = $"正在向「{record.Printer}」补打第 2 趟…";
        var id = record.Id;
        var printer = record.Printer;
        var exitCode = -1;
        var output = "";
        try
        {
            var result = await Task.Run(() =>
            {
                using var writer = new StringWriter();
                var code = RemedyReprintCommand.Run(new[]
                {
                    "--reprint-remedy", _stateDir,
                    "--remedy-id", id,
                    "--printer", printer,
                    "--printer-backend", "win-gdi",
                }, writer);
                return (code, writer.ToString());
            }).ConfigureAwait(true);
            exitCode = result.Item1;
            output = result.Item2;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            output = "补打异常：" + exception.Message;
        }
        finally
        {
            _busy = false;
        }

        RefreshRows(id);
        var tail = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
        if (exitCode == 0)
        {
            StatusText.Text = "✅ 第 2 趟补打成功：补救记录已 resolved" + (tail.Length > 0 ? $"（{tail}）" : "。");
            _window.PushLog($"🩹 补救补打第 2 趟成功：{DuplexRemedyLedger.OrderText(record)}（{id}）→ {printer}");
        }
        else
        {
            StatusText.Text = "❌ 第 2 趟补打失败（记录保留待补救）：" + (tail.Length > 0 ? tail : output);
            _window.PushLog($"🩹 补救补打第 2 趟失败：{id} → {tail}");
            MessageBox.Show(this, "补打失败，记录仍保持待补救状态：\n\n" + (output.Length > 3000 ? output[..3000] : output),
                "半成品补救", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnWholeReprintClick(object sender, RoutedEventArgs e)
    {
        if (RemedyGrid.SelectedItem is not RemedyRow row) return;
        StatusText.Text = "整单重打需回到原标签页重新打印整个订单；当前补救窗支持「仅补打第 2 趟」或「作废」。";
        MessageBox.Show(
            this,
            $"记录 {row.Record.Id}（{DuplexRemedyLedger.OrderText(row.Record)}）的整单重打需要回到原标签页重新打印整个订单。\n\n"
            + "本窗目前支持：\n· 仅补打第 2 趟（阶段为第 1 趟已出纸时，真实出纸）\n· 作废（标 abandoned，必要时上报 print_fail）",
            "整单重打",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private async void OnAbandonClick(object sender, RoutedEventArgs e)
    {
        if (RemedyGrid.SelectedItem is not RemedyRow row || _busy) return;
        var record = row.Record;
        var confirm = MessageBox.Show(
            this,
            $"确定作废这条补救记录吗？\n\n订单：{DuplexRemedyLedger.OrderText(record)}\n记录：{record.Id}\n\n"
            + "作废会把记录标为 abandoned 并删除台账内半成品快照 PDF；若记录关联云端任务，将按规则上报 print_fail。此操作不可撤销。",
            "作废补救记录",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        _busy = true;
        UpdateButtons();
        try
        {
            var saved = await RemedyCloudOutcome.AbandonAndReportAsync(_stateDir, record.Id, "操作员在补救窗显式作废").ConfigureAwait(true);
            if (saved is null)
            {
                StatusText.Text = "作废失败：记录不存在或已被处理。";
            }
            else
            {
                StatusText.Text = $"🚫 已作废：{DuplexRemedyLedger.OrderText(record)}（state={saved.State}）。";
                _window.PushLog($"🩹 补救记录已由操作员作废：{record.Id}（{DuplexRemedyLedger.OrderText(record)}）。");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            StatusText.Text = "作废失败：" + exception.Message;
        }
        finally
        {
            _busy = false;
        }

        RefreshRows();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
