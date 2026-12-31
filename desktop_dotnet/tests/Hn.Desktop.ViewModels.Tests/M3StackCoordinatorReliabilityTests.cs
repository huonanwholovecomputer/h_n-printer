using System.IO;
using System.Text;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;

namespace Hn.Desktop.ViewModels.Tests;

public class M3StackCoordinatorReliabilityTests
{
    private sealed class Sink : IPrintSprintSink
    {
        public List<PrintSprintEvent> Events { get; } = new();
        public Task HandleAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(printEvent);
            return Task.CompletedTask;
        }
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-stack-m3-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private static PrintSprintJob Job(
        string label,
        int pages,
        int pagesPerSheet = 1,
        string duplexMode = "",
        bool secondRotate180 = true,
        string? sourcePdf = null) => new()
    {
        Id = label,
        SourcePath = sourcePdf ?? (label + ".pdf"),
        StagedPath = sourcePdf ?? (label + ".pdf"),
        DisplayName = Path.GetFileName(sourcePdf ?? (label + ".pdf")),
        Pages = Enumerable.Range(1, pages).ToList(),
        Copies = 1,
        Mode = PrintSequenceMode.ManualDuplex,
        PagesPerSheet = pagesPerSheet,
        DuplexMode = duplexMode,
        SecondRotate180 = secondRotate180,
        OrderNumber = "HN20261230-TEST",
        PrinterName = "TEST-Stack-Queue",
    };

    private static string WritePdf(string path, int pages)
    {
        var objects = new List<string>();
        var kids = new List<string>();
        for (var i = 0; i < pages; i++) kids.Add($"{4 + i * 2} 0 R");
        objects.Add("<< /Type /Catalog /Pages 2 0 R >>");
        objects.Add($"<< /Type /Pages /Kids [ {string.Join(" ", kids)} ] /Count {pages} >>");
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        for (var i = 0; i < pages; i++)
        {
            var content = $"BT /F1 18 Tf 24 300 Td (P{i + 1}) Tj ET";
            objects.Add(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 400] /Resources << /Font << /F1 3 0 R >> >> /Contents {5 + i * 2} 0 R >>");
            objects.Add($"<< /Length {Encoding.ASCII.GetByteCount(content)} >>\nstream\n{content}\nendstream");
        }

        using var stream = new MemoryStream();
        void Write(string text)
        {
            var bytes = Encoding.Latin1.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }

        Write("%PDF-1.4\n%\u00e2\u00e3\u00cf\u00d3\n");
        var offsets = new long[objects.Count + 1];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = stream.Position;
            Write($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }

        var xref = stream.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        for (var i = 1; i <= objects.Count; i++) Write($"{offsets[i]:D10} 00000 n \n");
        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        File.WriteAllBytes(path, stream.ToArray());
        return path;
    }

    [Fact]
    public async Task Mixed_long_and_short_edge_jobs_keep_per_file_second_rotate_in_stack_manifest_and_pass2_slots()
    {
        var dir = TempDir();
        try
        {
            var sink = new Sink();
            using var coordinator = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            var longEdge = Job("L", 4, duplexMode: "long-edge", secondRotate180: true);
            var shortEdge = Job("S", 4, duplexMode: "short-edge", secondRotate180: true);
            var started = await coordinator.StartBatchAsync(new[] { longEdge, shortEdge }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, started.Phase);
            Assert.Equal(2, started.EntryCount);

            var stack = coordinator.Stack!;
            Assert.True(stack.Entries[0].FilePlans[0].SecondRotate);
            Assert.False(stack.Entries[1].FilePlans[0].SecondRotate);
            Assert.True(stack.Entries[0].Rotate); // 整叠名义方向锁定第一单

            // 续打清单仍保留逐文件 True/False，不被 stack.Rotate 统一压平。
            var reloaded = DuplexStackStore.LoadManifestFile(coordinator.ManifestPath)!;
            Assert.True(reloaded.Entries[0].FilePlans[0].SecondRotate);
            Assert.False(reloaded.Entries[1].FilePlans[0].SecondRotate);
            var plan = reloaded.BuildPlan();
            Assert.Equal(new[] { false, false, true, true }, plan.SecondPass.Select(slot => slot.Rotate).ToArray());
            Assert.Equal(new int?[] { 8, 6, 4, 2 }, plan.SecondPass.Select(slot => slot.Page).ToArray());

            var pass2 = await coordinator.ContinuePass2Async(new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingPickup, pass2.Phase);
            Assert.Equal(4, pass2.LastPass2Sides);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Start_preplan_failure_is_explicit_preserves_jobs_and_can_retry_after_fixing_source()
    {
        var dir = TempDir();
        try
        {
            var badPdf = Path.Combine(dir, "bad.pdf");
            File.WriteAllText(badPdf, "not a pdf", Encoding.ASCII);
            var sink = new Sink();
            using var coordinator = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            var good = Job("Good", 2);
            var bad = Job("Bad", 4, pagesPerSheet: 2, sourcePdf: badPdf);

            var failed = await coordinator.StartBatchAsync(new[] { good, bad }, new PrintSafetyGate());

            Assert.Equal(StackRunPhase.Failed, failed.Phase);
            Assert.False(failed.LockHeld);
            Assert.Contains("N-up 拼版失败", failed.Error);
            Assert.Contains("bad.pdf", failed.Error);
            Assert.False(File.Exists(coordinator.ManifestPath));
            Assert.Null(coordinator.Stack);
            Assert.Equal(badPdf, bad.StagedPath); // 原任务对象/页未被改动
            Assert.Equal(4, bad.Pages.Count);
            Assert.Equal("not a pdf", File.ReadAllText(badPdf, Encoding.ASCII));

            // 修复源文件后同一批任务可直接重试成功（失败时未写入假条目/遗留锁）。
            WritePdf(badPdf, 4);
            var retried = await coordinator.StartBatchAsync(new[] { good, bad }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, retried.Phase);
            Assert.Equal(2, retried.EntryCount);
            Assert.True(File.Exists(coordinator.ManifestPath));

            await coordinator.AbandonStackAsync("TEST 收尾");
            Assert.Equal(2, sink.Events.Count); // 没有因失败尝试泄漏的 meta/重复失败事件
            Assert.All(sink.Events, evt => Assert.Equal(PrintSprintEventKind.Failed, evt.Kind));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Append_preplan_failure_keeps_active_stack_and_is_retryable_with_the_same_job()
    {
        var dir = TempDir();
        try
        {
            var badPdf = Path.Combine(dir, "append_bad.pdf");
            File.WriteAllText(badPdf, "not a pdf", Encoding.ASCII);
            var sink = new Sink();
            using var coordinator = new DuplexStackCoordinator(dir, sink, backendFactory: _ => new RecordOnlyBackend());
            var started = await coordinator.StartBatchAsync(new[] { Job("First", 2) }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, started.Phase);
            var bad = Job("AppendBad", 4, pagesPerSheet: 2, sourcePdf: badPdf);

            var failed = await coordinator.AppendBatchAsync(new[] { bad }, new PrintSafetyGate());

            Assert.Equal(StackRunPhase.Failed, failed.Phase);
            Assert.Contains("N-up 拼版失败", failed.Error);
            Assert.Equal(StackRunPhase.AwaitingFlip, coordinator.Phase);
            Assert.Single(coordinator.Stack!.Entries);
            Assert.Single(DuplexStackStore.LoadManifestFile(coordinator.ManifestPath)!.Entries);
            Assert.Equal(4, bad.Pages.Count);
            Assert.Equal("not a pdf", File.ReadAllText(badPdf, Encoding.ASCII));

            WritePdf(badPdf, 4);
            var retried = await coordinator.AppendBatchAsync(new[] { bad }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, retried.Phase);
            Assert.Equal(2, retried.EntryCount);
            Assert.Equal(2, retried.TotalSheets);

            var pass2 = await coordinator.ContinuePass2Async(new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingPickup, pass2.Phase);
            Assert.Equal(2, pass2.LastPass2Sides);
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
