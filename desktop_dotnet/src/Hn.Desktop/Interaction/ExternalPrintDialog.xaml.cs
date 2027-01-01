using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Hn.PrintWatch;

namespace Hn.Desktop.Interaction;

/// <summary>外部打印账本一行（带账本索引，供补录页数写回）。</summary>
public sealed record ExternalPrintRow(int Index, ExternalPrintRecord Record)
{
    public string TimeText
    {
        get
        {
            if (Record.Submitted > 0)
            {
                try
                {
                    return DateTimeOffset.FromUnixTimeSeconds(Record.Submitted).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }
                catch (ArgumentOutOfRangeException) { }
            }

            return string.IsNullOrWhiteSpace(Record.DetectedAt) ? "—": Record.DetectedAt;
        }
    }

    public string PrinterText => string.IsNullOrWhiteSpace(Record.Printer) ? "—": Record.Printer;
    public string DocumentText => string.IsNullOrWhiteSpace(Record.Document) ? "（未命名）": Record.Document;
    public string PagesText => Record.Pages > 0
        ? $"{Record.Pages} 页" + (Record.PagesSource == ExternalPrintConstants.SourceConfirmed ? "（已确认）": "")
        : "0 页（待补录）";
    public string DuplexText => Record.Duplex switch
    {
        ExternalPrintConstants.DuplexOn => "双面",
        ExternalPrintConstants.DuplexOff => "单面",
        _ => "未知",
    };
    public string CopiesText => Record.Copies.ToString(CultureInfo.InvariantCulture);
    public string StatusText => (Record.Status, Record.ManualStatus) switch
    {
        (_, "sent") => "人工已发送",
        (_, "pending") => "人工待发送",
        (_, "failed") => "人工失败",
        (_, "cancelled") => "人工取消",
        (ExternalPrintConstants.StatusNew, _) => "待确认",
        ("confirmed", _) => "已确认",
        ("ignored", _) => "已忽略",
        _ => Record.Status,
    };
}

/// <summary>
/// D-7 外部打印账本窗（Hn.PrintWatch 只读轮询已落盘 external_prints.json）：
///   · 展示外部打印记录（时间/打印机/文档/页数/双面/份数/状态）；
///   · 对 0 页机型（如 LaserJet 1020）补录页数：写回 ExternalPrintStore.SetPages（来源标 confirmed）；
///   · 导出 CSV（UTF-8 BOM，Excel 可直接打开）；本窗不轮询、不打印。
/// </summary>
public partial class ExternalPrintDialog : Window
{
    private readonly ExternalPrintStore _store;

    public ExternalPrintDialog(MainWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _store = new ExternalPrintStore(Path.Combine(window.SprintDataDirectory, "external_prints.json"));
        InitializeComponent();
        RefreshRows();
    }

    private void RefreshRows(int? selectIndex = null)
    {
        IReadOnlyList<ExternalPrintRecord> records;
        try
        {
            records = _store.Load(force: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            LedgerGrid.ItemsSource = Array.Empty<ExternalPrintRow>();
            SummaryText.Text = "读取外部打印账本失败：" + exception.Message;
            return;
        }

        var rows = records.Select((record, index) => new ExternalPrintRow(index, record)).ToList();
        LedgerGrid.ItemsSource = rows;
        if (rows.Count > 0)
        {
            LedgerGrid.SelectedIndex = selectIndex is int wanted ? Math.Clamp(wanted, 0, rows.Count - 1) : 0;
        }

        var pendingPages = rows.Count(r => r.Record.Pages <= 0);
        SummaryText.Text = rows.Count == 0
            ? "外部打印账本为空（尚无绕过本工具的外部打印记录）。"
            : $"共 {rows.Count} 条外部打印记录；其中 {pendingPages} 条页数为 0（需补录后才能准确计费）。";
        ExportButton.IsEnabled = rows.Count > 0;
        UpdateSavePagesEnabled();
    }

    private void UpdateSavePagesEnabled()
    {
        var selected = LedgerGrid.SelectedItem as ExternalPrintRow;
        var has = selected is not null;
        SavePagesButton.IsEnabled = has;
        if (ConfirmRecordButton is not null) ConfirmRecordButton.IsEnabled = has;
        if (IgnoreRecordButton is not null) IgnoreRecordButton.IsEnabled = has;
        if (ClearLedgerButton is not null) ClearLedgerButton.IsEnabled = LedgerGrid.Items.Count > 0;
        if (selected is { Record.Pages: > 0 })
        {
            PagesBox.Text = selected.Record.Pages.ToString(CultureInfo.InvariantCulture);
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSavePagesEnabled();

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        RefreshRows();
        StatusText.Text = "已重新读取 external_prints.json。";
    }

    private void OnSavePagesClick(object sender, RoutedEventArgs e)
    {
        if (LedgerGrid.SelectedItem is not ExternalPrintRow row)
        {
            StatusText.Text = "请先在列表中选择一条记录。";
            return;
        }

        if (!int.TryParse((PagesBox.Text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pages) || pages is < 1 or > 100000)
        {
            StatusText.Text = "页数必须是 1–100000 的整数。";
            return;
        }

        var updated = _store.SetPages(row.Index, pages);
        if (updated is null)
        {
            StatusText.Text = "保存失败：记录已不存在（可能账本被刷新），请点「刷新」后重试。";
            RefreshRows();
            return;
        }

        RefreshRows(row.Index);
        StatusText.Text = $"已为「{updated.Document}」补录 {pages} 页（来源：已确认）。";
    }

    private void OnConfirmRecordClick(object sender, RoutedEventArgs e)
    {
        if (LedgerGrid.SelectedItem is not ExternalPrintRow row) return;
        var updated = _store.SetStatus(row.Index, "confirmed");
        if (updated is null) { RefreshRows(); return; }
        RefreshRows(row.Index);
        StatusText.Text = $"已将「{updated.Document}」标记为已确认（纳入结算统计）。";
    }

    private void OnIgnoreRecordClick(object sender, RoutedEventArgs e)
    {
        if (LedgerGrid.SelectedItem is not ExternalPrintRow row) return;
        var updated = _store.SetStatus(row.Index, "ignored");
        if (updated is null) { RefreshRows(); return; }
        RefreshRows(row.Index);
        StatusText.Text = $"已将「{updated.Document}」标记为已忽略（不计入结算统计）。";
    }

    private void OnClearLedgerClick(object sender, RoutedEventArgs e)
    {
        var confirm = AppMessageBox.Show(this, "确定要清空全部外部打印账本记录吗？此操作不可撤销。", "清空外部打印账本", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;
        _store.Clear();
        RefreshRows();
        StatusText.Text = "已清空外部打印账本。";
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (LedgerGrid.ItemsSource is not IEnumerable<ExternalPrintRow> rows)
        {
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "导出外部打印账本 CSV",
            Filter = "CSV 文件 (*.csv)|*.csv",
            FileName = $"外部打印账本_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var csv = new StringBuilder();
            csv.AppendLine("时间,打印机,文档,页数,页数来源,双面,份数,状态,人工状态,人工归属");
            foreach (var row in rows)
            {
                var r = row.Record;
                csv.AppendLine(string.Join(",", new[]
                {
                    Csv(row.TimeText), Csv(row.PrinterText), Csv(row.DocumentText), r.Pages.ToString(CultureInfo.InvariantCulture),
                    Csv(r.PagesSource), Csv(row.DuplexText), r.Copies.ToString(CultureInfo.InvariantCulture), Csv(r.Status),
                    Csv(r.ManualStatus), Csv(r.ManualOwner),
                }));
            }

            File.WriteAllText(dialog.FileName, csv.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            StatusText.Text = $"已导出 {((List<ExternalPrintRow>)rows).Count} 条记录到：{dialog.FileName}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            StatusText.Text = "导出失败：" + exception.Message;
        }
    }

    private static string Csv(string? value)
    {
        var text = value ?? "";
        return text.Contains(',') || text.Contains('"') || text.Contains('\n') || text.Contains('\r')
            ? "\"" + text.Replace("\"", "\"\"") + "\""
            : text;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
