using Hn.Core.Interaction;
using Hn.Printing.ManualDuplex;

namespace Hn.Printing.Tests;

public class ManualDuplexControllerTests
{
    private sealed class FakeClock
    {
        public double Now { get; set; }
    }

    private sealed class FakeBackend : IPrintBackend
    {
        public string Name => "fake-manual";
        public bool RecordOnly => false;
        public bool BlockWait { get; set; }
        public string? FailJobOnFirstPage { get; set; }
        public string FailCode { get; set; } = PrintErrorCodes.PrinterUnhealthyMarker;
        private readonly object _logLock = new();
        private readonly List<string> _log = new();
        public IReadOnlyList<string> Log
        {
            get
            {
                lock (_logLock)
                {
                    return _log.ToList();
                }
            }
        }

        private void AddLog(string entry)
        {
            lock (_logLock)
            {
                _log.Add(entry);
            }
        }

        public TaskCompletionSource WaitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pagesInJob;

        public void BeginJob(PrintJobSpec job)
        {
            _pagesInJob = 0;
            AddLog("BeginJob:" + job.JobName);
        }

        public void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job) => AddLog($"BeginChunk:{job.JobName}:{chunk.Index}");

        public void PrintPage(PrintPageCommand page, PrintJobSpec job)
        {
            AddLog($"PrintPage:{job.JobName}:{page.GlobalSideIndex}");
            if (job.JobName == FailJobOnFirstPage && _pagesInJob == 0)
            {
                throw new PrintBackendException(FailCode, "模拟故障", _pagesInJob, 1);
            }

            _pagesInJob++;
        }

        public void EndChunk(PrintChunkPlan chunk, PrintJobSpec job) => AddLog($"EndChunk:{job.JobName}:{chunk.Index}");

        public DrainResult WaitChunkDrained(PrintChunkPlan chunk, PrintJobSpec job, CancellationToken cancellationToken)
        {
            AddLog("WaitDrained:" + job.JobName);
            WaitStarted.TrySetResult();
            if (BlockWait)
            {
                if (cancellationToken.WaitHandle.WaitOne(5000))
                {
                    throw new OperationCanceledException(cancellationToken);
                }
            }

            return DrainResult.DrainedNow();
        }

        public void EndJob(PrintJobSpec job) => AddLog("EndJob:" + job.JobName);

        public void AbortJob(PrintJobSpec job, string reason) => AddLog($"AbortJob:{job.JobName}:{reason}");

        public void Dispose() { }
    }

    private static ManualDuplexJobPlan MakePlan(double estimate = 100, double? ratio = 0.5, double extra = 0)
    {
        var job1 = new PrintJobSpec { JobName = "manual-p1", SplitAllowed = false, ChunkPauseMs = 0 };
        var job2 = new PrintJobSpec { JobName = "manual-p2", SplitAllowed = false, ChunkPauseMs = 0 };
        var sides1 = new[]
        {
            new PrintSide { PageNumber = 1, SheetIndex = 0, Pass = 1, Label = "a.pdf" },
            new PrintSide { PageNumber = 3, SheetIndex = 1, Pass = 1, Label = "a.pdf" },
        };
        var sides2 = new[]
        {
            new PrintSide { PageNumber = null, SheetIndex = 1, Pass = 2, Rotation = PrintRotation.Rotate180, Label = "a.pdf" },
            new PrintSide { PageNumber = 2, SheetIndex = 0, Pass = 2, Rotation = PrintRotation.Rotate180, Label = "a.pdf" },
        };
        return new ManualDuplexJobPlan(new ManualDuplexPassJob(job1, sides1), new ManualDuplexPassJob(job2, sides2),
            estimate, ratio, extra, Sheets: 2, FlipTimeoutSeconds: 600);
    }

    [Fact]
    public async Task Gate_unlocks_but_click_is_required_and_interrupts_pass1_output_wait()
    {
        var clock = new FakeClock { Now = 500 };
        var session = new ManualDuplexSession(() => clock.Now);
        var backend = new FakeBackend { BlockWait = true };
        using var controller = new ManualDuplexPrintController(backend, session, MakePlan(100, 0.5));

        var pass1 = controller.RunPass1();
        Assert.Equal(2, pass1.PagesSent);
        Assert.Equal(DuplexSessionMode.Flip, session.Mode);
        Assert.True(session.FlipReported);
        Assert.False(session.ContinueEnabled); // Announce 把时钟归零：上一批 500 秒历史不算进本批
        await backend.WaitStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(controller.Pass1OutputWaitTask.IsCompleted);
        Assert.Contains("BeginJob:manual-p1", backend.Log);
        Assert.DoesNotContain("BeginJob:manual-p2", backend.Log);

        clock.Now = 549;
        session.Tick();
        Assert.False(session.ContinueEnabled);
        Assert.False(controller.Continue());
        Assert.False(controller.Continued);
        Assert.Equal(DuplexSessionMode.Flip, session.Mode);
        Assert.False(controller.Pass1OutputWaitTask.IsCompleted); // 被挡住时不能动输出等待

        clock.Now = 550;
        session.Tick();
        Assert.True(session.ContinueEnabled);
        session.Tick(); // 到点只是放开按钮，绝不自动发第 2 趟
        Assert.Equal(DuplexSessionMode.Flip, session.Mode);
        Assert.DoesNotContain("WaitDrained:manual-p2", backend.Log);
        Assert.DoesNotContain("BeginJob:manual-p2", backend.Log);

        Assert.True(controller.Continue()); // 点击 = 第 1 趟结束
        Assert.True(controller.Pass1OutputWaitInterrupted);
        Assert.Equal(50.0, session.Pass1FinalSeconds, 3);
        Assert.Equal(DuplexSessionMode.Pass2, session.Mode);
        Assert.Null(await controller.WaitPass1OutputAsync().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.DoesNotContain("BeginJob:manual-p2", backend.Log); // 仍需显式跑第 2 趟

        backend.BlockWait = false;
        var pass2 = controller.RunPass2();
        Assert.Equal(2, pass2.PagesSent);
        Assert.Equal(DuplexSessionMode.Done, session.Mode);
        Assert.Contains("EndJob:manual-p2", backend.Log);
        Assert.Single(backend.Log, e => e == "BeginJob:manual-p1");
        Assert.Single(backend.Log, e => e == "BeginJob:manual-p2");
    }

    [Fact]
    public void No_estimate_means_continue_enabled_immediately_but_still_never_auto_sends_pass2()
    {
        var clock = new FakeClock();
        var session = new ManualDuplexSession(() => clock.Now);
        var backend = new FakeBackend();
        using var controller = new ManualDuplexPrintController(backend, session, MakePlan(estimate: 0));
        controller.RunPass1();
        Assert.True(session.ContinueEnabled);
        Assert.Equal(0.0, session.GateWaitSeconds);
        Assert.Equal(DuplexSessionMode.Flip, session.Mode);
        Assert.DoesNotContain("BeginJob:manual-p2", backend.Log);

        var pass2 = controller.ContinueAndRunPass2();
        Assert.NotNull(pass2);
        Assert.Equal(2, pass2!.PagesSent);
        Assert.Equal(DuplexSessionMode.Done, session.Mode);
        Assert.Equal(1, backend.Log.Count(e => e.StartsWith("BeginJob:manual-p2", StringComparison.Ordinal)));
    }

    [Fact]
    public void Second_batch_announce_resets_elapsed_clock_from_previous_batch()
    {
        var clock = new FakeClock();
        var session = new ManualDuplexSession(() => clock.Now);
        var firstBackend = new FakeBackend();
        using (var first = new ManualDuplexPrintController(firstBackend, session, MakePlan(100, 0.5)))
        {
            first.RunPass1();
            clock.Now = 400;
            session.Tick();
            Assert.True(session.ContinueEnabled);
            first.Skip();
        }

        Assert.Equal(DuplexSessionMode.Skipped, session.Mode);
        clock.Now = 1000;
        var secondBackend = new FakeBackend();
        using var second = new ManualDuplexPrintController(secondBackend, session, MakePlan(100, 0.5));
        second.RunPass1();
        Assert.False(session.ContinueEnabled);
        clock.Now = 1049;
        session.Tick();
        Assert.False(session.ContinueEnabled);
        clock.Now = 1050;
        session.Tick();
        Assert.True(session.ContinueEnabled);
        Assert.True(second.Continue());
        Assert.Equal(50.0, session.Pass1FinalSeconds, 3);
        second.RunPass2();
        Assert.Equal(DuplexSessionMode.Done, session.Mode);
    }

    [Fact]
    public void Skip_before_click_never_sends_pass2_and_does_not_count_failure()
    {
        var session = new ManualDuplexSession(() => 0);
        var backend = new FakeBackend { BlockWait = true };
        using var controller = new ManualDuplexPrintController(backend, session, MakePlan());
        controller.RunPass1();
        controller.Skip();
        Assert.True(controller.Skipped);
        Assert.Equal(DuplexSessionMode.Skipped, session.Mode);
        Assert.False(controller.Continue());
        Assert.Throws<InvalidOperationException>(() => controller.RunPass2());
        Assert.Null(controller.ContinueAndRunPass2());
        Assert.DoesNotContain("BeginJob:manual-p2", backend.Log);
        Assert.DoesNotContain("AbortJob:manual-p1", backend.Log); // 已送完的第 1 趟不撤销
    }

    [Theory]
    [InlineData(PrintErrorCodes.PrinterUnhealthyMarker)]
    [InlineData(PrintErrorCodes.DuplexUnsupportedMarker)]
    [InlineData(PrintErrorCodes.PartialMarker)]
    public void Pass1_hard_errors_propagate_unchanged_and_never_send_pass2_or_retry(string code)
    {
        var session = new ManualDuplexSession(() => 0);
        var backend = new FakeBackend { FailJobOnFirstPage = "manual-p1", FailCode = code };
        using var controller = new ManualDuplexPrintController(backend, session, MakePlan());
        var ex = Assert.Throws<PrintBackendException>(() => controller.RunPass1());
        Assert.Equal(code, ex.Code);
        Assert.Equal(DuplexSessionMode.Done, session.Mode);
        Assert.False(controller.Continue());
        Assert.DoesNotContain("BeginJob:manual-p2", backend.Log);
        Assert.Single(backend.Log, e => e.StartsWith("BeginJob:manual-p1", StringComparison.Ordinal));
        Assert.Contains(backend.Log, e => e.StartsWith("AbortJob:manual-p1", StringComparison.Ordinal));
        Assert.Equal(0, ex.PagesEmitted);
    }

    [Fact]
    public void Pass2_partial_failure_stops_with_partial_code_no_retry_and_finishes_session()
    {
        var session = new ManualDuplexSession(() => 0);
        var backend = new FakeBackend();
        using var controller = new ManualDuplexPrintController(backend, session, MakePlan(estimate: 0));
        controller.RunPass1();
        Assert.True(controller.Continue());
        backend.FailJobOnFirstPage = "manual-p2";
        backend.FailCode = PrintErrorCodes.PartialMarker;
        var ex = Assert.Throws<PrintBackendException>(() => controller.RunPass2());
        Assert.Equal(PrintErrorCodes.PartialMarker, ex.Code);
        Assert.True(ex.PartialOutput);
        Assert.Equal(DuplexSessionMode.Done, session.Mode);
        Assert.Single(backend.Log, e => e.StartsWith("BeginJob:manual-p2", StringComparison.Ordinal)); // 不重试
        Assert.Contains(backend.Log, e => e.StartsWith("AbortJob:manual-p2", StringComparison.Ordinal));
    }

    [Fact]
    public void Controller_validates_usage_and_disposal()
    {
        var session = new ManualDuplexSession(() => 0);
        var backend = new FakeBackend();
        var plan = MakePlan();
        using (var c = new ManualDuplexPrintController(backend, session, plan))
        {
            Assert.Throws<InvalidOperationException>(() => c.RunPass2());
            c.RunPass1();
            Assert.Throws<InvalidOperationException>(() => c.RunPass1());
            Assert.False(c.Continue()); // 预设 100s，未到闸门
            c.Skip();
            c.Dispose();
            Assert.Throws<ObjectDisposedException>(() => c.Continue());
        }

        Assert.Throws<ArgumentNullException>(() => new ManualDuplexPrintController(null!, session, plan));
    }
}
