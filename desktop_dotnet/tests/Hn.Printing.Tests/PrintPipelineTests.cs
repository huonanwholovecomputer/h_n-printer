namespace Hn.Printing.Tests;

public class PrintPipelineTests
{
    private static List<PrintSide> MakeSides(int count)
    {
        return Enumerable.Range(0, count).Select(i => new PrintSide
        {
            PageNumber = i % 7 == 6 ? null : i + 1,
            SheetIndex = i / 2,
            Pass = (i % 4) < 2 ? 1 : 2,
            Rotation = i % 3 == 0 ? PrintRotation.Rotate180 : i % 5 == 0 ? PrintRotation.Rotate90 : PrintRotation.None,
            Label = $"side-{i}",
            Monochrome = true,
            NeedsDither = i % 2 == 0,
            PixelWidth = 4960,
            PixelHeight = 7015,
            Dpi = 600,
            CoverageMilli = i % 1000,
        }).ToList();
    }

    private static PrintJobSpec Job(Action<PrintJobSpec>? _ = null) => new()
    {
        JobName = "spike-job",
        PrinterName = "Test Queue",
        Duplex = "off",
        ChunkSides = 40,
        ChunkThreshold = 60,
        ChunkPauseMs = 0,
    };

    [Fact]
    public void Sixty_one_sides_split_into_two_chunks_and_record_full_audit()
    {
        using var backend = new RecordOnlyBackend();
        var job = Job();
        var sides = MakeSides(61);
        var result = ChunkedPrintOrchestrator.Execute(backend, job, sides);
        Assert.Equal(61, result.TotalSides);
        Assert.Equal(61, result.PagesSent);
        Assert.Equal(2, result.Chunks.Count);
        Assert.Equal((0, 40), (result.Chunks[0].StartSide, result.Chunks[0].EndSide));
        Assert.Equal((40, 61), (result.Chunks[1].StartSide, result.Chunks[1].EndSide));
        Assert.Single(result.Drains);
        Assert.True(result.Drains[0].Drained);
        Assert.Equal(61, backend.PagesRecorded);

        var kinds = backend.Events.Select(e => e.Kind).ToList();
        Assert.Equal(PrintRecordKind.BeginJob, kinds[0]);
        Assert.Equal(PrintRecordKind.BeginChunk, kinds[1]);
        Assert.Equal(PrintRecordKind.EndChunk, kinds[42]);
        Assert.Equal(PrintRecordKind.WaitDrained, kinds[43]);
        Assert.Equal(PrintRecordKind.BeginChunk, kinds[44]);
        Assert.Equal(PrintRecordKind.EndChunk, kinds[backend.EventCount - 2]);
        Assert.Equal(PrintRecordKind.EndJob, kinds[backend.EventCount - 1]);

        var pages = backend.Events.Where(e => e.Kind == PrintRecordKind.PrintPage).ToList();
        Assert.True(pages.Zip(pages.Skip(1), (a, b) => b.Sequence > a.Sequence).All(x => x)); // 记录顺序递增
        for (var i = 0; i < 61; i++)
        {
            Assert.Equal(sides[i].PageNumber, pages[i].PageNumber);
            Assert.Equal(sides[i].SheetIndex, pages[i].SheetIndex);
            Assert.Equal(sides[i].Pass, pages[i].Pass);
            Assert.Equal(sides[i].Rotation, pages[i].Rotation);
            Assert.Equal(sides[i].CoverageMilli, pages[i].CoverageMilli);
            Assert.Equal(sides[i].BlankPlaceholder, pages[i].BlankPlaceholder);
            Assert.Equal(sides[i].Label, pages[i].Label);
            Assert.Equal(i < 40 ? 0 : 1, pages[i].ChunkIndex);
            Assert.Equal(2, pages[i].TotalChunks);
        }

        Assert.Contains(pages, e => e.Rotation == PrintRotation.Rotate180);
        Assert.Contains(pages, e => e.Rotation == PrintRotation.Rotate90);
        Assert.Contains(pages, e => e.NeedsDither);
        Assert.Contains(pages, e => e.BlankPlaceholder);
        Assert.Equal(8, pages.Count(e => e.BlankPlaceholder));
    }

    [Fact]
    public void Override_or_virtual_or_manual_disallowed_stays_single_chunk()
    {
        using var backend = new RecordOnlyBackend();
        var job = Job() with { SplitAllowed = false };
        var result = ChunkedPrintOrchestrator.Execute(backend, job, MakeSides(200));
        Assert.Single(result.Chunks);
        Assert.Equal(0, result.Chunks[0].StartSide);
        Assert.Equal(200, result.Chunks[0].EndSide);
        Assert.Empty(result.Drains);
        Assert.DoesNotContain(backend.Events, e => e.Kind == PrintRecordKind.WaitDrained);
    }

    [Theory]
    [InlineData(60, 1)]
    [InlineData(61, 2)]
    [InlineData(100, 3)]
    public void Threshold_and_chunk_size_follow_job_chunker(int totalSides, int expectedChunks)
    {
        using var backend = new RecordOnlyBackend();
        var result = ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(totalSides));
        Assert.Equal(expectedChunks, result.Chunks.Count);
        Assert.Equal(totalSides, result.Chunks.Sum(c => c.Sides));
        Assert.Equal(expectedChunks - 1, result.Drains.Count);
    }

    [Fact]
    public void Duplex_odd_chunk_size_is_rounded_down_to_even()
    {
        using var backend = new RecordOnlyBackend();
        var job = Job() with { Duplex = "on", ChunkSides = 41, ChunkThreshold = 60 };
        var result = ChunkedPrintOrchestrator.Execute(backend, job, MakeSides(100));
        Assert.Equal(new[] { 40, 40, 20 }, result.Chunks.Select(c => c.Sides));
    }

    [Fact]
    public void Zero_chunk_sides_disables_splitting()
    {
        using var backend = new RecordOnlyBackend();
        var job = Job() with { ChunkSides = 0 };
        var result = ChunkedPrintOrchestrator.Execute(backend, job, MakeSides(300));
        Assert.Single(result.Chunks);
        Assert.Equal(300, result.Chunks[0].Sides);
    }

    [Fact]
    public void Empty_sides_fails_render_failed_without_touching_backend()
    {
        using var backend = new RecordOnlyBackend();
        var ex = Assert.Throws<PrintBackendException>(() =>
            ChunkedPrintOrchestrator.Execute(backend, Job(), Array.Empty<PrintSide>()));
        Assert.Equal(PrintErrorCodes.RenderFailed, ex.Code);
        Assert.Empty(backend.Events);
    }

    [Fact]
    public void Chunk_hooks_report_each_chunk_boundary_and_progress_per_side()
    {
        using var backend = new RecordOnlyBackend();
        var starts = new List<PrintChunkStartInfo>();
        var gates = new List<PrintChunkGateInfo>();
        var progress = new List<(int Sent, int Total)>();
        var hooks = new PrintChunkHooks(
            OnChunkStart: starts.Add,
            ChunkGate: info => { gates.Add(info); return true; },
            OnProgress: (sent, total) => progress.Add((sent, total)));
        var result = ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(100), hooks: hooks);
        Assert.Equal(100, result.PagesSent);
        Assert.Equal(new[] { 1, 2, 3 }, starts.Select(s => s.Index).ToArray());
        Assert.Equal(new[] { 40, 40, 20 }, starts.Select(s => s.Sides).ToArray());
        Assert.All(starts, s => Assert.Equal((3, 100), (s.Total, s.AllSides)));
        Assert.Equal(2, gates.Count);
        Assert.Equal(new PrintChunkGateInfo(1, 3, 40, 2, 40, 100, true), gates[0]);
        Assert.Equal(new PrintChunkGateInfo(2, 3, 40, 3, 20, 100, true), gates[1]);
        Assert.Equal(100, progress.Count);
        Assert.Equal((1, 100), progress[0]);
        Assert.Equal((100, 100), progress[^1]);
    }

    [Fact]
    public void Single_chunk_does_not_fire_chunk_start_or_gate_but_reports_progress()
    {
        using var backend = new RecordOnlyBackend();
        var starts = 0;
        var gates = 0;
        var progress = 0;
        var hooks = new PrintChunkHooks(
            OnChunkStart: _ => starts++,
            ChunkGate: _ => { gates++; return false; },
            OnProgress: (_, _) => progress++);
        var result = ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(60), hooks: hooks);
        Assert.Equal(60, result.PagesSent);
        Assert.Equal(0, starts);
        Assert.Equal(0, gates);
        Assert.Equal(60, progress);
    }

    [Fact]
    public void Chunk_gate_returning_false_stops_before_next_chunk_and_aborts_job()
    {
        using var backend = new RecordOnlyBackend();
        var gateCalls = 0;
        var hooks = new PrintChunkHooks(ChunkGate: info =>
        {
            gateCalls++;
            Assert.Equal(1, info.IndexDone);
            return false;
        });
        var ex = Assert.Throws<PrintBackendException>(() =>
            ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(100), hooks: hooks));
        Assert.Equal(PrintErrorCodes.Stopped, ex.Code);
        Assert.Equal(40, ex.PagesEmitted);
        Assert.Equal(1, ex.ChunksStarted);
        Assert.Contains("停止后续分块", ex.Message);
        Assert.Equal(1, gateCalls);
        Assert.Equal(40, backend.PagesRecorded);
        Assert.Contains(backend.Events, e => e.Kind == PrintRecordKind.AbortJob);
        Assert.DoesNotContain(backend.Events, e => e.Kind == PrintRecordKind.BeginChunk && e.ChunkIndex == 1);
    }

    [Fact]
    public void Chunk_gate_exception_and_start_listener_exception_fail_open()
    {
        using var backend = new RecordOnlyBackend();
        var gates = 0;
        var hooks = new PrintChunkHooks(
            OnChunkStart: _ => throw new InvalidOperationException("boom"),
            ChunkGate: _ => { gates++; throw new InvalidOperationException("boom"); });
        var result = ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(100), hooks: hooks);
        Assert.Equal(100, result.PagesSent);
        Assert.Equal(3, result.Chunks.Count);
        Assert.Equal(2, gates);
    }

    private sealed class ScriptedBackend : IPrintBackend
    {
        private readonly Action<string, int>? _onEvent;
        public List<string> Log { get; } = new();
        public string Name => "scripted";
        public bool RecordOnly => false;
        public int AbortCount { get; private set; }
        public string? AbortReason { get; private set; }
        public DrainResult DrainToReturn { get; set; } = DrainResult.DrainedNow();
        private int _pagesInChunk;

        public ScriptedBackend(Action<string, int>? onEvent = null) => _onEvent = onEvent;

        private void Fire(string evt, int page = -1)
        {
            Log.Add(evt);
            _onEvent?.Invoke(evt, page);
        }

        public void BeginJob(PrintJobSpec job) => Fire("BeginJob");

        public void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job)
        {
            _pagesInChunk = 0;
            Fire($"BeginChunk:{chunk.Index}");
        }

        public void PrintPage(PrintPageCommand page, PrintJobSpec job)
        {
            _pagesInChunk++;
            Fire($"PrintPage:{page.ChunkIndex}:{page.GlobalSideIndex}:{page.SideIndexInChunk}", page.GlobalSideIndex);
        }

        public void EndChunk(PrintChunkPlan chunk, PrintJobSpec job) => Fire($"EndChunk:{chunk.Index}");

        public DrainResult WaitChunkDrained(PrintChunkPlan chunk, PrintJobSpec job, CancellationToken cancellationToken)
        {
            Fire($"WaitDrained:{chunk.Index}");
            return DrainToReturn;
        }

        public void EndJob(PrintJobSpec job) => Fire("EndJob");

        public void AbortJob(PrintJobSpec job, string reason)
        {
            AbortCount++;
            AbortReason = reason;
            Fire("AbortJob:" + reason);
        }

        public void Dispose()
        {
        }
    }

    [Theory]
    [InlineData(PrintErrorCodes.PrinterUnhealthyMarker)]
    [InlineData(PrintErrorCodes.DuplexUnsupportedMarker)]
    [InlineData(PrintErrorCodes.PartialMarker)]
    public void Hard_stop_from_backend_is_rethrown_unchanged_and_no_next_chunk_is_sent(string code)
    {
        var backend = new ScriptedBackend((evt, page) =>
        {
            if (evt.StartsWith("PrintPage:0:39:", StringComparison.Ordinal))
            {
                throw new PrintBackendException(code, "driver hard error", pagesEmitted: 39, chunksStarted: 1);
            }
        });
        var ex = Assert.Throws<PrintBackendException>(() =>
            ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(100)));
        Assert.Equal(code, ex.Code);
        Assert.True(ex.IsHardStop);
        Assert.Equal(39, ex.PagesEmitted);
        Assert.Equal(1, backend.AbortCount);
        Assert.Equal(code, backend.AbortReason);
        Assert.DoesNotContain(backend.Log, e => e.StartsWith("BeginChunk:1", StringComparison.Ordinal));
        Assert.DoesNotContain(backend.Log, e => e.StartsWith("WaitDrained", StringComparison.Ordinal));
        Assert.DoesNotContain(backend.Log, e => e.StartsWith("PrintPage:1", StringComparison.Ordinal));
        Assert.DoesNotContain(backend.Log, e => e == "EndJob");
    }

    [Fact]
    public void Hard_stop_at_first_page_has_zero_pages_emitted_and_no_retry()
    {
        var attempts = 0;
        var backend = new ScriptedBackend((evt, _) =>
        {
            if (evt.StartsWith("PrintPage:0:0:", StringComparison.Ordinal))
            {
                attempts++;
                throw new PrintBackendException(PrintErrorCodes.DuplexUnsupportedMarker, "duplex rejected");
            }
        });
        var ex = Assert.Throws<PrintBackendException>(() =>
            ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(70)));
        Assert.Equal(PrintErrorCodes.DuplexUnsupportedMarker, ex.Code);
        Assert.Equal(0, ex.PagesEmitted);
        Assert.Equal(1, attempts);
        Assert.Equal(1, backend.AbortCount);
    }

    [Theory]
    [InlineData("打印机离线", 0)]
    [InlineData("卡纸", 39)]
    [InlineData("缺纸", 19)]
    public void Record_only_fault_simulation_offline_jam_paper_maps_to_health_hard_stop_partial_accounting_and_no_retry(
        string fault, int pagesBeforeFailure)
    {
        var printAttempts = 0;
        var backend = new ScriptedBackend((evt, _) =>
        {
            if (!evt.StartsWith("PrintPage:", StringComparison.Ordinal))
            {
                return;
            }

            printAttempts++;
            if (printAttempts == pagesBeforeFailure + 1)
            {
                throw new PrintBackendException(
                    PrintErrorCodes.PrinterUnhealthyMarker,
                    "模拟故障：" + fault,
                    pagesEmitted: pagesBeforeFailure,
                    chunksStarted: 1);
            }
        });
        var ex = Assert.Throws<PrintBackendException>(() =>
            ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(100)));
        Assert.Contains(fault, ex.Message);
        Assert.Equal(PrintErrorCodes.PrinterUnhealthyMarker, ex.Code);
        Assert.True(ex.IsHardStop);
        Assert.Equal(pagesBeforeFailure, ex.PagesEmitted);
        Assert.Equal(pagesBeforeFailure > 0, ex.PartialOutput);
        Assert.Equal(pagesBeforeFailure + 1, printAttempts);
        Assert.Equal(1, backend.AbortCount);
        Assert.Equal(PrintErrorCodes.PrinterUnhealthyMarker, backend.AbortReason);
        Assert.DoesNotContain(backend.Log, e => e.StartsWith("WaitDrained", StringComparison.Ordinal));
        Assert.DoesNotContain(backend.Log, e => e.StartsWith("BeginChunk:1", StringComparison.Ordinal));
        Assert.DoesNotContain(backend.Log, e => e == "EndJob");
    }

    [Fact]
    public void Partial_failure_after_chunk_end_keeps_partial_code_and_stops_next_chunk()
    {
        var backend = new ScriptedBackend((evt, _) =>
        {
            if (evt == "EndChunk:0")
            {
                throw new PrintBackendException(PrintErrorCodes.PartialMarker, "partial paper", pagesEmitted: 40, chunksStarted: 1);
            }
        });
        var ex = Assert.Throws<PrintBackendException>(() =>
            ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(100)));
        Assert.Equal(PrintErrorCodes.PartialMarker, ex.Code);
        Assert.True(ex.PartialOutput);
        Assert.Equal(40, ex.PagesEmitted);
        Assert.DoesNotContain(backend.Log, e => e.StartsWith("WaitDrained", StringComparison.Ordinal));
        Assert.DoesNotContain(backend.Log, e => e.StartsWith("BeginChunk:1", StringComparison.Ordinal));
    }

    [Fact]
    public void Generic_backend_failure_is_wrapped_print_failed_with_inner_and_aborts()
    {
        var backend = new ScriptedBackend((evt, _) =>
        {
            if (evt.StartsWith("PrintPage:0:2:", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("boom");
            }
        });
        var ex = Assert.Throws<PrintBackendException>(() =>
            ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(70)));
        Assert.Equal(PrintErrorCodes.PrintFailed, ex.Code);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Equal(2, ex.PagesEmitted);
        Assert.Equal(1, backend.AbortCount);
    }

    [Theory]
    [InlineData(false, true, false, false, 2)]
    [InlineData(false, false, true, false, 2)]
    public void Drain_timeout_or_unknown_is_fail_open_and_continues_next_chunk(
        bool drained, bool timeout, bool unknown, bool stopped, int expectedChunksStarted)
    {
        var backend = new ScriptedBackend { DrainToReturn = new DrainResult(drained, timeout, unknown, stopped, TimeSpan.FromMilliseconds(5)) };
        var result = ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(100));
        Assert.Equal(3, result.Chunks.Count);
        Assert.Equal(expectedChunksStarted, result.Drains.Count);
        Assert.Contains(backend.Log, e => e == "BeginChunk:1");
        Assert.Contains(backend.Log, e => e == "EndJob");
        Assert.Equal(0, backend.AbortCount);
    }

    [Fact]
    public void Drain_stopped_aborts_with_stopped_code_and_no_next_chunk()
    {
        var backend = new ScriptedBackend { DrainToReturn = new DrainResult(false, false, false, true, TimeSpan.FromSeconds(1)) };
        var ex = Assert.Throws<PrintBackendException>(() =>
            ChunkedPrintOrchestrator.Execute(backend, Job(), MakeSides(100)));
        Assert.Equal(PrintErrorCodes.Stopped, ex.Code);
        Assert.Equal(40, ex.PagesEmitted);
        Assert.Equal(1, backend.AbortCount);
        Assert.DoesNotContain(backend.Log, e => e.StartsWith("BeginChunk:1", StringComparison.Ordinal));
    }

    [Fact]
    public void Record_only_state_machine_rejects_out_of_order_calls()
    {
        using var backend = new RecordOnlyBackend();
        var job = Job();
        var chunk = new PrintChunkPlan(0, 1, 0, 1);
        Assert.Equal(PrintErrorCodes.InvalidState,
            Assert.Throws<PrintBackendException>(() => backend.BeginChunk(chunk, job)).Code);
        backend.BeginJob(job);
        Assert.Equal(PrintErrorCodes.InvalidState,
            Assert.Throws<PrintBackendException>(() => backend.PrintPage(new PrintPageCommand(), job)).Code);
        backend.BeginChunk(chunk, job);
        Assert.Equal(PrintErrorCodes.InvalidState,
            Assert.Throws<PrintBackendException>(() => backend.EndJob(job)).Code);
        backend.EndChunk(chunk, job);
        backend.EndJob(job);
        Assert.Equal(4, backend.EventCount);
    }
}
