using System.ComponentModel;
using System.Windows;
using Hn.Desktop.ViewModels;

namespace Hn.Desktop.Settings;

/// <summary>W5 更新窗：只展示状态；检查/下载仅在按钮点击后异步执行；「立即安装更新」必须操作员显式点击，先写 update.cmd 再交受控启动器，随后宿主优雅退出。</summary>
public partial class UpdateWindow : Window
{
    private readonly UpdateCheckViewModel _viewModel;
    private readonly Func<string, bool> _launchCommand;
    private readonly string _executablePath;
    private bool _closed;

    public UpdateWindow() : this(new UpdateCheckViewModel(
        _ => Task.FromResult(new Hn.Update.UpdateCheckResult(false, false, "3.0.0", null, null, "TEST 诊断：未接更新源")),
        (_, _) => Task.FromResult(new Hn.Update.UpdatePrepareResult(false, "TEST 诊断", null, null, null)),
        (_, _) => "", "3.0.0", Hn.Update.UpdateStager.DefaultInstallDirectory), _ => false, "HN打印工具.exe")
    {
    }

    public UpdateWindow(UpdateCheckViewModel viewModel, Func<string, bool> launchCommand, string executablePath)
    {
        InitializeComponent();
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _launchCommand = launchCommand ?? throw new ArgumentNullException(nameof(launchCommand));
        _executablePath = executablePath ?? throw new ArgumentNullException(nameof(executablePath));
        _viewModel.PropertyChanged += OnViewModelChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            _viewModel.PropertyChanged -= OnViewModelChanged;
        };
        Loaded += (_, _) => RefreshUi();
    }

    public UpdateCheckViewModel ViewModel => _viewModel;
    public string ExecutablePath => _executablePath;
    public bool LastLaunchAccepted { get; private set; }
    public string LaunchedCommandPath { get; private set; } = "";

    internal void InitializeForDiagnostics() => RefreshUi();

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_closed) return;
        // 检查/下载在线程池完成后 ViewModel 可能在后台线程发通知：统一切回 UI 线程刷新，避免跨线程访问控件。
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => { if (!_closed) RefreshUi(); }));
            return;
        }

        RefreshUi();
    }

    private void RefreshUi()
    {
        VersionText.Text = $"当前版本：{_viewModel.CurrentVersion}" + (string.IsNullOrEmpty(_viewModel.LatestVersion) ? "" : $"    最新版本：{_viewModel.LatestVersion}");
        StatusText.Text = _viewModel.StatusText;
        NotesText.Text = string.IsNullOrEmpty(_viewModel.Notes) ? "（暂无更新日志）" : _viewModel.Notes;
        Progress.Value = _viewModel.ProgressPercent;
        Progress.Visibility = _viewModel.State == UpdateUiState.Downloading ? Visibility.Visible : Visibility.Collapsed;
        RollbackText.Text = _viewModel.RollbackHint;
        DownloadButton.IsEnabled = _viewModel.CanDownload;
        InstallButton.IsEnabled = _viewModel.CanInstall;
        InstallHint.Text = _viewModel.State switch
        {
            UpdateUiState.Ready => "仅点击下方按钮才会安装；程序不会自动更新",
            UpdateUiState.Failed => _viewModel.Error,
            _ => "不会自动下载或安装",
        };
    }

    private async void OnDownloadClick(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.DownloadAsync().ConfigureAwait(true); RefreshUi(); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!_closed) StatusText.Text = "下载更新异常：" + exception.Message;
        }
    }

    private void OnInstallClick(object sender, RoutedEventArgs e)
    {
        // 显式操作员点击：只有 CanInstall（已验签/哈希并落位 ready）才允许生成 update.cmd 并交给受控启动器。
        if (!_viewModel.CanInstall)
        {
            RefreshUi();
            return;
        }
        var cmd = _viewModel.ConfirmInstall(_executablePath);
        if (string.IsNullOrEmpty(cmd))
        {
            RefreshUi();
            return;
        }
        LaunchedCommandPath = cmd;
        LastLaunchAccepted = _launchCommand(cmd);
        RefreshUi();
        StatusText.Text = LastLaunchAccepted ? "已启动更新安装器；程序即将安全退出。" : "更新安装器未能启动（未安装，程序保持运行）。";
        if (LastLaunchAccepted)
        {
            try { DialogResult = true; }
            catch (InvalidOperationException) { /* 无模式/诊断探针：已记录启动结果，无对话框结果可写 */ }
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
