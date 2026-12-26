using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Hn.Desktop.ViewModels;

namespace Hn.Desktop.Interaction;

/// <summary>
/// 主窗口手动双面翻纸确认窗：只驱动 PrintSprintCoordinator；第 2 趟只认操作员点击 ContinueButton；
/// 跳过/直接关窗走补救台账（QuerySkipCurrentAsync），不发第 2 趟、不计失败。
/// </summary>
public partial class ManualDuplexWindow : Window
{
    private readonly PrintSprintCoordinator _coordinator;
    private readonly DispatcherTimer _timer;
    private bool _allowClose;
    private readonly Stopwatch _elapsed = new();

    public ManualDuplexWindow(PrintSprintCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) =>
        {
            Refresh();
            _timer.Start();
            // 焦点落状态文本而不是按钮：回车/空格不替操作员做第 2 趟决定。
            StatusBlock.Focus();
        };
        Closing += OnWindowClosing;
        Closed += (_, _) => _timer.Stop();
    }

    public bool ContinueEnabled => ContinueButton.IsEnabled;

    private void Refresh()
    {
        var snapshot = _coordinator.CurrentSnapshot;
        var orderNumber = (_coordinator.CurrentJob?.OrderNumber ?? "").Trim();
        OrderNumberBlock.Text = orderNumber.Length > 0 ? "订单：" + orderNumber : "";
        OrderNumberBlock.Visibility = orderNumber.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (snapshot.Phase == PrintJobPhase.AwaitingOperator && !_elapsed.IsRunning) _elapsed.Start();
        if (snapshot.Phase is PrintJobPhase.Completed or PrintJobPhase.Failed or PrintJobPhase.Skipped) _elapsed.Stop();
        var estimate = _coordinator.LastManualTiming?.EstimateSeconds ?? 0;
        TimerBlock.Text = estimate > 0
            ? $"已用 {_elapsed.Elapsed:hh\\:mm\\:ss} / 预计 {TimeSpan.FromSeconds(estimate):hh\\:mm\\:ss}"
            : $"已用 {_elapsed.Elapsed:hh\\:mm\\:ss}";
        StatusBlock.Text = snapshot.Phase switch
        {
            PrintJobPhase.AwaitingOperator => "第 1 趟已发出 · 等待操作员翻纸确认",
            PrintJobPhase.ReadyForPass2 => "已确认继续 · 正在发送第 2 趟…",
            PrintJobPhase.Running => "正在打印…",
            PrintJobPhase.Completed => "手动双面已完成。",
            PrintJobPhase.Skipped => "已跳过：半成品已交补救台账，不算失败。",
            PrintJobPhase.Failed => "打印失败：" + (snapshot.Error ?? "未知错误"),
            _ => snapshot.Phase.ToString(),
        };
        DetailBlock.Text = $"文件：{snapshot.Label ?? "-"}\n已发送面数：{snapshot.PagesSent}（第 1 趟）";
        HintBlock.Text = snapshot.Phase == PrintJobPhase.AwaitingOperator
            ? (snapshot.ContinueEnabled ? "可以点击「继续打第 2 趟」（点击即表示第 1 趟结束）。" : "请先把第 1 趟的纸出完、翻纸放回；按钮变亮前不可继续。")
            : "";
        ContinueButton.IsEnabled = snapshot.Phase == PrintJobPhase.AwaitingOperator && snapshot.ContinueEnabled;
        SkipButton.IsEnabled = snapshot.Phase == PrintJobPhase.AwaitingOperator;
    }

    private async void OnContinueClick(object sender, RoutedEventArgs e)
    {
        ContinueButton.IsEnabled = false;
        SkipButton.IsEnabled = false;
        _timer.Stop();
        var snapshot = await _coordinator.ContinuePass2Async();
        if (snapshot.Phase is PrintJobPhase.Completed or PrintJobPhase.Failed or PrintJobPhase.Skipped)
        {
            _allowClose = true;
            Close();
            return;
        }

        _timer.Start();
        Refresh();
    }

    private async void OnSkipClick(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        await _coordinator.SkipCurrentAsync();
        _allowClose = true;
        Close();
    }

    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose) return;
        if (_coordinator.CurrentSnapshot.Phase != PrintJobPhase.AwaitingOperator) return;
        e.Cancel = true;
        _allowClose = true;
        _timer.Stop();
        await _coordinator.SkipCurrentAsync();
        Close();
    }
}
