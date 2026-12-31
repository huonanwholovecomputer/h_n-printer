namespace Hn.Station.Console;

/// <summary>无头渲染/界面预览用：返回确定性的样例快照与云端状态，不访问网络或磁盘。</summary>
public sealed class PreviewConsoleController : IConsoleController
{
    private static readonly StationConfig PreviewConfig = new()
    {
        StationId = "STATION-DEMO-01",
        StationName = "TEST 主机 A",
        ApiUrl = "http://127.0.0.1:5000",
        Token = "TEST-PREVIEW-TOKEN",
        DryRun = false,
        DataDir = "C:\\HN-Station\\data",
        ConfigPath = "C:\\HN-Station\\station_config.json",
        PrinterName = "TEST-Printer-A4",
        Paper = "A4",
        DuplexMode = "manual",
        AutoStart = false,
        PollIntervalSeconds = 2.0,
    };

    public PreviewConsoleController(StationStatusSnapshot snapshot, StationCloudState cloud)
    {
        Snapshot = snapshot;
        CloudState = cloud;
        RecentLogs = Array.Empty<string>();
        Printers = new[] { "TEST-Printer-A4", "TEST-Printer-A3", "TEST-Printer-B5" };
        PrinterStatus = new StationPrinterQueueStatus(true, "打印队列正常");
    }

    public string ConfigPath => PreviewConfig.ConfigPath;
    public StationConfig? Config => PreviewConfig;
    public StationStatusSnapshot Snapshot { get; set; }
    public StationCloudState CloudState { get; set; }
    public StationPrinterQueueStatus PrinterStatus { get; set; }
    public IReadOnlyList<string> RecentLogs { get; set; }
    public IReadOnlyList<string> Printers { get; set; }

    public Task<StationStatusSnapshot> LoadSnapshotAsync(CancellationToken ct = default)
        => Task.FromResult(Snapshot);

    public Task<StationCloudState> FetchCloudStateAsync(CancellationToken ct = default)
        => Task.FromResult(CloudState);

    public Task<StationPrinterQueueStatus> CheckPrinterQueueAsync(CancellationToken ct = default)
        => Task.FromResult(PrinterStatus);

    public IReadOnlyList<string> ReadRecentLogs(int maxLines = 150)
        => RecentLogs.Take(Math.Max(1, maxLines)).ToList();

    public IReadOnlyList<string> ListWindowsPrinters() => Printers;

    public Task<ControlResult> SetClaimingAsync(bool enable, CancellationToken ct = default)
        => Task.FromResult(new ControlResult(true,
            enable ? "已启用接单：工作台与移动端现在可选择本站" : "已停止接单：本站已从接单列表中移除"));

    public Task<ControlResult> PauseStationAsync(string reason, CancellationToken ct = default)
        => Task.FromResult(new ControlResult(true,
            "站点已暂停接单" + (string.IsNullOrWhiteSpace(reason) ? "" : $"（{reason.Trim()}）")));

    public Task<ControlResult> ResumeStationAsync(CancellationToken ct = default)
        => Task.FromResult(new ControlResult(true, "站点已恢复接单"));

    public Task<ControlResult> SendStationCommandAsync(
        string command,
        long taskId = 0,
        long orderId = 0,
        string batchId = "",
        string reason = "",
        CancellationToken ct = default)
    {
        var message = command switch
        {
            "start_print" => "已下发「开始出纸」指令",
            "flip_confirm" => "已确认翻纸，下发「继续打第 2 趟」指令",
            "flip_skip" => "已下发「跳过第 2 趟（进补救）」指令",
            _ => "指令已发送",
        };
        return Task.FromResult(new ControlResult(true, message));
    }

    public Task<ControlResult> ClearFaultAsync(CancellationToken ct = default)
        => Task.FromResult(new ControlResult(true, "已清除 FAULT 标记（若站点任务已退出，请重启站点后台任务）"));

    public Task<ControlResult> SaveSettingsAsync(StationSettingsDraft draft, CancellationToken ct = default)
        => Task.FromResult(new ControlResult(true, "站点档案与能力已同步到云端"));
}
