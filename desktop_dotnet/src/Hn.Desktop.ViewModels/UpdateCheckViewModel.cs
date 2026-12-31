using System.ComponentModel;
using System.Runtime.CompilerServices;
using Hn.Update;

namespace Hn.Desktop.ViewModels;

public enum UpdateUiState { Idle, Checking, UpToDate, Available, Downloading, Ready, Failed }

/// <summary>
/// W5 更新窗口无头状态机（不启动任何进程、不写 update.cmd 除非显式点击准备安装）：
///   Idle → Checking → UpToDate | Available → Downloading(ProgressPercent) → Ready → Installing(仅用户显式确认)。
///   失败回到 Failed 并保留中文错误；回滚说明在 Ready 后可读；不自动定时、不静默安装。
/// </summary>
public sealed class UpdateCheckViewModel : INotifyPropertyChanged
{
    private readonly Func<CancellationToken, Task<UpdateCheckResult>> _check;
    private readonly Func<ValidatedUpdateManifest, CancellationToken, Task<UpdatePrepareResult>> _prepare;
    private readonly Func<string, string, string> _writeCommand;
    private readonly Action<Action> _dispatch;
    private readonly string _currentVersion;
    private readonly string _installDirectory;
    private UpdateUiState _state = UpdateUiState.Idle;
    private string _statusText = "尚未检查更新";
    private string _latestVersion = "";
    private string _notes = "";
    private string _error = "";
    private string _rollbackHint = "";
    private string _stagedPath = "";
    private string _commandPath = "";
    private int _progressPercent;
    private ValidatedUpdateManifest? _manifest;

    public UpdateCheckViewModel(
        Func<CancellationToken, Task<UpdateCheckResult>> check,
        Func<ValidatedUpdateManifest, CancellationToken, Task<UpdatePrepareResult>> prepare,
        Func<string, string, string> writeCommand,
        string currentVersion,
        string installDirectory,
        Action<Action>? dispatch = null)
    {
        _check = check ?? throw new ArgumentNullException(nameof(check));
        _prepare = prepare ?? throw new ArgumentNullException(nameof(prepare));
        _writeCommand = writeCommand ?? throw new ArgumentNullException(nameof(writeCommand));
        _currentVersion = currentVersion ?? "";
        _installDirectory = installDirectory ?? UpdateStager.DefaultInstallDirectory;
        _dispatch = dispatch ?? (action => action());
    }

    public UpdateUiState State { get => _state; private set { if (_state == value) return; _state = value; Raise(); Raise(nameof(IsBusy)); Raise(nameof(CanDownload)); Raise(nameof(CanInstall)); } }
    public string StatusText { get => _statusText; private set { _statusText = value; Raise(); } }
    public string CurrentVersion => _currentVersion;
    public string LatestVersion { get => _latestVersion; private set { _latestVersion = value; Raise(); } }
    public string Notes { get => _notes; private set { _notes = value; Raise(); } }
    public string Error { get => _error; private set { _error = value; Raise(); } }
    public string RollbackHint { get => _rollbackHint; private set { _rollbackHint = value; Raise(); } }
    public string StagedPath { get => _stagedPath; private set { _stagedPath = value; Raise(); } }
    public string CommandPath { get => _commandPath; private set { _commandPath = value; Raise(); } }
    public int ProgressPercent { get => _progressPercent; private set { _progressPercent = Math.Clamp(value, 0, 100); Raise(); } }
    public bool IsBusy => State is UpdateUiState.Checking or UpdateUiState.Downloading;
    public bool CanDownload => State == UpdateUiState.Available;
    public bool CanInstall => State == UpdateUiState.Ready && !string.IsNullOrEmpty(StagedPath);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public async Task CheckAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy) return;
        _dispatch(() => { State = UpdateUiState.Checking; Error = ""; StatusText = "正在检查更新…（只读清单，不下载不安装）"; });
        UpdateCheckResult result;
        try { result = await _check(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { _dispatch(() => { State = UpdateUiState.Failed; Error = "已取消检查"; StatusText = Error; }); return; }
        catch (Exception exception) { _dispatch(() => { State = UpdateUiState.Failed; Error = "检查更新失败：" + exception.Message; StatusText = Error; }); return; }
        _dispatch(() =>
        {
            if (!result.Success)
            {
                Error = result.Error ?? "更新清单不可用";
                State = UpdateUiState.Failed;
                StatusText = "检查更新失败：" + Error;
                return;
            }
            _manifest = result.Manifest;
            LatestVersion = result.LatestVersion ?? "";
            Notes = result.Manifest?.Notes ?? "";
            Error = "";
            if (result.UpdateAvailable)
            {
                State = UpdateUiState.Available;
                StatusText = $"发现新版本 {LatestVersion}（当前 {CurrentVersion}）。点击「下载并准备」后才下载校验；不会自动安装。";
            }
            else
            {
                State = UpdateUiState.UpToDate;
                StatusText = $"当前已是最新版本（{CurrentVersion}）。";
            }
        });
    }

    public void ReportProgress(long downloaded, long? total)
    {
        _dispatch(() =>
        {
            if (State != UpdateUiState.Downloading) return;
            ProgressPercent = total is > 0 ? (int)Math.Min(100, downloaded * 100 / total.Value) : 10;
            StatusText = total is > 0 ? $"正在下载更新安装包… {ProgressPercent}%（{downloaded}/{total}）" : $"正在下载更新安装包… {downloaded} 字节";
        });
    }

    public async Task<bool> DownloadAsync(CancellationToken cancellationToken = default)
    {
        if (!CanDownload || _manifest is null) return false;
        var manifest = _manifest;
        _dispatch(() => { State = UpdateUiState.Downloading; Error = ""; ProgressPercent = 0; StatusText = "正在下载更新安装包… 0%"; });
        UpdatePrepareResult result;
        try { result = await _prepare(manifest, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { _dispatch(() => { State = UpdateUiState.Failed; Error = "已取消下载"; StatusText = Error; }); return false; }
        catch (Exception exception) { _dispatch(() => { State = UpdateUiState.Failed; Error = "下载/校验失败：" + exception.Message; StatusText = Error; }); return false; }
        _dispatch(() =>
        {
            if (!result.Success || string.IsNullOrEmpty(result.StagedPath))
            {
                Error = result.Error ?? "下载/校验失败";
                State = UpdateUiState.Failed;
                StatusText = "下载/校验失败：" + Error;
                return;
            }
            StagedPath = result.StagedPath;
            ProgressPercent = 100;
            Error = "";
            State = UpdateUiState.Ready;
            RollbackHint = $"已通过验签与 SHA256 校验并落位 ready：{StagedPath}\n" +
                           $"上一版安装包若存在已归档到 updates/previous（不删除、不覆盖已有回滚包）；回滚说明：{result.RollbackNotePath ?? "见 updates 目录"}。\n" +
                           $"手动回滚：退出程序后运行 previous 中的安装包（/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR=\"{_installDirectory}\"）。\n" +
                           "本窗口不会自动安装；只有你点击「立即安装更新」才生成 update.cmd 并启动安装器，程序随后优雅退出。";
            StatusText = $"更新 {result.Version} 已下载、验签、哈希校验并准备就绪。";
        });
        return State == UpdateUiState.Ready;
    }

    /// <summary>仅由操作员显式点击「立即安装更新」调用：写 update.cmd 并返回路径（本方法不启动进程）。</summary>
    public string? ConfirmInstall(string executablePath)
    {
        if (!CanInstall) return null;
        var path = _writeCommand(StagedPath, executablePath);
        _dispatch(() => { CommandPath = path; StatusText = "已生成 update.cmd；由受控启动器显式执行，程序即将退出。"; });
        return path;
    }
}
