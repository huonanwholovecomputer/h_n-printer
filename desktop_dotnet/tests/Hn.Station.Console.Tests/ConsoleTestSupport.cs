using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Hn.Station;

namespace Hn.Station.Console.Tests;

internal sealed class FakeConsoleController : IConsoleController
{
    public string ConfigPath { get; set; } = "C:\\HN-TEST\\station_config.json";
    public StationConfig? Config { get; set; }
    public StationStatusSnapshot Snapshot { get; set; } = new() { ConfigOk = true, LedgerOk = true };
    public StationCloudState CloudState { get; set; } = new() { Success = true, Online = true, TakeOrders = true, Claiming = true };
    public StationPrinterQueueStatus PrinterStatus { get; set; } = new(true, "打印队列正常");
    public IReadOnlyList<string> Logs { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> Printers { get; set; } = new[] { "TEST-Printer-A4", "TEST-Printer-A3" };

    public Func<CancellationToken, Task<ControlResult>>? SetClaimingHandler { get; set; }
    public Func<CancellationToken, Task<ControlResult>>? PauseHandler { get; set; }
    public Func<CancellationToken, Task<ControlResult>>? ResumeHandler { get; set; }
    public Func<string, long, long, string, string, CancellationToken, Task<ControlResult>>? SendHandler { get; set; }
    public Func<CancellationToken, Task<ControlResult>>? ClearFaultHandler { get; set; }
    public Func<StationSettingsDraft, CancellationToken, Task<ControlResult>>? SaveSettingsHandler { get; set; }
    public Func<CancellationToken, Task<StationStatusSnapshot>>? SnapshotHandler { get; set; }
    public Func<CancellationToken, Task<StationCloudState>>? FetchCloudHandler { get; set; }
    public Func<CancellationToken, Task<StationPrinterQueueStatus>>? CheckPrinterHandler { get; set; }
    public Func<IReadOnlyList<string>>? ReadLogsHandler { get; set; }

    public List<string> Calls { get; } = new();
    public List<bool> SetClaimingCalls { get; } = new();
    public List<string> PauseCalls { get; } = new();
    public List<(string Command, long TaskId, long OrderId, string BatchId, string Reason)> SendCalls { get; } = new();
    public List<StationSettingsDraft> SettingsDrafts { get; } = new();
    public int LoadSnapshotCount { get; private set; }
    public int CloudFetchCount { get; private set; }
    public int PrinterCheckCount { get; private set; }
    public int ReadLogsCount { get; private set; }
    public int LastReadLogMaxLines { get; private set; }
    public int ClearFaultCount { get; private set; }

    public async Task<StationStatusSnapshot> LoadSnapshotAsync(CancellationToken ct = default)
    {
        LoadSnapshotCount++;
        Calls.Add("snapshot");
        if (SnapshotHandler is not null) return await SnapshotHandler(ct).ConfigureAwait(false);
        return Snapshot;
    }

    public async Task<StationCloudState> FetchCloudStateAsync(CancellationToken ct = default)
    {
        CloudFetchCount++;
        Calls.Add("cloud");
        if (FetchCloudHandler is not null) return await FetchCloudHandler(ct).ConfigureAwait(false);
        return CloudState;
    }

    public async Task<StationPrinterQueueStatus> CheckPrinterQueueAsync(CancellationToken ct = default)
    {
        PrinterCheckCount++;
        Calls.Add("printer");
        if (CheckPrinterHandler is not null) return await CheckPrinterHandler(ct).ConfigureAwait(false);
        return PrinterStatus;
    }

    public IReadOnlyList<string> ReadRecentLogs(int maxLines = 150)
    {
        ReadLogsCount++;
        LastReadLogMaxLines = maxLines;
        Calls.Add("logs");
        return ReadLogsHandler is not null ? ReadLogsHandler() : Logs;
    }

    public IReadOnlyList<string> ListWindowsPrinters()
    {
        Calls.Add("printers");
        return Printers;
    }

    public async Task<ControlResult> SetClaimingAsync(bool enable, CancellationToken ct = default)
    {
        SetClaimingCalls.Add(enable);
        Calls.Add(enable ? "claim:true" : "claim:false");
        if (SetClaimingHandler is not null) return await SetClaimingHandler(ct).ConfigureAwait(false);
        return new ControlResult(true,
            enable ? "已启用接单：工作台与移动端现在可选择本站" : "已停止接单：本站已从接单列表中移除");
    }

    public async Task<ControlResult> PauseStationAsync(string reason, CancellationToken ct = default)
    {
        PauseCalls.Add(reason);
        Calls.Add("pause:" + reason);
        if (PauseHandler is not null) return await PauseHandler(ct).ConfigureAwait(false);
        return new ControlResult(true, "站点已暂停接单" + (reason.Length == 0 ? "" : $"（{reason}）"));
    }

    public async Task<ControlResult> ResumeStationAsync(CancellationToken ct = default)
    {
        Calls.Add("resume");
        if (ResumeHandler is not null) return await ResumeHandler(ct).ConfigureAwait(false);
        return new ControlResult(true, "站点已恢复接单");
    }

    public async Task<ControlResult> SendStationCommandAsync(
        string command, long taskId = 0, long orderId = 0, string batchId = "", string reason = "",
        CancellationToken ct = default)
    {
        SendCalls.Add((command, taskId, orderId, batchId, reason));
        Calls.Add("send:" + command);
        if (SendHandler is not null) return await SendHandler(command, taskId, orderId, batchId, reason, ct).ConfigureAwait(false);
        var message = command switch
        {
            "start_print" => "已下发「开始出纸」指令",
            "flip_confirm" => "已确认翻纸，下发「继续打第 2 趟」指令",
            "flip_skip" => "已下发「跳过第 2 趟（进补救）」指令",
            _ => "指令已发送",
        };
        return new ControlResult(true, message);
    }

    public async Task<ControlResult> ClearFaultAsync(CancellationToken ct = default)
    {
        ClearFaultCount++;
        Calls.Add("clear_fault");
        if (ClearFaultHandler is not null) return await ClearFaultHandler(ct).ConfigureAwait(false);
        return new ControlResult(true, "已清除 FAULT 标记（若站点任务已退出，请重启站点后台任务）");
    }

    public async Task<ControlResult> SaveSettingsAsync(StationSettingsDraft draft, CancellationToken ct = default)
    {
        SettingsDrafts.Add(draft);
        Calls.Add("save_settings");
        if (SaveSettingsHandler is not null) return await SaveSettingsHandler(draft, ct).ConfigureAwait(false);
        return new ControlResult(true, "站点档案与能力已同步到云端");
    }
}

internal sealed class TempWorkspace : IDisposable
{
    public TempWorkspace()
    {
        Root = Path.Combine(Path.GetTempPath(), "hn-m5b-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }
    public string ConfigPath => Path.Combine(Root, "station_config.json");
    public string DataDir => Path.Combine(Root, "data");

    public StationConfig SaveConfig(Action<StationConfig>? configure = null)
    {
        var cfg = new StationConfig
        {
            StationId = "STATION-TEST-1",
            StationName = "TEST 主机",
            ApiUrl = "http://127.0.0.1:5000",
            Token = "TEST-TOKEN",
            DryRun = true,
            DataDir = "data",
            Paper = "A4",
            DuplexMode = "none",
            AutoStart = true,
        };
        configure?.Invoke(cfg);
        cfg.Save(ConfigPath);
        return StationConfig.Load(ConfigPath);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

internal static class WpfTest
{
    public static void Wait(Task task) => task.GetAwaiter().GetResult();

    public static void RunSta(Action action, int timeoutSeconds = 90)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(timeoutSeconds)), "STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    public static Application EnsureResources()
    {
        SynchronizationContext.SetSynchronizationContext(
            new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            foreach (var name in new[] { "Tokens.xaml", "Styles.xaml", "Icons.Console.xaml", "ConsoleTokens.xaml", "ConsoleStyles.xaml" })
            {
                app.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri($"pack://application:,,,/Hn.Station.Console;component/Themes/{name}", UriKind.Absolute),
                });
            }
        }
        ThemeService.ApplyDark(app, false);
        return app;
    }

    public static Color BrushColor(Application app, string key)
    {
        var brush = app.FindResource(key) as SolidColorBrush;
        Assert.NotNull(brush);
        return brush!.Color;
    }

    public static Color Pixel(string pngPath, int x, int y)
    {
        using var stream = File.OpenRead(pngPath);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var pixel = new byte[4];
        converted.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    public static (int Width, int Height) PngSize(string pngPath)
    {
        using var stream = File.OpenRead(pngPath);
        var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        return (frame.PixelWidth, frame.PixelHeight);
    }
}
