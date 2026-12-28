using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Core.Interaction;
using Hn.Desktop.ViewModels;

namespace Hn.Desktop.Interaction;

/// <summary>
/// 主窗口手动双面翻纸确认窗（硬规矩 12 &amp; 13）：
///   · 直接读取 PrintSprintCoordinator.ActiveManualSession 的真实第 1 趟已用秒数、闸门等待与 600s 超时倒计时；
///   · 第 2 趟只认操作员点击 ContinueButton；超时自动归零按跳过入补救台账（不计失败、绝不自动发第 2 趟）；
///   · 跳过/直接关窗走补救台账（SkipCurrentAsync），不发第 2 趟、不计失败。
/// </summary>
public partial class ManualDuplexWindow : Window
{
    private const double Pass1GraceSeconds = 30.0;
    private readonly PrintSprintCoordinator _coordinator;
    private readonly DispatcherTimer _timer;
    private bool _allowClose;
    private bool _autoSkipping;
    private readonly Stopwatch _fallbackElapsed = new();

    public ManualDuplexWindow(PrintSprintCoordinator coordinator)
    {
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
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

    private async void Refresh()
    {
        var snapshot = _coordinator.CurrentSnapshot;
        var session = _coordinator.ActiveManualSession;
        session?.Tick();
        var sessionSnap = session?.Snapshot();

        var orderNumber = (_coordinator.CurrentJob?.OrderNumber ?? "").Trim();
        OrderNumberBlock.Text = orderNumber.Length > 0 ? "订单：" + orderNumber : "";
        OrderNumberBlock.Visibility = orderNumber.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        double elapsedSec;
        double estimate;
        if (sessionSnap is { } s)
        {
            elapsedSec = s.Pass1Frozen ? s.Pass1FinalSeconds : s.Pass1SeenSeconds;
            estimate = s.EstimateSeconds > 0 ? s.EstimateSeconds : (_coordinator.LastManualTiming?.EstimateSeconds ?? 0);
        }
        else
        {
            if (snapshot.Phase == PrintJobPhase.AwaitingOperator && !_fallbackElapsed.IsRunning) _fallbackElapsed.Start();
            if (snapshot.Phase is PrintJobPhase.Completed or PrintJobPhase.Failed or PrintJobPhase.Skipped) _fallbackElapsed.Stop();
            elapsedSec = _fallbackElapsed.Elapsed.TotalSeconds;
            estimate = _coordinator.LastManualTiming?.EstimateSeconds ?? 0;
        }

        TimerBlock.Text = estimate > 0
            ? $"已用 {FormatMmSs(elapsedSec)} / 预计 {FormatMmSs(estimate)}"
            : $"已用 {FormatMmSs(elapsedSec)}";
        TimerBlock.Foreground = ResolveTimerBrush(elapsedSec, estimate);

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

        var flipLeftText = "";
        if (snapshot.Phase == PrintJobPhase.AwaitingOperator && session is { FlipReported: true })
        {
            var left = session.FlipLeftSeconds;
            flipLeftText = $"\n翻纸确认剩余：{FormatMmSs(left)}（归零后自动按跳过入补救台账，不会自动打第 2 趟）";
            if (left <= 0 && !_autoSkipping)
            {
                _autoSkipping = true;
                _timer.Stop();
                ContinueButton.IsEnabled = false;
                SkipButton.IsEnabled = false;
                HintBlock.Text = "等待翻纸确认已超时：正在自动转入半成品补救台账…";
                await _coordinator.SkipCurrentAsync().ConfigureAwait(true);
                _allowClose = true;
                Close();
                return;
            }
        }

        DetailBlock.Text = $"文件：{snapshot.Label ?? "-"}\n已发送面数：{snapshot.PagesSent}（第 1 趟）{flipLeftText}";
        if (snapshot.Phase == PrintJobPhase.AwaitingOperator)
        {
            if (snapshot.ContinueEnabled)
            {
                HintBlock.Text = "可以点击「继续打第 2 趟」（点击即表示第 1 趟结束）。";
            }
            else if (sessionSnap is { GateWaitSeconds: > 0 } waitSnap)
            {
                HintBlock.Text = $"请先把第 1 趟的纸出完、翻纸放回；约 {Math.Ceiling(waitSnap.GateWaitSeconds):0} 秒后放开继续按钮。";
            }
            else
            {
                HintBlock.Text = "请先把第 1 趟的纸出完、翻纸放回；按钮变亮前不可继续。";
            }
        }
        else
        {
            HintBlock.Text = "";
        }

        ContinueButton.IsEnabled = snapshot.Phase == PrintJobPhase.AwaitingOperator && snapshot.ContinueEnabled;
        SkipButton.IsEnabled = snapshot.Phase == PrintJobPhase.AwaitingOperator;
    }

    private Brush ResolveTimerBrush(double elapsedSec, double estimateSec)
    {
        string key;
        if (estimateSec <= 0 || elapsedSec <= estimateSec)
        {
            key = "SuccessBrush";
        }
        else if (elapsedSec <= estimateSec + Pass1GraceSeconds)
        {
            key = "WarningBrush";
        }
        else
        {
            key = "DangerBrush";
        }

        return TryFindResource(key) as Brush ?? Foreground;
    }

    private static string FormatMmSs(double seconds)
    {
        var total = Math.Max(0, (int)Math.Floor(seconds));
        var hours = total / 3600;
        var minutes = (total % 3600) / 60;
        var secs = total % 60;
        return hours > 0 ? $"{hours:D2}:{minutes:D2}:{secs:D2}" : $"{minutes:D2}:{secs:D2}";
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
