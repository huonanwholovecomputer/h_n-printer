using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Hn.Core.Interaction;

namespace Hn.Desktop.Interaction;

/// <summary>
/// 翻纸窗**预演**：只把 <see cref="ManualDuplexSession"/> 的状态机接到界面上，
/// 不送纸、不调 spooler、不写文件。目的是在 UI 重写之前先把硬规矩 12 的手感与
/// 边界做成可点、可无头验收的东西（<c>--selftest</c> 第 13 条）。
///
/// 时钟从外部注入：真实窗口传 <see cref="Stopwatch"/>，自检传假时钟，这样
/// 「40s × 60% + 5s = 29s 才解锁」「到点不自动打」都能在毫秒内测完。
/// </summary>
public partial class FlipSimulatorWindow : Window
{
    private readonly DispatcherTimer _timer;

    /// <param name="clock">单调秒表；null ⇒ 内部 Stopwatch。</param>
    /// <param name="autoTick">是否在窗口显示后每 200ms 自动刷新（自检传 false）。</param>
    public FlipSimulatorWindow(Func<double>? clock = null, bool autoTick = true)
    {
        InitializeComponent();
        var sw = Stopwatch.StartNew();
        Session = new ManualDuplexSession(clock ?? (() => sw.Elapsed.TotalSeconds));

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Refresh();
        if (autoTick)
        {
            Loaded += (_, _) =>
            {
                // 焦点放在窗口内容本身（不是任何一个按钮）：回车/空格不许替操作员做决定。
                // 对应 gui.ManualDuplexDialog.showEvent 的 setFocus(Qt.OtherFocusReason)。
                StatusBlock.Focus();
                Keyboard.Focus(StatusBlock);
                _timer.Start();
            };
            Closed += (_, _) => _timer.Stop();
        }

        StartDemo();
    }

    public ManualDuplexSession Session { get; }

    /// <summary>自检读这个（= 按钮真实可点状态，不是另存一个布尔）。</summary>
    public bool ContinueEnabled => ContinueButton.IsEnabled;

    public bool SkipEnabled => SkipButton.IsEnabled;

    public string CountdownText => CountdownBlock.Text;

    /// <summary>
    /// 演示参数取现场最常见的形态：40 秒预估、档案 60%、人工翻页准备 5 秒 ⇒ 29 秒解锁。
    /// </summary>
    public void StartDemo(double estimateSeconds = 40.0, double gateRatio = 0.6, double gateExtra = 5.0)
    {
        Session.Announce(estimateSeconds, gateRatio, gateExtra);
        Refresh();
    }

    public bool ClickContinue()
    {
        var advanced = Session.TryContinue();
        Refresh();
        return advanced;
    }

    public void ClickSkip()
    {
        Session.Skip();
        Refresh();
    }

    /// <summary>
    /// 顶部「订单号：…」。空串/空白 ⇒ 整行隐藏，**不留「订单号：」空壳**
    /// （对应 gui.ManualDuplexDialog.set_order_number，2026-12-02 用户要求）。
    /// </summary>
    public void SetOrderNumber(string? orderNumber)
    {
        var text = (orderNumber ?? string.Empty).Trim();
        OrderBlock.Text = text.Length == 0 ? string.Empty : $"订单号：{text}";
        OrderBlock.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// 操作员关窗（供自检与宿主调用；真实关窗走 <see cref="OnClosing"/>）。
    /// 第 1 趟中 / 翻纸态 = 跳过；等待态、确认态、第 2 趟中关窗不判跳过（状态机里判断）。
    /// </summary>
    public void CloseFromOperator()
    {
        Session.RequestClose();
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // 关窗语义唯一入口：Session.RequestClose 只在 Pass1/Flip 记跳过。
        Session.RequestClose();
        base.OnClosing(e);
    }

    public void Refresh()
    {
        var snap = Session.Snapshot();
        StatusBlock.Text = snap.Mode switch
        {
            DuplexSessionMode.Idle => "尚未开始。",
            DuplexSessionMode.Waiting => "⏸ 请等待上一个任务完成…（上一批的纸还在出）",
            DuplexSessionMode.Pass1 => "① 正在送第 1 趟…（纸数够、出齐就点「继续打第 2 趟」）",
            DuplexSessionMode.Flip => "② 第 1 趟的数据已全部送进打印队列 —— 请确认纸已出齐、翻纸",
            DuplexSessionMode.Pass2 => "③ 正在打印第 2 趟…（请勿再动纸叠）",
            DuplexSessionMode.Skipped => "⏭ 已跳过：第 1 趟打出的纸是半成品，请人工处理（不算失败）",
            DuplexSessionMode.Prev2 => "⏳ 上一个打印任务的第 2 趟可能正在进行中…",
            DuplexSessionMode.Prev2Confirmed => "✔ 已确认上一个任务完成，本批马上开始",
            _ => "手动双面批次已结束",
        };

        DetailBlock.Text = snap.EstimateSeconds > 0
            ? $"⏱ 第 1 趟{(snap.Pass1Frozen ? "用时" : "已用")} {Format(snap.Pass1Frozen ? snap.Pass1FinalSeconds : snap.Pass1SeenSeconds)}"
              + $" / 预计 {Format(snap.EstimateSeconds)}"
            : $"⏱ 第 1 趟{(snap.Pass1Frozen ? "用时" : "已用")} {Format(snap.Pass1Frozen ? snap.Pass1FinalSeconds : snap.Pass1SeenSeconds)}";

        if (snap.GateWaitSeconds > 0)
        {
            var ratioPercent = (int)Math.Round(Session.GateRatio * 100.0);
            CountdownBlock.Text =
                $"🔒 放行比例 {ratioPercent}%：还要 {Format(snap.GateWaitSeconds)} 才允许按"
                + "「继续打第 2 趟」（第 1 趟还在出纸，防误触）";
        }
        else if (snap.FlipTimeoutSeconds > 0 && snap.FlipLeftSeconds > 0 && !snap.Pass1Frozen)
        {
            CountdownBlock.Text = $"⏳ 翻纸确认还剩 {Format(snap.FlipLeftSeconds)}（超时按跳过处理）";
        }
        else
        {
            CountdownBlock.Text = string.Empty;
        }

        FinalBlock.Text = snap.Pass1Frozen
            ? $"第 1 趟最终用时：{Format(snap.Pass1FinalSeconds)}（冻结 {(Session.Pass1FrozenByClick ? "于操作员点击" : "于异常收尾")}）"
              + (Session.Pass1MeasuredSeconds > 0
                  ? $" · 打印实测 {Format(Session.Pass1MeasuredSeconds)}（只做标注，不改数字）"
                  : string.Empty)
            : string.Empty;

        ContinueButton.IsEnabled = snap.ContinueEnabled;
        // 第 2 趟中 / 已确认上一批 ⇒ 不许再点；Skipped/Done 时这个按钮变成「关闭」。
        SkipButton.IsEnabled = snap.Mode is not (DuplexSessionMode.Pass2 or DuplexSessionMode.Prev2Confirmed);
        SkipButton.Content = snap.Mode is DuplexSessionMode.Skipped or DuplexSessionMode.Done
            ? "关闭"
            : "⏭ 跳过本任务";
    }

    private void OnContinueClick(object sender, RoutedEventArgs e) => ClickContinue();

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        if (Session.Mode is DuplexSessionMode.Skipped or DuplexSessionMode.Done)
        {
            CloseFromOperator();
            return;
        }

        ClickSkip();
    }

    private void OnRestartClick(object sender, RoutedEventArgs e)
    {
        StartDemo();
        _timer.Start();
    }

    private static string Format(double seconds)
    {
        var total = (int)Math.Round(Math.Max(0.0, seconds));
        return $"{total / 60:00}:{total % 60:00}";
    }
}
