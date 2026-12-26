using System.Windows;
using System.Windows.Threading;

namespace Hn.Desktop.Interaction;

/// <summary>
/// D-4 上一单仍在出纸确认窗：在上一单第 2 趟出纸观察窗（预估 + 宽限）内尝试开始下一单时弹出。
///   · 确定上一单已完成：操作员看过出纸槽确认上一单出完 → 可信耗时写回本机速度样本后放行；
///   · 跳过本批：本单一个字节都还没发给打印机，不产生半成品纸、不报失败；
///   · 倒计时结束自动放行：不记速度样本（无人看见纸的耗时不可信）；
///   · 本窗无默认按钮（关闭 X 视为跳过本批），不提供任何「继续打第 2 趟」按钮（硬规矩 12 只属于手动翻纸窗）。
/// </summary>
public partial class PrevOrderDialog : Window
{
    private readonly DispatcherTimer _timer;
    private readonly DateTime _deadline;
    private readonly double _estimateSeconds;
    private bool _finished;

    /// <summary>confirmed = 操作员确认出完；skipped = 跳过本批/关窗；expired = 到点自动放行。</summary>
    public string Outcome { get; private set; } = "skipped";

    public PrevOrderDialog(string? orderNumber, string? previousLabel, double estimateSeconds, double graceSeconds = 30)
    {
        InitializeComponent();
        _estimateSeconds = double.IsFinite(estimateSeconds) && estimateSeconds > 0 ? estimateSeconds : 0;
        var window = _estimateSeconds > 0 ? _estimateSeconds + Math.Max(0, graceSeconds) : Math.Max(5, graceSeconds);
        _deadline = DateTime.UtcNow.AddSeconds(window);
        var order = (orderNumber ?? "").Trim();
        OrderText.Text = order.Length > 0 ? "上一单订单：" + order : "上一单（订单号未记录）";
        DetailText.Text = $"上一单文件：{(string.IsNullOrWhiteSpace(previousLabel) ? "（未记录）" : previousLabel)} · 第 2 趟预估 {(_estimateSeconds > 0 ? $"{_estimateSeconds:0.#} 秒" : "未知")} · 宽限 {Math.Max(0, graceSeconds):0} 秒";
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => Tick();
        Loaded += (_, _) =>
        {
            Tick();
            _timer.Start();
            // 无默认按钮：焦点放到说明文本/窗口，避免回车/空格替操作员放行。
            ConfirmButton.Focusable = true;
            SkipButton.Focusable = true;
            StatusText.Focusable = true;
            StatusText.Focus();
        };
        Closed += (_, _) => _timer.Stop();
    }

    private void Tick()
    {
        if (_finished) return;
        var remaining = _deadline - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            _finished = true;
            Outcome = "expired";
            _timer.Stop();
            StatusText.Text = "倒计时到点：按无人值守安全策略自动放行下一单（本次不记速度样本）。";
            Close();
            return;
        }

        TimerText.Text = $"距自动放行 {remaining:mm\\:ss}";
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (_finished) return;
        _finished = true;
        Outcome = "confirmed";
        _timer.Stop();
        StatusText.Text = "已确认上一单出纸完成：放行下一单。";
        Close();
    }

    private void OnSkipClick(object sender, RoutedEventArgs e)
    {
        if (_finished) return;
        _finished = true;
        Outcome = "skipped";
        _timer.Stop();
        StatusText.Text = "已跳过本批：本单未向打印机发送任何字节。";
        Close();
    }
}
