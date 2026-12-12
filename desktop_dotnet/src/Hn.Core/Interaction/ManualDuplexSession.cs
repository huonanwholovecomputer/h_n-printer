namespace Hn.Core.Interaction;

/// <summary>手动双面常驻窗的状态（与 <c>gui.ManualDuplexDialog._mode</c> 对齐）。</summary>
public enum DuplexSessionMode
{
    Idle,
    /// <summary>批次已排好，但上一个任务还在出纸：不计时、按钮灰。</summary>
    Waiting,
    /// <summary>第 1 趟送纸中（操作员随时可点继续，只要闸门放行）。</summary>
    Pass1,
    /// <summary>worker 已回报「第 1 趟数据全部送进打印队列」；只起跑超时倒计时，不解锁。</summary>
    Flip,
    /// <summary>操作员已点击，第 2 趟打印中。</summary>
    Pass2,
    Done,
    /// <summary>跳过 / 关窗：半成品由补救台账接管，**不是失败**（硬规矩 13）。</summary>
    Skipped,
    /// <summary>上一批第 2 趟可能还在出纸：先确认，再开本批。</summary>
    Prev2,
    Prev2Confirmed,
}

/// <summary>给界面读的一帧快照（纯数据，不含文案）。</summary>
public readonly record struct FlipSessionSnapshot(
    DuplexSessionMode Mode,
    bool ContinueEnabled,
    double EstimateSeconds,
    double GateAt,
    double EffectiveGate,
    double GateWaitSeconds,
    double Pass1SeenSeconds,
    double Pass1FinalSeconds,
    bool Pass1Frozen,
    int FlipTimeoutSeconds,
    double FlipLeftSeconds,
    double Prev2ConfirmWaitSeconds);

/// <summary>
/// 手动双面翻纸窗的**交互状态机**（纯逻辑，时钟从外部注入，不碰 WPF / Qt / 打印机）。
///
/// 语义唯一真相：<c>local_print_tool/gui.py</c> 的 <c>ManualDuplexDialog</c>。这里只搬
/// 「状态 + 闸门 + 点击语义」，不搬 Qt 控件与文案。硬规矩 12 的不可回退点全部落在本类：
///
///   · 第 2 趟按钮只认**操作员点击**：<see cref="Tick"/> 永远不改变 <see cref="Mode"/>，
///     到闸门只把 <see cref="ContinueEnabled"/> 变 true，绝不自己进 Pass2；
///   · worker 的「数据送进队列」<see cref="SetFlippable"/> **不解锁**，只起跑 10 分钟倒计时；
///   · 点击那一刻 = 第 1 趟结束：<see cref="Pass1FinalSeconds"/> 冻结为点击时的界面时钟
///     （带单调保护，绝不倒退）；worker 实测只做标注，不改数字；
///   · 换批次（<see cref="Announce"/>）必须**先归零时钟再算闸门**（2026-11-26 事故：
///     上一批的 02:57 被记成本批下限，闸门一出现就是亮的）；
///   · 跳过 / 第 1 趟中途关窗 ⇒ <see cref="DuplexSessionMode.Skipped"/>，由补救台账接管，
///     不产生失败计数；等待态 / 确认态关窗**不算跳过**。
///
/// 线程模型：设计为只在 UI 线程调用（与 Python 侧一致），本类不做加锁。
/// </summary>
public sealed class ManualDuplexSession
{
    /// <summary>确认上一批之后，多短时间内的点击按「双击尾击」吃掉（Python 0.8s）。</summary>
    public const double Prev2DoubleClickGuardSeconds = 0.8;

    private readonly Func<double> _now;

    private double _origin;
    private double _seenMax;
    private bool _pass1Done;
    private double _pass1Final;
    private double _pass1Measured;
    private bool _pass1FrozenByClick;

    private double _estimate;
    private double _ratio = FlipGate.DefaultRatio;
    private double _extra;
    private double _gateAt;              // announce 时算好的原始闸门
    private int _flipTimeout;            // 0 = 还没收到 worker 回报，用默认值
    private bool _flipReported;

    private double _leftBase;
    private double _leftStartedAt;

    private double _prevBase;
    private double _prevOrigin;
    private double _prevDeadline;
    private double _prevGateAt;
    private double _prev2ConfirmedAt = double.NegativeInfinity;

    /// <param name="clock">
    /// 单调递增的秒表（默认 Stopwatch）。测试注入假时钟即可复现「上一批已走 177 秒」这类现场。
    /// </param>
    public ManualDuplexSession(Func<double>? clock = null)
    {
        _now = clock ?? DefaultClock();
    }

    /// <summary>闸门打开（worker 回报「数据全送进队列」后由界面决定是否立窗）时触发。</summary>
    public event Action? FlipGateOpened;

    public DuplexSessionMode Mode { get; private set; } = DuplexSessionMode.Idle;

    public double EstimateSeconds => _estimate;

    public double GateAt => _gateAt;

    /// <summary>本批生效的放行比例（档案值，已夹到 [0,1]）。</summary>
    public double GateRatio => _ratio;

    public int FlipTimeoutSeconds => _flipTimeout;

    public bool Pass1Frozen => _pass1Done;

    public bool Pass1FrozenByClick => _pass1FrozenByClick;

    /// <summary>worker 的「第 1 趟数据已送进队列」回报到没到（只影响倒计时，不影响放行）。</summary>
    public bool FlipReported => _flipReported;

    public double Pass1FinalSeconds => _pass1Final;

    public double Pass1MeasuredSeconds => _pass1Measured;

    /// <summary>本批至今**显示过**的最大已用秒数（单调保护；换批次才归零）。</summary>
    public double Pass1SeenSeconds
    {
        get
        {
            var now = Math.Max(0.0, _now() - _origin);
            if (now > _seenMax)
            {
                _seenMax = now;
            }

            return _seenMax;
        }
    }

    /// <summary>按钮的生效闸门（已钳进 worker 超时）。</summary>
    public double EffectiveGate => FlipGate.Effective(_gateAt, _flipTimeout);

    /// <summary>离放行还差几秒（≤0 = 已放行）。只有第 1 趟/翻纸态才算。</summary>
    public double GateWaitSeconds
    {
        get
        {
            if (Mode is not (DuplexSessionMode.Pass1 or DuplexSessionMode.Flip))
            {
                return 0.0;
            }

            return FlipGate.Wait(EffectiveGate, Pass1SeenSeconds);
        }
    }

    /// <summary>按钮现在可不可点（只表示闸门，不表示「点了会自动打」）。</summary>
    public bool ContinueEnabled
    {
        get
        {
            if (Mode is not (DuplexSessionMode.Pass1 or DuplexSessionMode.Flip))
            {
                return false;
            }

            return GateWaitSeconds <= 0;
        }
    }

    /// <summary>「10 分钟无人确认 ⇒ 按跳过处理」还剩几秒（没起跑 = 0）。</summary>
    public double FlipLeftSeconds
    {
        get
        {
            if (_leftBase <= 0)
            {
                return 0.0;
            }

            return Math.Max(0.0, _leftBase - Math.Max(0.0, _now() - _leftStartedAt));
        }
    }

    /// <summary>上一批第 2 趟确认态的已用秒数（base + 本窗已走）。</summary>
    public double Prev2ElapsedSeconds => _prevBase + Math.Max(0.0, _now() - _prevOrigin);

    /// <summary>「✔ 确定上一个任务已完成」离可点还差几秒（0 = 可点 / 不设闸门）。</summary>
    public double Prev2ConfirmWaitSeconds
    {
        get
        {
            if (Mode != DuplexSessionMode.Prev2 || _prevGateAt <= 0)
            {
                return 0.0;
            }

            return Math.Max(0.0, _prevGateAt - Prev2ElapsedSeconds);
        }
    }

    public FlipSessionSnapshot Snapshot() => new(
        Mode,
        ContinueEnabled,
        _estimate,
        _gateAt,
        EffectiveGate,
        GateWaitSeconds,
        Pass1SeenSeconds,
        _pass1Final,
        _pass1Done,
        _flipTimeout,
        FlipLeftSeconds,
        Prev2ConfirmWaitSeconds);

    /// <summary>
    /// 批次真的开始打第 1 趟。**先归零时钟，再算闸门**（2026-11-26 事故的修法）。
    /// </summary>
    public void Announce(
        double estimateSeconds = 0.0,
        double? gateRatio = null,
        double gateExtra = 0.0,
        int sheets = 0)
    {
        // ★ 必须排在 ApplyBatchParams/任何 Pass1SeenSeconds 读取之前：否则上一批的时钟会被
        //   单调保护记成本批下限，闸门被顶穿。
        _origin = _now();
        ApplyBatchParams(estimateSeconds, gateRatio, gateExtra, sheets);
        Mode = DuplexSessionMode.Pass1;
        _gateAt = FlipGate.Compute(_estimate, _ratio, _extra);
    }

    /// <summary>
    /// 批次已排好、但上一个任务还在出纸：窗口先立起来，这一态**不计时**。
    /// 之后队列真的排空，调用方再走 <see cref="Announce"/> 从 0 起跑。
    /// </summary>
    public void AnnounceWaiting(
        double estimateSeconds = 0.0,
        double? gateRatio = null,
        double gateExtra = 0.0,
        int sheets = 0)
    {
        _origin = _now();
        ApplyBatchParams(estimateSeconds, gateRatio, gateExtra, sheets);
        Mode = DuplexSessionMode.Waiting;
        _gateAt = FlipGate.Compute(_estimate, _ratio, _extra);
    }

    /// <summary>
    /// worker 回报「第 1 趟的数据已全部送进打印队列」。
    ///
    /// **既不是放行的必要条件，也不是充分条件**：只把倒计时起跑、进 Flip 态；
    /// 按钮能不能按仍由 announce 时算好的放行比例决定。
    /// </summary>
    public void SetFlippable(int timeoutSeconds)
    {
        if (Mode is not (DuplexSessionMode.Idle or DuplexSessionMode.Waiting
            or DuplexSessionMode.Pass1 or DuplexSessionMode.Flip))
        {
            return;
        }

        _flipTimeout = Math.Max(1, timeoutSeconds);
        _flipReported = true;

        if (Mode == DuplexSessionMode.Flip)
        {
            if (FlipLeftSeconds >= FlipGate.DefaultFlipTimeoutSeconds - 1)
            {
                _leftBase = _flipTimeout;
                _leftStartedAt = _now();
            }

            return;
        }

        Mode = DuplexSessionMode.Flip;
        _leftBase = Math.Max(1, _flipTimeout > 0 ? _flipTimeout : FlipGate.DefaultFlipTimeoutSeconds);
        _leftStartedAt = _now();
        FlipGateOpened?.Invoke();
    }

    /// <summary>
    /// 界面每帧（Python 0.5s / 1s 两个定时器）调用。**只刷新读数，绝不改变 Mode**。
    /// </summary>
    public void Tick()
    {
        // 仅有副作用的是单调保护（Pass1SeenSeconds 属性）与界面据此刷新；
        // 再明确一次：这里没有「到点自动发第 2 趟」的分支，也不要加。
        _ = Pass1SeenSeconds;
    }

    /// <summary>
    /// 操作员点「▶ 继续打第 2 趟」。返回 true 表示这一刻真的进入第 2 趟。
    ///
    /// 被闸门挡住 / 双击尾击 / 非第 1 趟态 ⇒ false，且**不改任何状态**
    /// （程序化点击、键盘空格都挡得住）。
    /// </summary>
    public bool TryContinue()
    {
        if (Mode is not (DuplexSessionMode.Pass1 or DuplexSessionMode.Flip))
        {
            return false;
        }

        if (GateWaitSeconds > 0)
        {
            return false;
        }

        if (_now() - _prev2ConfirmedAt < Prev2DoubleClickGuardSeconds)
        {
            return false;
        }

        if (!_pass1Done)
        {
            FreezePass1AtClick();
        }

        Mode = DuplexSessionMode.Pass2;
        return true;
    }

    /// <summary>跳过：半成品交给补救台账，不判失败（硬规矩 13）。</summary>
    public void Skip()
    {
        if (Mode == DuplexSessionMode.Skipped)
        {
            return;
        }

        Mode = DuplexSessionMode.Skipped;
    }

    /// <summary>
    /// 操作员关窗。只有第 1 趟中 / 翻纸态视为跳过；等待态、确认态、第 2 趟中关窗不判跳过
    /// （本批还没送纸，或纸已经在印）。
    /// </summary>
    public void RequestClose()
    {
        if (Mode is DuplexSessionMode.Pass1 or DuplexSessionMode.Flip)
        {
            Skip();
        }
    }

    /// <summary>批次结束（成功或异常）。冻结第 1 趟最终用时；确认态不在这里收。</summary>
    public void Finish()
    {
        if (Mode is DuplexSessionMode.Prev2 or DuplexSessionMode.Prev2Confirmed)
        {
            return;
        }

        if (!_pass1Done && (Mode is DuplexSessionMode.Pass1 or DuplexSessionMode.Flip))
        {
            FreezePass1OnAbort();
        }

        Mode = DuplexSessionMode.Done;
        _gateAt = 0.0;
    }

    /// <summary>
    /// 新批次开始前发现「上一个任务的第 2 趟可能还在出纸」：切成确认态。
    /// 显示/闸门用的是**上一批**的计时，本批一个字节都还没送。
    /// </summary>
    public void AnnouncePrev2(
        double previousEstimateSeconds,
        double previousElapsedSeconds = 0.0,
        double? gateRatio = null,
        int sheets = 0)
    {
        _origin = _now();
        ApplyBatchParams(previousEstimateSeconds, gateRatio, 0.0, sheets);
        Mode = DuplexSessionMode.Prev2;
        _prevBase = Math.Max(0.0, previousElapsedSeconds);
        _prevOrigin = _now();
        _prevDeadline = Math.Max(0.0, _estimate + FlipGate.Prev2GraceSeconds);
        _prevGateAt = FlipGate.Prev2ConfirmGate(_estimate, _ratio, _prevDeadline);
    }

    /// <summary>
    /// 点「✔ 确定上一个任务已完成」。未到放行比例 ⇒ false（防误触）；到点才允许。
    /// </summary>
    public bool ConfirmPrev2()
    {
        if (Mode != DuplexSessionMode.Prev2)
        {
            return false;
        }

        if (Prev2ConfirmWaitSeconds > 0)
        {
            return false;
        }

        Mode = DuplexSessionMode.Prev2Confirmed;
        _prev2ConfirmedAt = _now();
        return true;
    }

    /// <summary>确认态收尾（下一批开始后由调用方调用；不会替新批次收窗）。</summary>
    public void FinishPrev2()
    {
        if (Mode is not (DuplexSessionMode.Prev2 or DuplexSessionMode.Prev2Confirmed))
        {
            return;
        }

        Mode = DuplexSessionMode.Done;
    }

    /// <summary>worker 报来的「打印实测」：只做文案标注，**不改**第 1 趟冻结值。</summary>
    public void ReportPass1Measured(double seconds)
    {
        if (seconds > 0 && _pass1Measured <= 0)
        {
            _pass1Measured = seconds;
        }
    }

    /// <summary>按操作员点击冻结（主路径）。重复调用无副作用。</summary>
    public void FreezePass1AtClick()
    {
        if (_pass1Done)
        {
            return;
        }

        _pass1Done = true;
        _pass1FrozenByClick = true;
        _pass1Final = Pass1SeenSeconds;
    }

    /// <summary>异常路径（第 1 趟失败/取消）冻结：保留最终用时，但不标成"点击冻结"。</summary>
    public void FreezePass1OnAbort()
    {
        if (_pass1Done)
        {
            return;
        }

        _pass1Done = true;
        _pass1FrozenByClick = false;
        _pass1Final = Pass1SeenSeconds;
    }

    private void ApplyBatchParams(double estimateSeconds, double? gateRatio, double gateExtra, int sheets)
    {
        _ = sheets;
        if (gateRatio is not null)
        {
            // Python: 非有限值/非法一律回退默认；越界夹到 [0,1]。
            var r = gateRatio.Value;
            _ratio = double.IsNaN(r) ? FlipGate.DefaultRatio : Math.Clamp(r, 0.0, 1.0);
        }

        _extra = double.IsNaN(gateExtra) ? 0.0 : Math.Max(0.0, gateExtra);
        _estimate = double.IsNaN(estimateSeconds) ? 0.0 : Math.Max(0.0, estimateSeconds);
        _pass1Final = 0.0;
        _pass1Done = false;
        _pass1FrozenByClick = false;
        _pass1Measured = 0.0;
        _seenMax = 0.0;
        _flipTimeout = 0;
        _flipReported = false;
        _gateAt = 0.0;
        _leftBase = 0.0;
        _leftStartedAt = 0.0;

        _prevBase = 0.0;
        _prevDeadline = 0.0;
        _prevGateAt = 0.0;
        // 注意：_prev2ConfirmedAt 不归零（双击尾击要跨 announce 生效 —— 2026-11-22 现场）。
    }

    private static Func<double> DefaultClock()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        return () => sw.Elapsed.TotalSeconds;
    }
}
