using System.IO;
using System.Windows;
using System.Windows.Controls;
using Hn.Desktop.Cloud;
using Hn.Desktop.Diagnostics;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop.Interaction;

/// <summary>补救台账一行（对齐 Python DuplexRemedyDialog 4 列：时间 / 状态 / 张数 / 订单）。</summary>
public sealed record RemedyRow(DuplexRemedyRecord Record)
{
    public string OrderText => DuplexRemedyLedger.OrderText(Record);
    public string CreatedAt => string.IsNullOrWhiteSpace(Record.CreatedAt) ? "—": Record.CreatedAt;
    public string CreatedAtShort => CreatedAt.Length >= 16 ? CreatedAt[5..16] : CreatedAt;
    public string StageText => DuplexRemedyLedger.StageLabel(Record);
    public string SheetsText => Record.SheetCount > 0 ? $"{Record.SheetCount} 张": "—";
    public string PrinterText => string.IsNullOrWhiteSpace(Record.Printer) ? "（未记录打印机）": Record.Printer;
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

    private string _statusMessage = "";

    private void SetStatus(string message)
    {
        _statusMessage = message;
        if (RemedyGrid.SelectedItem is null && !string.IsNullOrWhiteSpace(message))
        {
            DetailText.Text = message;
        }
        else if (!string.IsNullOrWhiteSpace(message))
        {
            UpdateDetail();
            DetailText.Text = message + "\n\n" + DetailText.Text;
        }
    }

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
            DetailText.Text = "读取补救台账失败：" + exception.Message;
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
    }

    private void UpdateDetail()
    {
        if (RemedyGrid.Items.Count == 0)
        {
            DetailText.Text = string.IsNullOrWhiteSpace(_statusMessage)
                ? "没有待补救的半成品批次。"
                : _statusMessage + "\n\n没有待补救的半成品批次。";
            return;
        }

        if (RemedyGrid.SelectedItem is not RemedyRow row)
        {
            DetailText.Text = "选中左侧一条记录，这里会显示两趟页序与处理步骤。";
            return;
        }

        var r = row.Record;
        var items = r.Items.Count > 0
            ? "文件：" + string.Join("、", r.Items.Select(i => $"{i.DisplayName}×{i.Copies}"))
            : "文件：（记录未含快照项）";
        var error = string.IsNullOrWhiteSpace(r.LastError) ? "": $"\n最后错误：{r.LastError}";
        DetailText.Text = $"订单：{DuplexRemedyLedger.OrderText(r)}\n"
                          + $"记录：{r.Id}\n"
                          + $"状态：{r.State} · 阶段：{DuplexRemedyLedger.StageLabel(r)}\n"
                          + $"打印队列：{(string.IsNullOrWhiteSpace(r.Printer) ? "未记录": r.Printer)}\n"
                          + $"纸张：{r.SheetCount} 张 / {r.TotalSides} 面 · 尝试：{r.Attempts} 次\n"
                          + $"{items}\n"
                          + $"原因：{(string.IsNullOrWhiteSpace(r.Reason) ? "—": r.Reason)}{error}";
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateButtons();
        UpdateDetail();
    }

    private async void OnReprintSecondClick(object sender, RoutedEventArgs e)
    {
        if (RemedyGrid.SelectedItem is not RemedyRow row || _busy) return;
        var record = row.Record;
        if (!CanSecondPass(record))
        {
            SetStatus($"该记录阶段（{DuplexRemedyLedger.StageLabel(record)}）不能仅补打第 2 趟；需整单重打或作废。");
            return;
        }

        if (string.IsNullOrWhiteSpace(record.Printer))
        {
            SetStatus("该补救记录未保存打印队列名，无法补打第 2 趟（请作废或回原标签页整单重打）。");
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
        SetStatus($"正在向「{record.Printer}」补打第 2 趟…");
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
            _window.ClearRemedyPendingForRecord(id);
            SetStatus("第 2 趟补打成功：补救记录已 resolved" + (tail.Length > 0 ? $"（{tail}）": "。"));
            _window.PushLog($"补救补打第 2 趟成功：{DuplexRemedyLedger.OrderText(record)}（{id}）→ {printer}");
        }
        else
        {
            SetStatus("第 2 趟补打失败（记录保留待补救）：" + (tail.Length > 0 ? tail : output));
            _window.PushLog($"补救补打第 2 趟失败：{id} → {tail}");
            MessageBox.Show(this, "补打失败，记录仍保持待补救状态：\n\n" + (output.Length > 3000 ? output[..3000] : output),
                "半成品补救", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnWholeReprintClick(object sender, RoutedEventArgs e)
    {
        if (RemedyGrid.SelectedItem is not RemedyRow row || _busy) return;
        var record = row.Record;
        if (!string.Equals(record.State, DuplexRemedyLedger.StatePending, StringComparison.Ordinal)) return;
        if (string.IsNullOrWhiteSpace(record.Printer))
        {
            SetStatus("该补救记录未保存打印队列名，无法整单重打。");
            return;
        }

        var build = DuplexRemedyLedger.BuildPlan(record);
        if (!build.Success || build.Plan is null || build.Plan.FirstPass.Count == 0 || build.Plan.SecondPass.Count == 0)
        {
            SetStatus("整单重打无法重建两趟页序：" + (build.Error ?? "记录缺少页序计划"));
            return;
        }

        var pdfPath = record.Pdf;
        if (string.IsNullOrWhiteSpace(pdfPath) || !File.Exists(pdfPath) || !IsInsideDirectory(pdfPath, Ledger.PdfDirectory))
        {
            SetStatus("补救记录的 PDF 快照不存在或不在台账快照目录内，无法整单重打（仅可作废）。");
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"将从头重打这一整单（第 1 趟 + 操作员翻纸 + 第 2 趟），向打印机「{record.Printer}」真实出纸：\n\n"
            + $"订单：{DuplexRemedyLedger.OrderText(record)}\n"
            + $"第 1 趟面数：{build.Plan.FirstPass.Count}　第 2 趟面数：{build.Plan.SecondPass.Count}\n\n"
            + "请确认出纸槽已清空、纸盒装好纸张。确定开始整单重打吗？",
            "确认整单重打（第 1 趟）",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        _busy = true;
        UpdateButtons();
        var id = record.Id;
        try
        {
            SetStatus($"正在整单重打第 1 趟（{record.Printer}）…");
            var first = await Task.Run(() => PrintRemedyPass(record, id, secondPass: false)).ConfigureAwait(true);
            if (!first.Ok)
            {
                SetStatus("整单重打第 1 趟失败（记录保持待补救）。");
                _window.PushLog($"补救整单重打第 1 趟失败：{id}");
                MessageBox.Show(this, "整单重打第 1 趟失败：\n\n" + first.Output, "半成品补救", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 第 1 趟已从头重新打出：记录阶段回到 pass1_done；若操作员稍后取消翻纸，仍可再用「仅补打第 2 趟」。
            Ledger.Update(id, r =>
            {
                r.Stage = DuplexRemedyLedger.StagePass1Done;
                r.LastError = "";
            });
            RefreshRows(id);
            SetStatus("第 1 趟已重新打完：等待操作员翻纸确认后继续第 2 趟。");
            var flip = MessageBox.Show(
                this,
                $"第 1 趟已重新打完（{build.Plan.FirstPass.Count} 面，打印机「{record.Printer}」）。\n\n"
                + "请等纸出完，按手动双面要求把纸翻面/调序后放回纸盒，然后点「是」继续第 2 趟。\n"
                + "点「否」暂停：记录保持待补救（已回到第 1 趟已出纸，可稍后点「仅补打第 2 趟」）。",
                "确认整单重打（第 2 趟）",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (flip != MessageBoxResult.Yes)
            {
                SetStatus("整单重打已暂停在第 1 趟后：纸已出，记录已回到第 1 趟已出纸（可稍后仅补打第 2 趟）。");
                _window.PushLog($"补救整单重打暂停于翻纸前：{id}");
                return;
            }

            SetStatus($"正在整单重打第 2 趟（{record.Printer}）…");
            var second = await Task.Run(() => PrintRemedyPass(record, id, secondPass: true)).ConfigureAwait(true);
            if (!second.Ok)
            {
                SetStatus("整单重打第 2 趟失败（记录保持待补救）。");
                _window.PushLog($"补救整单重打第 2 趟失败：{id}");
                MessageBox.Show(this, "整单重打第 2 趟失败：\n\n" + second.Output, "半成品补救", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var saved = Ledger.Resolve(id, note: "C# 补救窗整单重打成功");
            if (saved is null)
            {
                SetStatus("第 2 趟已发送，但台账状态写回失败。");
                return;
            }

            try
            {
                await RemedyCloudOutcome.ReportResolvedAsync(_stateDir, saved, log: message => _window.PushLog("补救云端：" + message)).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _window.PushLog("补救整单重打云端回执异常（不影响打印成功状态）：" + exception.Message);
            }

            _window.ClearRemedyPendingForRecord(saved.Id);
            SetStatus($"整单重打成功：{DuplexRemedyLedger.OrderText(saved)}（state={saved.State}）。");
            _window.PushLog($"补救整单重打成功：{DuplexRemedyLedger.OrderText(saved)}（{id}）→ {saved.Printer}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            SetStatus("整单重打异常：" + exception.Message);
        }
        finally
        {
            _busy = false;
            RefreshRows(id);
        }
    }

    private static bool IsInsideDirectory(string filePath, string directory)
    {
        var fullFile = Path.GetFullPath(filePath);
        var fullDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        return fullFile.StartsWith(fullDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 整单重打的一趟：从台账快照 PDF + BuildPlan（FirstPass/SecondPass）重建逐面列表，真实 WinGdi 出纸并排空。
    /// 不做任何状态写回（由调用方在第 1 趟后把阶段置回 pass1_done、两趟成功后 Resolve 并报云端成功）。
    /// </summary>
    private static (bool Ok, string Output) PrintRemedyPass(DuplexRemedyRecord record, string id, bool secondPass)
    {
        var writer = new StringWriter();
        try
        {
            var build = DuplexRemedyLedger.BuildPlan(record);
            if (!build.Success || build.Plan is null)
            {
                writer.WriteLine("REPRINT FAILED code=INVALID_STATE error=" + (build.Error ?? "页序计划无法重建"));
                return (false, writer.ToString());
            }

            var slots = secondPass ? build.Plan.SecondPass : build.Plan.FirstPass;
            var label = Path.GetFileName(record.Pdf);
            var sides = slots.Select(slot => new PrintSide
            {
                PageNumber = slot.Page,
                SheetIndex = slot.SheetIndex,
                Pass = secondPass ? 2 : 1,
                Rotation = slot.Rotate ? PrintRotation.Rotate180 : PrintRotation.None,
                Label = string.IsNullOrWhiteSpace(slot.Label) ? label : slot.Label,
                Monochrome = true,
            }).ToList();
            if (sides.Count == 0)
            {
                writer.WriteLine("REPRINT FAILED code=INVALID_STATE error=重建出的整单重打该趟没有任何槽位");
                return (false, writer.ToString());
            }

            var job = new PrintJobSpec
            {
                JobName = $"HN|remedy whole: {id} pass{(secondPass ? 2 : 1)}",
                PrinterName = record.Printer,
                Duplex = "off",
                Paper = string.IsNullOrWhiteSpace(record.Paper) ? "A4": record.Paper,
                Orientation = "portrait",
                Copies = 1,
                Monochrome = true,
                SplitAllowed = false,
                ChunkPauseMs = 400,
                DrainTimeoutSeconds = 180,
            };
            writer.WriteLine($"REPRINT WHOLE START pass={(secondPass ? 2 : 1)} record={id} printer=\"{record.Printer}\" sides={sides.Count}");
            writer.Flush();
            using var backendInterface = WinGdiPrintBackend.CreateReal();
            using var deviceFrames = new DeviceFrameSource(backendInterface, record.Pdf, monochrome: true, record.Printer, writer);
            Func<PrintSide, RenderedPrintFrame?> frameProvider = side => deviceFrames.GetFrame(side);
            using var worker = PrintWorker.ForSinglePass(backendInterface, job, sides, frameProvider);
            worker.Run();
            var drain = backendInterface.WaitChunkDrained(new PrintChunkPlan(0, 1, 0, 1), job, CancellationToken.None);
            writer.WriteLine($"REPRINT WHOLE DRAIN pass={(secondPass ? 2 : 1)} drained={drain.Drained} timeout={drain.Timeout} stopped={drain.Stopped}");
            writer.Flush();
            return (true, writer.ToString());
        }
        catch (PrintBackendException exception)
        {
            writer.WriteLine($"REPRINT FAILED code={exception.Code} error={exception.Message}");
            return (false, writer.ToString());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException or ArgumentException)
        {
            writer.WriteLine("REPRINT FAILED error=" + exception.Message);
            return (false, writer.ToString());
        }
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
                SetStatus("作废失败：记录不存在或已被处理。");
            }
            else
            {
                _window.ClearRemedyPendingForRecord(record.Id);
                SetStatus($"已作废：{DuplexRemedyLedger.OrderText(record)}（state={saved.State}）。");
                _window.PushLog($"补救记录已由操作员作废：{record.Id}（{DuplexRemedyLedger.OrderText(record)}）。");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            SetStatus("作废失败：" + exception.Message);
        }
        finally
        {
            _busy = false;
        }

        RefreshRows();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
