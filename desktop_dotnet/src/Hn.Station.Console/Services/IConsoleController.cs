namespace Hn.Station.Console;

/// <summary>
/// 控制台对站控数据/控制层的抽象：生产实现走 Hn.Station 的 StationControl/StationStatus，
/// 渲染/测试可注入 Preview 或 Fake 实现。所有耗时操作（快照/队列探测）由实现移到后台线程。
/// </summary>
public interface IConsoleController
{
    string ConfigPath { get; }
    StationConfig? Config { get; }

    Task<StationStatusSnapshot> LoadSnapshotAsync(CancellationToken ct = default);
    Task<StationCloudState> FetchCloudStateAsync(CancellationToken ct = default);
    Task<StationPrinterQueueStatus> CheckPrinterQueueAsync(CancellationToken ct = default);
    IReadOnlyList<string> ReadRecentLogs(int maxLines = 150);
    IReadOnlyList<string> ListWindowsPrinters();

    Task<ControlResult> SetClaimingAsync(bool enable, CancellationToken ct = default);
    Task<ControlResult> PauseStationAsync(string reason, CancellationToken ct = default);
    Task<ControlResult> ResumeStationAsync(CancellationToken ct = default);
    Task<ControlResult> SendStationCommandAsync(
        string command,
        long taskId = 0,
        long orderId = 0,
        string batchId = "",
        string reason = "",
        CancellationToken ct = default);
    Task<ControlResult> ClearFaultAsync(CancellationToken ct = default);
    Task<ControlResult> SaveSettingsAsync(StationSettingsDraft draft, CancellationToken ct = default);
}
