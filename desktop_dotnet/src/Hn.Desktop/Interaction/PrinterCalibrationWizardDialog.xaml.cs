using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Hn.Desktop.Diagnostics;
using Hn.Desktop.ViewModels;
using Hn.Documents.Generation;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop.Interaction;

/// <summary>
/// 打印机实机校准 / 验证向导：
///   · 生成 2 页 A4 文本验证 PDF，经真实 WinGdi 打印到所选队列（Duplex=on，驱动自动双面）并排空；
///   · 量测耗时仅展示；双面是否正常完全由操作员看实际出纸后确认；
///   · 人工结论写回 printer_profiles.json：auto_duplex / capability_source=manual /
///     manual_duplex=true / verified_at / verified_by；写前校验坏档案不覆盖并备份 .bak。
/// </summary>
public partial class PrinterCalibrationWizardDialog : Window
{
    private readonly string _configPath;
    private readonly Action? _profileChanged;
    private readonly string _profilesPath;
    private bool _busy;
    private bool _testPrinted;
    private double _elapsedSeconds;

    public PrinterCalibrationWizardDialog(string configPath, Action? profileChanged = null)
    {
        _configPath = Path.GetFullPath(configPath);
        _profilesPath = PrinterProfileStore.ProfilesPathFor(_configPath);
        _profileChanged = profileChanged;
        InitializeComponent();
        ReloadQueueChoices();
    }

    private void ReloadQueueChoices()
    {
        var queues = new List<string>();
        var current = (QueueBox.Text ?? "").Trim();
        try
        {
            if (File.Exists(_profilesPath))
            {
                var read = PrinterProfileStore.ReadFile(_profilesPath);
                if (read.Healthy) queues.AddRange(read.Profiles.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
        }

        try
        {
            var config = PrintConfigStore.Read(_configPath);
            if (config.Root["printer_name"] is System.Text.Json.Nodes.JsonValue pv && pv.TryGetValue<string>(out var printer) && !string.IsNullOrWhiteSpace(printer) && !queues.Contains(printer, StringComparer.OrdinalIgnoreCase))
            {
                queues.Insert(0, printer);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
        }

        QueueBox.ItemsSource = queues;
        if (current.Length > 0) QueueBox.Text = current;
        else if (queues.Count > 0) QueueBox.SelectedIndex = 0;
        QueueHintText.Text = queues.Count > 0
            ? $"已加载 {queues.Count} 个队列档案；列表外的队列名也可直接输入（确认后会新建档案）。"
            : "尚无队列档案：可直接输入 Windows 打印机队列名进行验证（确认后新建档案）。";
    }

    private void OnPrintTestClick(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var printer = (QueueBox.Text ?? "").Trim();
        if (printer.Length == 0)
        {
            StatusText.Text = "请先选择或输入打印队列名。";
            return;
        }

        var confirm = AppMessageBox.Show(
            this,
            $"将向打印机「{printer}」真实发送 2 页双面验证页（Duplex=on）。\n\n请确认打印机已开机、装纸且队列空闲。确定打印吗？",
            "打印双面验证页",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        _ = RunVerificationAsync(printer);
    }

    private async Task RunVerificationAsync(string printer)
    {
        _busy = true;
        _testPrinted = false;
        PrintTestButton.IsEnabled = false;
        ConfirmOkButton.IsEnabled = false;
        ConfirmFailButton.IsEnabled = false;
        ElapsedText.Text = "";
        StatusText.Text = $"正在生成验证页并发送到「{printer}」…";
        try
        {
            var output = await Task.Run(() => PrintVerificationPage(printer)).ConfigureAwait(true);
            if (!output.Ok)
            {
                StatusText.Text = "验证页打印失败（没有形成可信结论）：" + output.Message;
                return;
            }

            _testPrinted = true;
            _elapsedSeconds = output.ElapsedSeconds;
            ElapsedText.Text = $"本次验证页出纸/排空耗时：约 {output.ElapsedSeconds:0.##} 秒（仅参考，不自动写入速度数值）。";
            ConfirmOkButton.IsEnabled = true;
            ConfirmFailButton.IsEnabled = true;
            StatusText.Text = "验证页已送出。请看出纸结果：双面都正常 → 点「支持自动双面」；只出一面/未双面/失败 → 点「不支持自动双面」。";
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            StatusText.Text = "验证页打印异常：" + exception.Message;
        }
        finally
        {
            _busy = false;
            PrintTestButton.IsEnabled = true;
        }
    }

    private static (bool Ok, string Message, double ElapsedSeconds) PrintVerificationPage(string printer)
    {
        var tempPdf = Path.Combine(Path.GetTempPath(), $"hn-calibration-{Guid.NewGuid():N}.pdf");
        var log = new StringWriter();
        var watch = Stopwatch.StartNew();
        try
        {
            var text = "HN 打印机双面验证页\n\n打印队列：" + printer + "\n第 1 页 / 共 2 页\n\n如果打印机支持自动双面，本页与下一页会分别打印在同一张纸的正反两面。\n\f"
                + "HN 打印机双面验证页\n\n打印队列：" + printer + "\n第 2 页 / 共 2 页\n\n请检查本页是否在上一页的背面；若不是或只出了一面，请记录为「不支持自动双面」。\n";
            var generated = PdfGenerator.CreateFromText(text, tempPdf, null);
            if (!generated.Ok || string.IsNullOrWhiteSpace(generated.OutputPath) || !File.Exists(generated.OutputPath))
            {
                return (false, generated.Error ?? "验证页 PDF 生成失败", 0);
            }

            var job = new PrintJobSpec
            {
                JobName = "HN printer duplex verification",
                PrinterName = printer,
                Duplex = "on",
                Paper = "A4",
                Orientation = "portrait",
                Copies = 1,
                // 校准页为程序生成的黑白测试图：固定单色是校准专用约定，不来自用户任务颜色。
                Monochrome = true,
                SplitAllowed = false,
                ChunkPauseMs = 400,
                DrainTimeoutSeconds = 120,
            };
            var sides = new List<PrintSide>
            {
                new() { PageNumber = 1, SheetIndex = 0, Pass = 1, Rotation = PrintRotation.None, Label = "验证页 1", Monochrome = true },
                new() { PageNumber = 2, SheetIndex = 1, Pass = 1, Rotation = PrintRotation.None, Label = "验证页 2", Monochrome = true },
            };
            using var backend = WinGdiPrintBackend.CreateReal();
            using var frames = new DeviceFrameSource(backend, generated.OutputPath, monochrome: true, printer, log);
            Func<PrintSide, RenderedPrintFrame?> frameProvider = side => frames.GetFrame(side);
            using var worker = PrintWorker.ForSinglePass(backend, job, sides, frameProvider);
            worker.Run();
            var drain = backend.WaitChunkDrained(new PrintChunkPlan(0, 1, 0, 2), job, CancellationToken.None);
            watch.Stop();
            if (drain.Timeout && !drain.Drained)
            {
                return (false, "等待出纸排空超时（请检查打印机状态/纸张后再决定，未记录人工结论）", watch.Elapsed.TotalSeconds);
            }

            return (true, "已发送并排空", watch.Elapsed.TotalSeconds);
        }
        catch (PrintBackendException exception)
        {
            watch.Stop();
            return (false, $"打印后端失败（{exception.Code}）：{exception.Message}", watch.Elapsed.TotalSeconds);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or ObjectDisposedException)
        {
            watch.Stop();
            return (false, exception.Message, watch.Elapsed.TotalSeconds);
        }
        finally
        {
            try { if (File.Exists(tempPdf)) File.Delete(tempPdf); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            log.Dispose();
        }
    }

    private void OnConfirmOkClick(object sender, RoutedEventArgs e) => RecordOutcome(autoDuplex: true);

    private void OnConfirmFailClick(object sender, RoutedEventArgs e) => RecordOutcome(autoDuplex: false);

    private void RecordOutcome(bool autoDuplex)
    {
        if (_busy || !_testPrinted) return;
        var queue = (QueueBox.Text ?? "").Trim();
        if (queue.Length == 0)
        {
            StatusText.Text = "没有打印队列名，无法记录验证结论。";
            return;
        }

        var confirm = AppMessageBox.Show(
            this,
            $"将把打印队列「{queue}」的人工验证结论写为：{(autoDuplex ? "支持自动双面": "不支持自动双面")}\n"
            + "同时记录 capability_source=manual、manual_duplex=true、验证时间与当前 Windows 用户，并备份原档案。\n\n确定写入吗？",
            "写入人工验证结论",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            Dictionary<string, JsonElement> topExtra = new(StringComparer.Ordinal);
            Dictionary<string, PrinterProfile> profiles = new(StringComparer.Ordinal);
            if (File.Exists(_profilesPath))
            {
                var read = PrinterProfileStore.ReadFile(_profilesPath);
                if (!read.Healthy)
                {
                    StatusText.Text = "printer_profiles.json 损坏或结构非法，拒绝覆盖（请先在标定窗检查）。";
                    return;
                }

                topExtra = new Dictionary<string, JsonElement>(read.TopLevelExtra, StringComparer.Ordinal);
                profiles = read.Profiles.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            }

            if (!profiles.TryGetValue(queue, out var profile))
            {
                profile = new PrinterProfile();
                profiles[queue] = profile;
            }

            profile.AutoDuplex = autoDuplex;
            profile.CapabilitySource = "manual";
            profile.ManualDuplex = !autoDuplex;
            profile.VerifiedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
            profile.VerifiedBy = Environment.UserName;
            PrinterProfileStore.WriteFileWithBackup(_profilesPath, profiles, topExtra);
            _testPrinted = false;
            ConfirmOkButton.IsEnabled = false;
            ConfirmFailButton.IsEnabled = false;
            _profileChanged?.Invoke();
            StatusText.Text = $"已写入人工验证结论：{queue} → {(autoDuplex ? "支持": "不支持")}自动双面（source=manual，已验证人 {profile.VerifiedBy}，{profile.VerifiedAt}）。";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or ArgumentException)
        {
            StatusText.Text = "写入验证结论失败：" + exception.Message;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
