using System.IO;
using System.Windows;
using Hn.Cloud;
using Hn.Desktop.Batch;
using Hn.Desktop.Preferences;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop.Cloud;

/// <summary>「提交到云端设备」对话框（对齐 publisher_dialog 主流程）：目标设备列表、立即/指定时间/倒计时、自动打印、备注、文件清单；提交走 SQLite outbox + 后台 worker。</summary>
public partial class PublisherSubmitWindow : Window
{
    private readonly PublisherSession _session;
    private readonly List<PublisherFileIntent> _files;
    private bool _busy;

    public sealed record DeviceOption(string ClientId, string Label);
    public sealed record ModeOption(string Mode, string Label);

    public PublisherSubmitWindow(string dataDirectory, IEnumerable<FileRow> rows, BatchOptions options)
    {
        InitializeComponent();
        _session = PublisherSessionFactory.Create(dataDirectory);
        _files = new List<PublisherFileIntent>();
        var index = 0;
        foreach (var row in rows ?? Enumerable.Empty<FileRow>())
        {
            if (!row.IsPdf || !File.Exists(row.Path)) continue;
            _files.Add(new PublisherFileIntent(
                row.Path,
                row.Label,
                row.Copies ?? 1,
                options.BatchDuplex ? "on" : "off",
                row.PageRange ?? "",
                row.FirstPageSimplex ? "1" : "",
                row.FirstPageSimplex,
                "auto",
                index++,
                PageCount: row.PageCount ?? 0));
        }

        FilesList.ItemsSource = _files.Select(file => $"{file.FileName}（{file.Copies} 份 · {(file.Duplex == "on" ? "双面" : "单面")} · {file.PageRange}{(file.PageRange.Length == 0 ? "全部页" : "")}）").ToList();
        ModeBox.ItemsSource = new[]
        {
            new ModeOption("now", "立即提交"),
            new ModeOption("at", "指定时间"),
            new ModeOption("countdown", "倒计时"),
        };
        ModeBox.SelectedIndex = 0;
        DeviceBox.ItemsSource = new[] { new DeviceOption("", "加载中…") };
        DeviceBox.SelectedIndex = 0;
        if (!_session.IsConfigured)
        {
            StatusBlock.Text = _session.Error;
            SubmitButton.IsEnabled = false;
            DeviceBox.IsEnabled = false;
        }

        Loaded += OnLoaded;
        Closed += (_, _) => _session.Dispose();
    }

    public PublisherSubmitWindow() : this(AppPaths.DataDirectory, Array.Empty<FileRow>(), new BatchOptions()) { }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_session.IsConfigured || _session.Client is null) return;
        StatusBlock.Text = "正在加载目标设备与服务器时间…";
        var result = await PublisherDeviceLoader.LoadAsync(_session.Client).ConfigureAwait(true);
        var options = new List<DeviceOption> { new("", "任意（由系统分配）") };
        foreach (var device in result.Devices)
        {
            var id = device["client_id"] is { } node && node.GetValueKind() == System.Text.Json.JsonValueKind.String ? node.GetValue<string>() : "";
            if (id.Length == 0) continue;
            var name = device["name"] is { } nameNode && nameNode.GetValueKind() == System.Text.Json.JsonValueKind.String ? nameNode.GetValue<string>() : "";
            var owner = device["owner_name"] is { } ownerNode && ownerNode.GetValueKind() == System.Text.Json.JsonValueKind.String ? ownerNode.GetValue<string>() : "";
            options.Add(new DeviceOption(id, $"{name}{(name.Length == 0 ? id : "")}{(owner.Length == 0 ? "" : " · " + owner)}"));
        }

        DeviceBox.ItemsSource = options;
        DeviceBox.SelectedIndex = 0;
        if (!result.Success)
        {
            StatusBlock.Text = "设备列表暂不可用：" + result.Error + "（仍可选择「任意」提交；如云端拒绝再调整）。";
        }
        else
        {
            var me = result.Me is null ? "" : "；本机已登记";
            StatusBlock.Text = $"设备列表已加载（{result.Devices.Count} 台{me}）。服务器时间已校准。";
        }
    }

    private async void OnSubmitClick(object sender, RoutedEventArgs e)
    {
        if (_busy || _session.Client is null) return;
        if (_files.Count == 0)
        {
            StatusBlock.Text = "没有可提交的 PDF 文件（请先在主窗口添加并读取页数）。";
            return;
        }

        if (!int.TryParse(CountdownBox.Text.Trim(), out var countdown) || countdown < 0)
        {
            StatusBlock.Text = "倒计时必须是 ≥0 的整数秒。";
            return;
        }

        var mode = ModeBox.SelectedItem is ModeOption selectedMode ? selectedMode.Mode : "now";
        var scheduled = (ScheduledBox.Text ?? "").Trim();
        if (mode == "at" && scheduled.Length == 0)
        {
            StatusBlock.Text = "指定时间模式必须填写时间。";
            return;
        }

        var target = DeviceBox.SelectedItem is DeviceOption device ? device.ClientId : "";
        var options = new PublisherSubmissionOptions(
            target, mode, scheduled, countdown, AutoPrintCheck.IsChecked == true, 0, (RemarkBox.Text ?? "").Trim(), "server");
        try
        {
            var (sid, _) = _session.Store.CreateSubmission(_files, options);
            _busy = true;
            SubmitButton.IsEnabled = false;
            BusyBar.Visibility = Visibility.Visible;
            StatusBlock.Text = "已落盘提交意图，正在后台上传/建单…（可关闭本窗，追踪窗会显示进度/订单）";
            var worker = new PublisherSubmitWorker(_session.Client, _session.Store, message => Dispatcher.BeginInvoke(new Action(() => StatusBlock.Text = message)));
            var result = await Task.Run(() => worker.SubmitAsync(sid)).ConfigureAwait(true);
            StatusBlock.Text = result.Success
                ? $"提交成功：订单 {result.OrderNumber}（#{result.OrderId}）。可在「我提交的云端订单」追踪。"
                : "提交失败：" + result.Error;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            StatusBlock.Text = "提交失败：" + exception.Message;
        }
        finally
        {
            _busy = false;
            SubmitButton.IsEnabled = true;
            BusyBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
