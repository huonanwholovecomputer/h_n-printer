using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Hn.Station.Console;

public partial class MainWindow : Window
{
    private readonly bool _autoStartPolling;
    private readonly bool _shutdownAppOnClose;
    private readonly bool _startFullscreen;
    private bool _isFullscreen;
    private WindowStyle _restoreWindowStyle = WindowStyle.SingleBorderWindow;
    private WindowState _restoreWindowState = WindowState.Normal;
    private ResizeMode _restoreResizeMode = ResizeMode.CanResize;
    private StationLogDialog? _logDialog;

    public MainWindow(
        string configPath,
        bool? themeOverride = null,
        int refreshMs = 2000,
        bool startFullscreen = false,
        bool shutdownAppOnClose = false,
        IConsoleController? controller = null)
        : this(
            new StationConsoleViewModel(controller ?? new StationConsoleController(configPath), configPath, themeOverride, refreshMs),
            autoStartPolling: true,
            startFullscreen,
            shutdownAppOnClose)
    {
    }

    internal MainWindow(
        StationConsoleViewModel viewModel,
        bool autoStartPolling = false,
        bool startFullscreen = false,
        bool shutdownAppOnClose = false)
    {
        InitializeComponent();
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _autoStartPolling = autoStartPolling;
        _startFullscreen = startFullscreen;
        _shutdownAppOnClose = shutdownAppOnClose;
        DataContext = ViewModel;
        ConsoleWindowIcon.Apply(this);
        SmoothScroll.Attach(this);
    }

    public StationConsoleViewModel ViewModel { get; }

    public bool IsFullscreen => _isFullscreen;

    public bool ShutdownApplicationOnClose { get => _shutdownAppOnClose; }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_startFullscreen) EnterFullscreen();
        if (_autoStartPolling) ViewModel.StartPolling();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _ = ViewModel.StopAsync();
        _logDialog?.Close();
        if (_shutdownAppOnClose)
        {
            Application.Current?.Shutdown();
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11)
        {
            ToggleFullscreen();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _isFullscreen)
        {
            ExitFullscreen();
            e.Handled = true;
        }
    }

    internal void ToggleFullscreen()
    {
        if (_isFullscreen) ExitFullscreen();
        else EnterFullscreen();
    }

    internal void EnterFullscreen()
    {
        if (_isFullscreen) return;
        _restoreWindowStyle = WindowStyle;
        _restoreWindowState = WindowState;
        _restoreResizeMode = ResizeMode;
        _isFullscreen = true;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowState = WindowState.Maximized;
    }

    internal void ExitFullscreen()
    {
        if (!_isFullscreen) return;
        _isFullscreen = false;
        WindowStyle = _restoreWindowStyle;
        ResizeMode = _restoreResizeMode;
        WindowState = WindowState.Normal;
        if (_restoreWindowState == WindowState.Maximized) WindowState = WindowState.Maximized;
    }

    private void OnThemeClick(object sender, RoutedEventArgs e) => ViewModel.ToggleTheme();

    private async void OnClaimEnableClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.SetClaimingAsync(true);
    }

    private async void OnClaimStopClick(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDialog.Show(
                this,
                "停止接单",
                "确认关闭本站云端接单？关闭后，工作台与移动端将看不到本站，也不再派发新单。",
                "停止接单",
                danger: true))
        {
            return;
        }
        await ViewModel.SetClaimingAsync(false);
    }

    private async void OnPauseClick(object sender, RoutedEventArgs e)
    {
        var reason = PauseReasonDialog.Prompt(this, "暂停接单", "请输入暂停原因（可选，如「换纸」「午休」）：");
        if (reason is null) return;
        await ViewModel.PauseAsync(reason);
    }

    private async void OnResumeClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.ResumeAsync();
    }

    private async void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new StationSettingsDialog(ViewModel.Controller, ViewModel.LastCloud)
        {
            Owner = this,
        };
        var result = dialog.ShowDialog();
        if (result == true && !string.IsNullOrWhiteSpace(dialog.SavedMessage))
        {
            await ViewModel.HandleSettingsSavedAsync(dialog.SavedMessage!);
        }
    }

    private void OnLogsClick(object sender, RoutedEventArgs e)
    {
        if (_logDialog is { IsLoaded: true })
        {
            _logDialog.Activate();
            return;
        }
        _logDialog = new StationLogDialog(ViewModel.Controller) { Owner = this };
        _logDialog.Closed += (_, _) => _logDialog = null;
        _logDialog.Show();
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.ManualRefreshAsync();
    }

    private async void OnStartPrintClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.StartSelectedPrintAsync();
    }

    private async void OnQueueSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (QueueGrid.SelectedItem is QueueRow row)
        {
            if (row.IsPlaceholder)
            {
                ViewModel.SelectedQueueItem = null;
                return;
            }
            if (!ReferenceEquals(ViewModel.SelectedQueueItem, row))
            {
                ViewModel.SelectedQueueItem = row;
            }
        }
        else if (ViewModel.SelectedQueueItem is { IsPlaceholder: false })
        {
            ViewModel.SelectedQueueItem = null;
        }
    }

    private async void OnQueueGridDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source) return;
        var row = FindAncestor<DataGridRow>(source);
        if (row?.Item is not QueueRow queueRow || queueRow.IsPlaceholder) return;
        ViewModel.SelectedQueueItem = queueRow;
        if (!ViewModel.CanStartPrint) return;
        await ViewModel.StartSelectedPrintAsync();
        e.Handled = true;
    }

    private async void OnFlipConfirmClick(object sender, RoutedEventArgs e)
    {
        await ViewModel.ConfirmFlipAsync();
    }

    private async void OnFlipSkipClick(object sender, RoutedEventArgs e)
    {
        if (!ConfirmDialog.Show(
                this,
                "跳过第 2 趟",
                "确认跳过本批第 2 趟？（不会判失败，将记入半成品补救）",
                "跳过第 2 趟",
                danger: false))
        {
            return;
        }
        await ViewModel.SkipFlipAsync();
    }

    private async void OnClearFaultClick(object sender, RoutedEventArgs e)
    {
        var fault = ViewModel.LastSnapshot?.Fault?.Trim() ?? "";
        if (fault.Length > 220) fault = fault[..220];
        var message = "确认已现场排查打印机卡纸/缺纸/出纸槽状态，并清除以下 FAULT 标记？\n\n"
                      + (fault.Length > 0 ? fault : "（FAULT 文件存在）");
        if (!ConfirmDialog.Show(this, "清除 FAULT 故障标记", message, "清除故障", danger: true))
        {
            return;
        }
        await ViewModel.ClearFaultAsync();
    }

    private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        while (node is not null)
        {
            if (node is T match) return match;
            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }
        return null;
    }
}
