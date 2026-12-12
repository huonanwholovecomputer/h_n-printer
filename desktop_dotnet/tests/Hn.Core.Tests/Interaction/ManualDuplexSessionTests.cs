using Hn.Core.Interaction;

namespace Hn.Core.Tests.Interaction;

/// <summary>
/// 手动双面翻纸窗状态机（硬规矩 12/13 的交互语义）。
///
/// 断言不是"另写一套期望"：每条都对应
/// <c>other/tests/verify_manual_duplex_gui.py</c> 的 ⑥c / ⑥d 与
/// <c>docs/手动双面.md</c> 的版本表口径（按钮按比例上锁、到点只放开不自动打、
/// 点击即第 1 趟终点、worker 回报不解锁、换批次从 0 起跑、跳过不判失败）。
/// </summary>
public sealed class ManualDuplexSessionTests
{
    private sealed class FakeClock
    {
        public double Now;
        public double Read() => Now;
    }

    private static ManualDuplexSession NewSession(out FakeClock clock)
    {
        clock = new FakeClock();
        return new ManualDuplexSession(clock.Read);
    }

    [Fact]
    public void Announce_locks_until_ratio_then_click_advances()
    {
        var s = NewSession(out var clock);

        // ⑥c：40s × 60% + 5s = 29s
        s.Announce(40.0, 0.6, 5.0, sheets: 6);
        Assert.Equal(29.0, s.GateAt, 9);
        Assert.False(s.ContinueEnabled);
        Assert.Equal(29.0, s.GateWaitSeconds, 9);

        clock.Now = 9.0;
        s.Tick();
        Assert.False(s.ContinueEnabled);
        Assert.False(s.TryContinue());
        Assert.Equal(DuplexSessionMode.Pass1, s.Mode);

        clock.Now = 28.9;                       // 差 0.1 秒也不许提前松手
        s.Tick();
        Assert.False(s.ContinueEnabled);

        clock.Now = 29.0;                       // 到点：只放开按钮
        s.Tick();
        Assert.True(s.ContinueEnabled);
        Assert.Equal(0.0, s.GateWaitSeconds, 9);
        Assert.Equal(DuplexSessionMode.Pass1, s.Mode);
        Assert.False(s.Pass1Frozen);

        Assert.True(s.TryContinue());           // 这一下才真进第 2 趟
        Assert.Equal(DuplexSessionMode.Pass2, s.Mode);
        Assert.True(s.Pass1Frozen);
        Assert.True(s.Pass1FrozenByClick);
        Assert.Equal(29.0, s.Pass1FinalSeconds, 9);
    }

    [Fact]
    public void Worker_report_only_starts_countdown_and_never_unlocks()
    {
        var s = NewSession(out var clock);
        s.Announce(40.0, 0.6, 5.0);
        clock.Now = 9.0;

        s.SetFlippable(600);
        Assert.Equal(DuplexSessionMode.Flip, s.Mode);
        Assert.True(s.FlipReported);
        Assert.False(s.ContinueEnabled);        // 回报 ≠ 解锁
        Assert.Equal(600.0, s.FlipLeftSeconds, 9);
        Assert.False(s.TryContinue());

        clock.Now = 29.0;
        Assert.True(s.ContinueEnabled);
        Assert.True(s.TryContinue());
    }

    [Fact]
    public void Missing_estimate_never_blocks_the_operator()
    {
        var s = NewSession(out _);
        s.Announce(0.0);
        Assert.Equal(0.0, s.GateAt);
        Assert.True(s.ContinueEnabled);
        Assert.True(s.TryContinue());
        Assert.Equal(DuplexSessionMode.Pass2, s.Mode);
    }

    [Fact]
    public void New_batch_clock_starts_at_zero_even_if_previous_one_ran_177s()
    {
        // ⑥d 现场：上一批 announce 走了 177 秒才轮到本批。
        var clock = new FakeClock { Now = 177.0 };
        var s = new ManualDuplexSession(clock.Read);
        s.Announce(12.6, 0.6);

        Assert.Equal(7.56, s.GateAt, 9);        // 12.6 × 0.6 + 0 = 7.56；无额外准备时间
        Assert.Equal(0.0, s.Pass1SeenSeconds, 9);
        Assert.False(s.ContinueEnabled);        // 旧版被 177 秒顶穿 ⇒ 一出现就是亮的
        Assert.Equal(7.56, s.GateWaitSeconds, 9);
    }

    [Fact]
    public void Gate_never_advances_by_itself()
    {
        var s = NewSession(out var clock);
        s.Announce(10.0, 0.5);                  // gate = 5s
        clock.Now = 10_000.0;
        s.Tick();
        Assert.True(s.ContinueEnabled);
        Assert.Equal(DuplexSessionMode.Pass1, s.Mode);
        Assert.Equal(0.0, s.Pass1FinalSeconds, 9);   // 没点就没冻结
    }

    [Fact]
    public void Freeze_is_monotonic_and_measured_only_annotates()
    {
        var s = NewSession(out var clock);
        s.Announce(10.0, 0.5);
        clock.Now = 20.0;
        Assert.True(s.TryContinue());
        Assert.Equal(20.0, s.Pass1FinalSeconds, 9);

        clock.Now = 30.0;
        s.ReportPass1Measured(12.5);            // worker 实测只做括号标注
        Assert.Equal(20.0, s.Pass1FinalSeconds, 9);
        Assert.Equal(12.5, s.Pass1MeasuredSeconds, 9);
    }

    [Fact]
    public void Effective_gate_is_capped_before_worker_timeout()
    {
        var s = NewSession(out _);
        s.Announce(2000.0, 1.0);                // 原始闸门 2000s
        Assert.Equal(2000.0, s.GateAt, 9);
        Assert.Equal(570.0, s.EffectiveGate, 9);    // 默认 600s 上限 − 30s 余量

        s.SetFlippable(60);
        Assert.Equal(30.0, s.EffectiveGate, 9);     // 60 − 30
    }

    [Fact]
    public void Skip_is_not_a_failure_and_close_semantics_match()
    {
        var s = NewSession(out _);
        s.Announce(40.0, 0.6, 5.0);
        s.RequestClose();
        Assert.Equal(DuplexSessionMode.Skipped, s.Mode);
        Assert.False(s.ContinueEnabled);
        Assert.False(s.TryContinue());

        var waiting = NewSession(out _);
        waiting.AnnounceWaiting(40.0, 0.6, 5.0);
        waiting.RequestClose();
        Assert.Equal(DuplexSessionMode.Waiting, waiting.Mode);   // 本批没送纸，关窗不算跳过

        var prev2 = NewSession(out _);
        prev2.AnnouncePrev2(40.0);
        prev2.RequestClose();
        Assert.Equal(DuplexSessionMode.Prev2, prev2.Mode);
    }

    [Fact]
    public void Finish_freezes_abort_but_not_prev2()
    {
        var s = NewSession(out var clock);
        s.Announce(10.0, 0.5);
        clock.Now = 7.0;
        s.Finish();
        Assert.Equal(DuplexSessionMode.Done, s.Mode);
        Assert.True(s.Pass1Frozen);
        Assert.False(s.Pass1FrozenByClick);
        Assert.Equal(7.0, s.Pass1FinalSeconds, 9);

        var p = NewSession(out _);
        p.AnnouncePrev2(40.0);
        p.Finish();
        Assert.Equal(DuplexSessionMode.Prev2, p.Mode);           // 迟到的 finished 不许关确认窗
    }

    [Fact]
    public void Prev2_confirm_requires_ratio_and_is_capped_by_deadline()
    {
        var s = NewSession(out var clock);
        s.AnnouncePrev2(previousEstimateSeconds: 40.0, previousElapsedSeconds: 10.0, gateRatio: 0.6);

        // gate = 40 × 60% = 24s；已用 10s ⇒ 还差 14s
        Assert.Equal(24.0, s.Prev2ConfirmWaitSeconds + s.Prev2ElapsedSeconds, 9);
        Assert.Equal(14.0, s.Prev2ConfirmWaitSeconds, 9);
        Assert.False(s.ConfirmPrev2());

        clock.Now = 14.0;
        Assert.Equal(0.0, s.Prev2ConfirmWaitSeconds, 9);
        Assert.True(s.ConfirmPrev2());
        Assert.Equal(DuplexSessionMode.Prev2Confirmed, s.Mode);
    }

    [Fact]
    public void Prev2_gate_is_estimate_times_ratio()
    {
        var s = NewSession(out _);
        // 预估 100s、比例 100% ⇒ 确认闸门 100s（自动放行 = 预估 + 30s 宽限，闸门天然早于它；
        // `Prev2ConfirmGate` 里 deadline−1 的钳制只在外部喂进更短 deadline 时才生效，
        // 那种边界由 parity 夹具 fgp_* 覆盖）。
        s.AnnouncePrev2(100.0, gateRatio: 1.0);
        Assert.Equal(100.0, s.Prev2ConfirmWaitSeconds, 9);
    }

    [Fact]
    public void Double_click_after_prev2_confirm_is_swallowed()
    {
        var s = NewSession(out var clock);
        s.AnnouncePrev2(0.0);                   // 无预估 ⇒ 确认闸门 0
        Assert.True(s.ConfirmPrev2());

        clock.Now = 0.1;
        s.Announce(0.0);                        // 下一批立刻立窗
        Assert.True(s.ContinueEnabled);

        clock.Now = 0.5;                        // 0.8s 内的尾击
        Assert.False(s.TryContinue());
        Assert.Equal(DuplexSessionMode.Pass1, s.Mode);

        clock.Now = 1.0;
        Assert.True(s.TryContinue());
    }

    [Fact]
    public void Waiting_mode_does_not_count_time()
    {
        var s = NewSession(out var clock);
        s.AnnounceWaiting(40.0, 0.6, 5.0);
        clock.Now = 100.0;
        Assert.Equal(DuplexSessionMode.Waiting, s.Mode);
        Assert.False(s.ContinueEnabled);
        Assert.Equal(0.0, s.GateWaitSeconds, 9);

        s.Announce(40.0, 0.6, 5.0);             // 队列排空后才从 0 起跑
        Assert.Equal(0.0, s.Pass1SeenSeconds, 9);
        Assert.False(s.ContinueEnabled);
    }
}
