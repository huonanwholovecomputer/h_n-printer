using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Hn.Core.Batching;

namespace Hn.Desktop.Interaction;

/// <summary>空白页拆单 · 询问阶段载荷（文案口径由 BlankSplit 唯一提供，窗口不重算）。</summary>
public sealed record SplitBlankAskPayload(
    string Hint,
    double Percent,
    int Sheets,
    int Blanks,
    int Singles,
    int Duplex,
    bool ManualDuplex = true,
    double Threshold = 0.40,
    int MinBlanks = 30);

/// <summary>空白页拆单 · 正在打印某一批（第 1/2 批单面组，或第 2/2 批双面组）。</summary>
public sealed record SplitBlankPrintingPayload(int Files, int Sheets);

/// <summary>空白页拆单 · 单面组已出完，请确认取走再开始第 2 批。</summary>
public sealed record SplitBlankPickupPayload(int Files, int Sheets, bool ManualDuplex = true);

/// <summary>大作业分块 · 正在打印第 Index/Total 块（本块 Sides 面，整单 AllSides 面）。</summary>
public sealed record SplitBigJobPrintingPayload(int Index, int Total, int Sides, int AllSides);

/// <summary>大作业分块 · 第 IndexDone 块已出完，等操作员确认是否开始第 NextIndex 块。</summary>
public sealed record SplitBigJobWaitPayload(
    int IndexDone,
    int Total,
    int NextIndex,
    int SidesDone,
    int NextSides,
    int AllSides,
    bool Drained = true);

/// <summary>
/// 拆单打印常驻窗（2026-12-31 同步 Python SplitPrintDialog）：
///   · 空白页拆单：ask（询问）→ printing_simplex（第 1/2 批）→ pickup（确认取走）→ printing_rest（第 2/2 批）；
///   · 大作业分块：big_printing（第 k/N 块）→ big_wait（第 k 块已出完，确认开始第 k+1 块）；
///   · 一个窗口、两种模式、按阶段切换；窗口只发事件（SplitChoice / PickupChoice / ChunkContinue）给主窗口，
///     不直接持有打印线程，方便单独渲染/验收；
///   · 关窗语义与旧确认框一致、绝不擅自开始打印：ask 阶段关窗 = 仍一次打完；pickup 阶段关窗 = 还没取走，照打；
///     打印中 / 等待下一块确认（big_wait）关窗无效（不能拿关窗代替确认或取消）。
/// </summary>
public partial class SplitPrintDialog : Window
{
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private long? _elapsedOverrideMs;
    private bool _busy;
    private bool _forceClose;
    private int _nextChunk;

    public SplitPrintDialog()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => TickClock();
        Loaded += (_, _) =>
        {
            FocusCurrentStage();
            if (_timer.IsEnabled) TickClock();
        };
    }

    /// <summary>询问阶段点「拆成两次（推荐）」或「仍一次打完」（关闭/X/Esc 亦为 whole）：(choice, remember)。</summary>
    public event Action<string, bool>? SplitChoice;

    /// <summary>取纸确认：true = 已取走（扣台账、开始第 2 批）；false = 还没取走，照打（不扣台账、继续）。</summary>
    public event Action<bool>? PickupChoice;

    /// <summary>大作业分块：true = 开始打印下一块；false = 停止后续分块。</summary>
    public event Action<bool>? ChunkContinue;

    // 只读状态（验收/渲染用）
    public string CurrentMode { get; private set; } = "idle";       // idle / blank / big_job
    public string CurrentStage { get; private set; } = "idle";      // ask / printing_simplex / pickup / printing_rest / big_printing / big_wait / done
    public bool IsBusy => _busy;
    public string PrimaryText => PrimaryButton.Content?.ToString() ?? "";
    public string SecondaryText => SecondaryButton.Content?.ToString() ?? "";
    public string StatusTextValue => StatusText.Text;
    public string DetailTextValue => DetailText.Text;
    public string HintTextValue => HintText.Text;
    public string StepsText => string.Join(" ", StepsPanel.Children.OfType<TextBlock>().Select(tb => tb.Text));

    // ── 空白页拆单：四个阶段 ────────────────────────────────────────────────

    public void ShowBlankAsk(SplitBlankAskPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        SetMode("blank", "ask");
        Title = "空白页拆单打印";
        TitleText.Text = "空白页拆单打印";
        RenderBlankSteps("ask");
        StatusText.Text = "这一单要拆成两次打印吗？";
        var head = BlankSplit.AskHead(payload.Hint, payload.Percent, payload.Sheets, payload.Blanks);
        DetailText.Text = $"{head}\n只需单面的文件 {payload.Singles} 个，需要双面的文件 {payload.Duplex} 个。";
        var (how, good, cost) = BlankSplit.SplitCopy(payload.ManualDuplex);
        WhyText.Text = string.Join("\n", new[] { how, good, cost }.Where(t => !string.IsNullOrEmpty(t)));
        WhyText.Visibility = Visibility.Visible;
        HintText.Text = "确认后先打印只需单面的那一批；这一叠全部出纸后，会在这个窗口请你确认取走，再开始打印双面文件。";
        HintText.Visibility = Visibility.Visible;
        RememberCheck.IsChecked = false;
        RememberCheck.Visibility = Visibility.Visible;
        ProgressBox.Visibility = Visibility.Collapsed;
        StopClock();
        ShowPrimary("拆成两次（推荐）", enabled: true, isDefault: true);
        ShowSecondary("仍一次打完", enabled: true);
        FocusCurrentStage();
    }

    public void ShowBlankPrinting(string phase, SplitBlankPrintingPayload payload, TimeSpan? elapsedOverride = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var rest = string.Equals(phase, "rest", StringComparison.Ordinal);
        var stage = rest ? "printing_rest" : "printing_simplex";
        SetMode("blank", stage);
        Title = "空白页拆单打印";
        TitleText.Text = "空白页拆单打印";
        RenderBlankSteps(stage);
        if (rest)
        {
            StatusText.Text = "正在打印第 2/2 批：需要双面的文件";
            HintText.Text = "正在打印，请稍候；需要人工翻纸时由「手动双面打印」常驻窗接手，翻纸确认不会丢。";
        }
        else
        {
            StatusText.Text = "正在打印第 1/2 批：只需单面的文件";
            HintText.Text = "正在打印，请稍候；这一叠全部出纸后会在这个窗口请你确认取走，再开始打印双面文件。";
        }

        DetailText.Text = $"{payload.Files} 个文件 · 共 {payload.Sheets} 张纸";
        WhyText.Visibility = Visibility.Collapsed;
        HintText.Visibility = Visibility.Visible;
        RememberCheck.Visibility = Visibility.Collapsed;
        ProgressBox.Visibility = Visibility.Visible;
        ProgressBar.Maximum = 1000;
        ProgressBar.Value = 0;
        ProgressText.Text = "已送 0 / — 面";
        StartClock(elapsedOverride);
        ShowPrimary("正在打印，请稍候…", enabled: false, isDefault: false);
        SecondaryButton.Visibility = Visibility.Collapsed;
        FocusCurrentStage();
    }

    public void ShowBlankPickup(SplitBlankPickupPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        SetMode("blank", "pickup");
        Title = "空白页拆单打印";
        TitleText.Text = "空白页拆单打印";
        RenderBlankSteps("pickup");
        StatusText.Text = "单面组已打完，请把这一叠取走";
        DetailText.Text = $"只需单面的 {payload.Files} 个文件已经打完（约 {payload.Sheets} 张），正落在出纸槽里。\n"
            + BlankSplit.PickupCopy(payload.ManualDuplex);
        WhyText.Visibility = Visibility.Collapsed;
        HintText.Text = "点「已取走，开始打印双面文件」后才会开始第 2 批；不取也能继续打，只是双面那几份会压在上面，取纸时容易混。";
        HintText.Visibility = Visibility.Visible;
        RememberCheck.Visibility = Visibility.Collapsed;
        ProgressBox.Visibility = Visibility.Collapsed;
        StopClock();
        ShowPrimary("已取走，开始打印双面文件", enabled: true, isDefault: true);
        ShowSecondary("还没取走，照打", enabled: true);
        FocusCurrentStage();
    }

    // ── 大作业分块：同一窗口，逐块确认 ──────────────────────────────────────

    public void ShowBigJobPrinting(SplitBigJobPrintingPayload payload, TimeSpan? elapsedOverride = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        SetMode("big_job", "big_printing");
        var idx = Math.Max(1, payload.Index);
        var total = Math.Max(1, payload.Total);
        var sides = Math.Max(0, payload.Sides);
        var allSides = Math.Max(0, payload.AllSides);
        Title = "大作业分块打印";
        TitleText.Text = "大作业分块打印";
        RenderChunkSteps(total, idx - 1, idx, 0);
        StatusText.Text = $"正在打印第 {idx} / {total} 块（本块 {sides} 面）";
        DetailText.Text = allSides > 0
            ? $"整单共 {allSides} 面，超过阈值后自动分为 {total} 块；一块的纸出完、落进出纸槽后才会发下一块。"
            : "一块的纸出完、落进出纸槽后才会发下一块。";
        WhyText.Visibility = Visibility.Collapsed;
        HintText.Text = "正在打印，请稍候；本块出完后会在本窗口由你确认是否开始下一块。";
        HintText.Visibility = Visibility.Visible;
        RememberCheck.Visibility = Visibility.Collapsed;
        ProgressBox.Visibility = Visibility.Visible;
        ProgressBar.Maximum = 1000;
        ProgressBar.Value = 0;
        ProgressText.Text = "已送 0 / — 面";
        StartClock(elapsedOverride);
        ShowPrimary("正在打印，请稍候…", enabled: false, isDefault: false);
        SecondaryButton.Visibility = Visibility.Collapsed;
        FocusCurrentStage();
    }

    public void ShowBigJobWait(SplitBigJobWaitPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        SetMode("big_job", "big_wait");
        var done = Math.Max(1, payload.IndexDone);
        var total = Math.Max(1, payload.Total);
        var nxt = Math.Max(done + 1, payload.NextIndex);
        var sidesDone = Math.Max(0, payload.SidesDone);
        var nextSides = Math.Max(0, payload.NextSides);
        _nextChunk = nxt;
        Title = "大作业分块打印";
        TitleText.Text = "大作业分块打印";
        RenderChunkSteps(total, done, 0, nxt);
        StatusText.Text = $"第 {done} / {total} 块已出完（{sidesDone} 面）";
        DetailText.Text = $"这一块的纸已全部落进出纸槽。确认纸叠正常后，再开始打印下一块（第 {nxt} / {total} 块，{nextSides} 面）。";
        WhyText.Visibility = Visibility.Collapsed;
        HintText.Text = "点下面的按钮才会开始下一块，不会自动继续。";
        HintText.Visibility = Visibility.Visible;
        RememberCheck.Visibility = Visibility.Collapsed;
        StopClock();
        ShowPrimary($"开始打印第 {nxt} / {total} 块", enabled: true, isDefault: false);
        SecondaryButton.Visibility = Visibility.Collapsed;
        FocusCurrentStage();
    }

    // ── 进度 / 收尾 ─────────────────────────────────────────────────────────

    /// <summary>主窗口进度回调转进来：只在打印阶段刷新进度条。</summary>
    public void SetProgress(int current, int total)
    {
        if (CurrentStage is not ("printing_simplex" or "printing_rest" or "big_printing"))
        {
            return;
        }

        var tot = Math.Max(1, total);
        var cur = Math.Clamp(current, 0, tot);
        ProgressBar.Maximum = tot;
        ProgressBar.Value = cur;
        ProgressText.Text = $"已送 {cur} / {tot} 面";
    }

    /// <summary>整单结束 / 被取消：停表并收窗（不销毁，下一批复用）。</summary>
    public void Finish()
    {
        StopClock();
        _busy = false;
        CurrentMode = "idle";
        CurrentStage = "done";
        _nextChunk = 0;
        Hide();
    }

    /// <summary>测试 / 渲染用：写死「已用 mm:ss」示例文字（真实流程由 DispatcherTimer 走秒）。</summary>
    internal void SetElapsedForSnapshot(TimeSpan elapsed)
    {
        _elapsedOverrideMs = Math.Max(0, (long)Math.Round(elapsed.TotalMilliseconds));
        ElapsedText.Visibility = Visibility.Visible;
        TickClock();
    }

    /// <summary>程序退出 / 自检清理：真正关闭窗口（绕过关窗守卫）。</summary>
    internal void CloseForShutdown()
    {
        _forceClose = true;
        _timer.Stop();
        try
        {
            Close();
        }
        catch (InvalidOperationException)
        {
        }
    }

    // ── 按钮 / 关窗 ─────────────────────────────────────────────────────────

    private void OnPrimaryClick(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        switch (CurrentStage)
        {
            case "ask":
            {
                var remember = RememberCheck.IsChecked == true;
                SetBusy("正在开始打印第 1 批…");
                SplitChoice?.Invoke("split", remember);
                break;
            }
            case "pickup":
                SetBusy("正在开始打印第 2 批…");
                PickupChoice?.Invoke(true);
                break;
            case "big_wait":
            {
                var nxt = _nextChunk;
                SetBusy(nxt > 0 ? $"正在开始打印第 {nxt} 块…" : "正在开始打印下一块…");
                ChunkContinue?.Invoke(true);
                break;
            }
        }
    }

    private void OnSecondaryClick(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        switch (CurrentStage)
        {
            case "ask":
                _busy = true;
                Hide();
                SplitChoice?.Invoke("whole", false);
                break;
            case "pickup":
                SetBusy("继续打印第 2 批（未取走）…");
                PickupChoice?.Invoke(false);
                break;
        }
    }

    /// <summary>关窗语义：返回 true = 已接受（隐藏）；false = 忽略（打印中 / 等待确认下一块 / 已发出回执）。</summary>
    internal bool HandleUserClose()
    {
        if (CurrentStage is "printing_simplex" or "printing_rest" or "big_printing" or "big_wait")
        {
            return false;
        }

        if (_busy)
        {
            return false;
        }

        if (CurrentStage == "ask")
        {
            _busy = true;
            Hide();
            SplitChoice?.Invoke("whole", false);
            return true;
        }

        if (CurrentStage == "pickup")
        {
            _busy = true;
            Hide();
            PickupChoice?.Invoke(false);
            return true;
        }

        return true;
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_forceClose)
        {
            return;
        }

        // 常驻窗：用户点 X 不销毁窗口，只按阶段语义处理（hide 或忽略）。
        e.Cancel = true;
        HandleUserClose();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            HandleUserClose();
            e.Handled = true;
            return;
        }

        // big_wait：只能点按钮确认，回车不代替点击（防误触开始下一块）。
        if (e.Key == Key.Enter && CurrentStage == "big_wait")
        {
            e.Handled = true;
        }
    }

    // ── 内部辅助 ───────────────────────────────────────────────────────────

    private void SetMode(string mode, string stage)
    {
        CurrentMode = mode;
        CurrentStage = stage;
        _busy = false;
        _nextChunk = 0;
    }

    private void ShowPrimary(string text, bool enabled, bool isDefault)
    {
        PrimaryButton.Content = text;
        PrimaryButton.IsEnabled = enabled;
        PrimaryButton.IsDefault = isDefault;
        PrimaryButton.Visibility = Visibility.Visible;
    }

    private void ShowSecondary(string text, bool enabled)
    {
        SecondaryButton.Content = text;
        SecondaryButton.IsEnabled = enabled;
        SecondaryButton.Visibility = Visibility.Visible;
    }

    private void SetBusy(string text)
    {
        _busy = true;
        PrimaryButton.Content = text;
        PrimaryButton.IsEnabled = false;
        PrimaryButton.IsDefault = false;
        SecondaryButton.Visibility = Visibility.Collapsed;
        RememberCheck.Visibility = Visibility.Collapsed;
    }

    private void RenderBlankSteps(string activeStage)
    {
        StepsPanel.Children.Clear();
        var order = new[] { "ask", "printing_simplex", "pickup", "printing_rest" };
        var labels = new[] { "确认拆单", "打印单面组", "取走并确认", "打印双面组" };
        var cur = Array.IndexOf(order, activeStage);
        for (var i = 0; i < order.Length; i++)
        {
            var state = i < cur ? "done" : i == cur ? "active" : "todo";
            AddStep(labels[i], state);
        }
    }

    private void RenderChunkSteps(int total, int doneUpto, int active, int waiting)
    {
        StepsPanel.Children.Clear();
        total = Math.Max(0, total);
        if (total <= 8)
        {
            for (var i = 1; i <= total; i++)
            {
                var state = i <= doneUpto
                    ? "done"
                    : waiting != 0 && i == waiting
                        ? "wait"
                        : i == active ? "active" : "todo";
                AddStep($"第{i}块", state);
            }

            return;
        }

        AddStep($"共 {total} 块", "done");
        if (doneUpto > 0) AddStep($"已完成 {doneUpto} 块", "done");
        if (active > 0) AddStep($"正在第 {active} 块", "active");
        if (waiting > 0) AddStep($"第 {waiting} 块待确认", "wait");
    }

    private void AddStep(string text, string state)
    {
        var icon = state switch
        {
            "done" => "√",
            "active" => "●",
            "wait" => "◆",
            _ => "○",
        };
        var brushKey = state switch
        {
            "done" => "SuccessBrush",
            "active" => "AccentBrush",
            "wait" => "WarningBrush",
            _ => "DisabledForegroundBrush",
        };
        var block = new TextBlock
        {
            Text = icon + " " + text,
            Margin = new Thickness(0, 0, 14, 0),
            FontSize = 13,
            FontWeight = state is "active" or "wait" ? FontWeights.SemiBold : FontWeights.Normal,
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        StepsPanel.Children.Add(block);
    }

    private void FocusCurrentStage()
    {
        if (!IsLoaded)
        {
            return;
        }

        if (CurrentStage is "ask" or "pickup")
        {
            PrimaryButton.Focus();
        }
        else
        {
            StatusText.Focus();
        }
    }

    private void StartClock(TimeSpan? elapsedOverride)
    {
        _timer.Stop();
        _clock.Reset();
        if (elapsedOverride is { } elapsed)
        {
            _elapsedOverrideMs = Math.Max(0, (long)Math.Round(elapsed.TotalMilliseconds));
        }
        else
        {
            _elapsedOverrideMs = null;
            _clock.Restart();
            _timer.Start();
        }

        ElapsedText.Visibility = Visibility.Visible;
        TickClock();
    }

    private void StopClock()
    {
        _timer.Stop();
        _clock.Reset();
        ElapsedText.Visibility = Visibility.Collapsed;
    }

    private void TickClock()
    {
        var ms = _elapsedOverrideMs ?? _clock.ElapsedMilliseconds;
        ElapsedText.Text = "已用 " + FormatDuration(ms / 1000.0);
    }

    private static string FormatDuration(double seconds)
    {
        var total = Math.Max(0, (int)Math.Floor(seconds));
        var hours = total / 3600;
        var minutes = (total % 3600) / 60;
        var secs = total % 60;
        return hours > 0 ? $"{hours:D2}:{minutes:D2}:{secs:D2}" : $"{minutes:D2}:{secs:D2}";
    }
}
