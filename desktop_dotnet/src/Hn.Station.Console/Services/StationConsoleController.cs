using System.IO;

namespace Hn.Station.Console;

/// <summary>生产控制面：包 Hn.Station.StationControl / StationStatus，不复制其业务逻辑。</summary>
public sealed class StationConsoleController : IConsoleController
{
    private readonly string _configPath;
    private StationControl? _control;
    private StationConfig? _config;
    private string _loadError = "";

    public StationConsoleController(string configPath, StationControl? control = null)
    {
        if (string.IsNullOrWhiteSpace(configPath)) throw new ArgumentException("配置路径不能为空", nameof(configPath));
        _configPath = Path.GetFullPath(configPath);
        if (control is not null)
        {
            _control = control;
            _config = control.Config;
        }
        else
        {
            TryLoadConfig();
        }
    }

    public string ConfigPath => _configPath;

    public StationConfig? Config => _control?.Config ?? _config;

    public async Task<StationStatusSnapshot> LoadSnapshotAsync(CancellationToken ct = default)
        => await Task.Run(() => StationStatus.BuildStatusSnapshot(_configPath), ct).ConfigureAwait(false);

    public async Task<StationCloudState> FetchCloudStateAsync(CancellationToken ct = default)
    {
        if (_control is null && !TryLoadConfig())
        {
            return StationCloudState.Failure("配置读取失败：" + ShortError(_loadError));
        }
        try
        {
            return await _control!.FetchCloudStateAsync(4.0, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return StationCloudState.Failure(ex.GetType().Name + ": " + ShortError(ex.Message));
        }
    }

    public async Task<StationPrinterQueueStatus> CheckPrinterQueueAsync(CancellationToken ct = default)
    {
        var name = Config?.PrinterName ?? "";
        return await Task.Run(() => StationStatus.CheckPrinterQueue(name), ct).ConfigureAwait(false);
    }

    public IReadOnlyList<string> ReadRecentLogs(int maxLines = 150)
    {
        if (_control is null && !TryLoadConfig()) return Array.Empty<string>();
        try
        {
            return _control!.ReadRecentLogs(_control.Config, Math.Max(1, maxLines));
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    public IReadOnlyList<string> ListWindowsPrinters()
    {
        try
        {
            return _control?.ListWindowsPrinters() ?? Array.Empty<string>();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    public async Task<ControlResult> SetClaimingAsync(bool enable, CancellationToken ct = default)
    {
        if (!EnsureControl(out var control, out var failure)) return failure;
        return await control.SetClaimingAsync(enable, 6.0, ct).ConfigureAwait(false);
    }

    public async Task<ControlResult> PauseStationAsync(string reason, CancellationToken ct = default)
    {
        if (!EnsureControl(out var control, out var failure)) return failure;
        return await control.PauseStationAsync(reason, "soft", 6.0, ct).ConfigureAwait(false);
    }

    public async Task<ControlResult> ResumeStationAsync(CancellationToken ct = default)
    {
        if (!EnsureControl(out var control, out var failure)) return failure;
        return await control.ResumeStationAsync(6.0, ct).ConfigureAwait(false);
    }

    public async Task<ControlResult> SendStationCommandAsync(
        string command,
        long taskId = 0,
        long orderId = 0,
        string batchId = "",
        string reason = "",
        CancellationToken ct = default)
    {
        if (!EnsureControl(out var control, out var failure)) return failure;
        var tid = taskId is > 0 and <= int.MaxValue ? (int)taskId : 0;
        var oid = orderId is > 0 and <= int.MaxValue ? (int)orderId : 0;
        return await control.SendStationCommandAsync(
            command,
            taskId: tid,
            orderId: oid,
            batchId: batchId ?? "",
            reason: reason ?? "",
            source: "host_ui",
            timeout: 6.0,
            ct: ct).ConfigureAwait(false);
    }

    public Task<ControlResult> ClearFaultAsync(CancellationToken ct = default)
    {
        if (!EnsureControl(out var control, out var failure)) return Task.FromResult(failure);
        try
        {
            return Task.FromResult(control.ClearFaultFile(control.Config));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ControlResult(false, "清除 FAULT 失败：" + ex.Message, "FAULT_CLEAR_FAILED"));
        }
    }

    public async Task<ControlResult> SaveSettingsAsync(StationSettingsDraft draft, CancellationToken ct = default)
    {
        if (!EnsureControl(out var control, out var failure)) return failure;
        var local = await control.UpdateLocalConfigAsync(
            _configPath,
            dryRun: draft.DryRun,
            printerName: draft.PrinterName,
            paper: draft.Paper,
            stationName: draft.StationName,
            duplexMode: draft.DuplexMode,
            autoStart: draft.AutoStart,
            verifyPrinterOnReal: true,
            ct: ct).ConfigureAwait(false);
        if (!local.Ok) return local;

        var changed = local.Data?["changed"] is System.Text.Json.Nodes.JsonValue cv &&
                      cv.TryGetValue<bool>(out var changedBool) && changedBool;
        try
        {
            _config = StationConfig.Load(_configPath);
            control.Config = _config;
        }
        catch (Exception ex)
        {
            return new ControlResult(false, "重新加载配置失败：" + ex.Message, "CONFIG_READ_ERROR");
        }

        var owner = (draft.OwnerName ?? "").Trim();
        var register = await control.RegisterStationAsync(
            name: draft.StationName,
            ownerName: owner,
            location: draft.Location,
            duplex: draft.DuplexMode,
            autoStart: draft.AutoStart,
            maxQueue: draft.MaxQueue,
            syncOwnerBinding: owner.Length > 0,
            timeout: 6.0,
            ct: ct).ConfigureAwait(false);
        if (!register.Ok)
        {
            return new ControlResult(
                false,
                "本机配置已保存，但云端能力同步失败：" + register.Message,
                register.Code,
                register.Status,
                register.Data);
        }

        var message = register.Message;
        if (changed) message += " · 本机配置已更新（如切换真机/打印机，重启后台任务生效）";
        return new ControlResult(true, message, register.Code, register.Status, register.Data);
    }

    private bool TryLoadConfig()
    {
        try
        {
            var cfg = StationConfig.Load(_configPath);
            _config = cfg;
            _loadError = "";
            _control ??= new StationControl(cfg);
            return true;
        }
        catch (Exception ex)
        {
            _config = null;
            _control = null;
            _loadError = ex.Message;
            return false;
        }
    }

    private bool EnsureControl(out StationControl control, out ControlResult failure)
    {
        if (_control is null) TryLoadConfig();
        if (_control is null)
        {
            control = null!;
            failure = new ControlResult(false, "读取配置失败：" + ShortError(_loadError), "CONFIG_READ_ERROR");
            return false;
        }

        control = _control;
        failure = null!;
        return true;
    }

    private static string ShortError(string text)
    {
        var clean = (text ?? "").Trim();
        return clean.Length <= 160 ? clean : clean[..160];
    }
}
