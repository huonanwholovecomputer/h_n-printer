using System.IO;
using System.Text;
using System.Text.Json;
using Hn.Core.Printing;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;
using Hn.Raster;

namespace Hn.Desktop.ViewModels.Tests;

public class NupColorCollateCoordinatorTests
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

    private sealed class RecordingBackend : IPrintBackend
    {
        public string Name => "recording";
        public bool RecordOnly => false;
        public List<PrintPageCommand> Commands { get; } = new();
        public void BeginJob(PrintJobSpec job) { }
        public void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job) { }
        public void PrintPage(PrintPageCommand page, PrintJobSpec job) => Commands.Add(page);
        public void EndChunk(PrintChunkPlan chunk, PrintJobSpec job) { }
        public DrainResult WaitChunkDrained(PrintChunkPlan chunk, PrintJobSpec job, CancellationToken cancellationToken) => DrainResult.DrainedNow();
        public void EndJob(PrintJobSpec job) { }
        public void AbortJob(PrintJobSpec job, string reason) { }
        public void Dispose() { }
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-nup-color-vm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>生成真实可被 PDFium 打开的多页 PDF（Helvetica 文本 + 标题，便于断言物理页/选页/颜色）。</summary>
    private static string WritePdf(string path, int pages, string prefix = "PAGE")
    {
        var objects = new List<string>();
        var kids = new List<string>();
        for (var i = 0; i < pages; i++) kids.Add($"{4 + i * 2} 0 R");
        objects.Add("<< /Type /Catalog /Pages 2 0 R >>");
        objects.Add($"<< /Type /Pages /Kids [ {string.Join(" ", kids)} ] /Count {pages} >>");
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        for (var i = 0; i < pages; i++)
        {
            var content = string.Join("\n", new[]
            {
                "q",
                "1 0 0 rg",
                "24 60 120 60 re f",
                "0 0 1 rg",
                "24 140 40 30 re f",
                "Q",
                "BT",
                "/F1 18 Tf",
                "24 300 Td",
                $"({prefix}-{i + 1:D2}) Tj",
                "ET",
            });
            objects.Add(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 400] " +
                $"/Resources << /Font << /F1 3 0 R >> >> /Contents {5 + i * 2} 0 R >>");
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

    private static PrintSprintJob Job(
        string pdf,
        IReadOnlyList<int> pages,
        int pagesPerSheet = 1,
        string colorMode = ColorModes.Grayscale,
        bool collate = true,
        int copies = 1,
        PrintSequenceMode mode = PrintSequenceMode.Simplex,
        string pageRange = "",
        string id = "TEST-JOB") => new()
    {
        Id = id,
        SourcePath = pdf,
        StagedPath = pdf,
        DisplayName = Path.GetFileName(pdf),
        OrderNumber = "HN20261230-TEST",
        Pages = pages,
        Copies = copies,
        Mode = mode,
        PageRange = pageRange,
        PagesPerSheet = pagesPerSheet,
        ColorMode = colorMode,
        Collate = collate,
        Monochrome = true,
        First = "odd",
        ReverseSecond = true,
        SecondRotate180 = true,
    };

    [Fact]
    public async Task Sprint_coordinator_imposes_nup_preserves_selection_color_and_physical_page_counts()
    {
        var dir = TempDir();
        try
        {
            var pdf = WritePdf(Path.Combine(dir, "ten.pdf"), 10);
            var sink = new Sink();
            var backend = new RecordingBackend();
            var nupDir = Path.Combine(dir, "custom-nup");
            using var coordinator = new PrintSprintCoordinator(
                dir, sink, _ => null, _ => backend, () => new[] { pdf }, nupDirectory: nupDir);

            var job = Job(pdf, Enumerable.Range(2, 8).ToList(), pagesPerSheet: 4, colorMode: ColorModes.Color,
                pageRange: "2-9", id: "NUP-COLOR");
            var snapshot = await coordinator.RunAsync(job, new PrintSafetyGate());
            Assert.Equal(PrintJobPhase.Completed, snapshot.Phase);
            Assert.Equal(2, snapshot.PagesSent); // 8 源页 4-up → 2 物理页
            Assert.NotNull(snapshot.Plan);
            Assert.Equal("simplex", snapshot.Plan!.Mode);
            Assert.Equal("color", snapshot.Plan.ColorMode);
            Assert.Equal(2, snapshot.Plan.SingleSides!.Count);
            Assert.All(snapshot.Plan.SingleSides!, side =>
            {
                Assert.Equal(ColorModes.Color, side.ColorMode);
                Assert.False(side.Monochrome);
            });
            Assert.Equal("color", snapshot.Plan.SingleJob!.ColorMode);
            Assert.Equal("off", snapshot.Plan.SingleJob.Duplex);
            Assert.Equal(2, backend.Commands.Count);
            Assert.All(backend.Commands, command =>
            {
                Assert.Equal(ColorModes.Color, command.ColorMode);
                Assert.Equal(PrintBitmapFormat.Bgra32, command.BitmapFormat);
                Assert.Equal(32, command.BitsPerPixel);
            });
            // 原 page_range 不再二次应用：拼版 PDF 已是 2 页，页面对象/文本来自 2-9。
            var nupFiles = Directory.GetFiles(nupDir, "*.pdf");
            var nupFile = Assert.Single(nupFiles);
            Assert.Equal(2, PdfRasterizer.GetPageCount(nupFile));
            using (var doc = new PdfiumGrayDocument(nupFile))
            {
                var text = doc.ExtractPageText(0) + doc.ExtractPageText(1);
                Assert.Contains("PAGE-02", text);
                Assert.Contains("PAGE-09", text);
                Assert.DoesNotContain("PAGE-01", text);
                Assert.DoesNotContain("PAGE-10", text);
            }

            Assert.True(File.Exists(nupFile)); // 完成后仍保留（供队列/补救复用；不提前删除）

            // 4 源页 4-up → 1 物理页 → 手动双面单页硬闸门生效为 simplex。
            backend.Commands.Clear();
            var one = Job(pdf, new[] { 1, 2, 3, 4 }, pagesPerSheet: 4, colorMode: ColorModes.Bw,
                mode: PrintSequenceMode.ManualDuplex, pageRange: "1-4", id: "NUP-ONE");
            var single = await coordinator.RunAsync(one, new PrintSafetyGate());
            Assert.Equal(PrintJobPhase.Completed, single.Phase);
            Assert.Equal("simplex", single.Plan!.Mode);
            Assert.Equal(1, single.PagesSent);
            Assert.Equal(ColorModes.Bw, single.Plan.SingleSides![0].ColorMode);
            Assert.Equal(PrintBitmapFormat.Mono1, Assert.Single(backend.Commands).BitmapFormat);
            Assert.Equal(1, Assert.Single(backend.Commands).BitsPerPixel);
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Sprint_coordinator_passes_collate_uncollated_order_and_legacy_color_compatibility()
    {
        var dir = TempDir();
        try
        {
            var pdf = WritePdf(Path.Combine(dir, "three.pdf"), 3);
            var sink = new Sink();
            var backend = new RecordingBackend();
            using var coordinator = new PrintSprintCoordinator(
                dir, sink, _ => null, _ => backend, () => new[] { pdf });
            var job = Job(pdf, new[] { 1, 2, 3 }, collate: false, colorMode: ColorModes.Bw, copies: 2) with
            {
                Monochrome = false, // 显式 bw 应胜出旧 Monochrome=false
            };
            var snapshot = await coordinator.RunAsync(job, new PrintSafetyGate());
            Assert.Equal(PrintJobPhase.Completed, snapshot.Phase);
            Assert.Equal(new int?[] { 1, 1, 2, 2, 3, 3 }, backend.Commands.Select(c => c.Side.PageNumber).ToArray());
            Assert.All(backend.Commands, command =>
            {
                Assert.Equal(ColorModes.Bw, command.ColorMode);
                Assert.Equal(PrintBitmapFormat.Mono1, command.BitmapFormat);
            });

            // 旧调用只设 Monochrome=false（ColorMode 默认 grayscale）⇒ 兼容为 color。
            backend.Commands.Clear();
            var legacy = Job(pdf, new[] { 1, 2 }, id: "LEGACY") with { Monochrome = false };
            Assert.Equal(ColorModes.Color, legacy.EffectiveColorMode);
            var legacyResult = await coordinator.RunAsync(legacy, new PrintSafetyGate());
            Assert.Equal(PrintJobPhase.Completed, legacyResult.Phase);
            Assert.Equal("color", legacyResult.Plan!.ColorMode);
            Assert.All(legacyResult.Plan.SingleSides!, side => Assert.Equal(ColorModes.Color, side.ColorMode));
            Assert.All(backend.Commands, command =>
            {
                Assert.Equal(ColorModes.Color, command.ColorMode);
                Assert.Equal(PrintBitmapFormat.Bgra32, command.BitmapFormat);
            });
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Sprint_coordinator_ignores_nup_for_non_document_extension_and_keeps_all_original_pages()
    {
        var dir = TempDir();
        try
        {
            var stagedPdf = WritePdf(Path.Combine(dir, "slides-staged.pdf"), 4);
            var sink = new Sink();
            var backend = new RecordingBackend();
            using var coordinator = new PrintSprintCoordinator(
                dir, sink, _ => null, _ => backend, () => new[] { stagedPdf });
            var job = Job(stagedPdf, new[] { 1, 2, 3, 4 }, pagesPerSheet: 4, colorMode: ColorModes.Grayscale) with
            {
                SourcePath = Path.Combine(dir, "slides.pptx"),
                DisplayName = "slides.pptx",
            };
            var snapshot = await coordinator.RunAsync(job, new PrintSafetyGate());
            Assert.Equal(PrintJobPhase.Completed, snapshot.Phase);
            Assert.Equal(4, snapshot.PagesSent); // .pptx 不适用 N-up，保持 4 页
            Assert.Equal(4, snapshot.Plan!.SingleSides!.Count);
            Assert.Equal(4, backend.Commands.Count);
            Assert.False(Directory.Exists(coordinator.NupDirectory) && Directory.EnumerateFiles(coordinator.NupDirectory, "*.pdf").Any());
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Queue_resume_reapplies_nup_with_physical_pages_and_job_color()
    {
        var dir = TempDir();
        try
        {
            var pdf = WritePdf(Path.Combine(dir, "eight.pdf"), 8);
            var sink = new Sink();
            var backend = new RecordingBackend();
            using var coordinator = new PrintSprintCoordinator(
                dir, sink, _ => null, _ => backend, () => new[] { pdf });
            var job = Job(pdf, Enumerable.Range(1, 8).ToList(), pagesPerSheet: 4,
                colorMode: ColorModes.Color, collate: false, id: "QUEUE-NUP");
            using (var held = new FileStream(Path.Combine(dir, "print-active.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var queued = await coordinator.RunAsync(job, new PrintSafetyGate());
                Assert.Equal(PrintJobPhase.Queued, queued.Phase);
                Assert.Empty(backend.Commands);
                var root = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(dir, "print_config.json")));
                var stored = root.GetProperty("print_queue")[0].GetProperty("jobs")[0].GetProperty("sprint_job").GetString();
                var roundTrip = JsonSerializer.Deserialize<PrintSprintJob>(stored!)!;
                Assert.Equal(4, roundTrip.PagesPerSheet);
                Assert.Equal("color", roundTrip.ColorMode);
                Assert.False(roundTrip.Collate);
                Assert.Equal(Enumerable.Range(1, 8), roundTrip.Pages);
            }

            var resumed = await coordinator.ResumeQueueAsync(new PrintSafetyGate());
            Assert.NotNull(resumed);
            Assert.Equal(PrintJobPhase.Completed, resumed!.Phase);
            Assert.Equal(2, resumed.PagesSent); // 8 源页 4-up → 2 物理页
            Assert.Equal("color", resumed.Plan!.ColorMode);
            Assert.All(resumed.Plan.SingleSides!, side => Assert.Equal(ColorModes.Color, side.ColorMode));
            Assert.Equal(2, backend.Commands.Count);
            Assert.All(backend.Commands, command => Assert.Equal(PrintBitmapFormat.Bgra32, command.BitmapFormat));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Manual_duplex_remedy_keeps_imposed_pdf_physical_pages_color_and_repairs_with_same_plan()
    {
        var dir = TempDir();
        try
        {
            var pdf = WritePdf(Path.Combine(dir, "eight.pdf"), 8);
            var sink = new Sink();
            var backend = new RecordingBackend();
            using var coordinator = new PrintSprintCoordinator(
                dir, sink, _ => null, _ => backend, () => new[] { pdf });
            var job = Job(pdf, Enumerable.Range(1, 8).ToList(), pagesPerSheet: 4,
                colorMode: ColorModes.Color, collate: false, copies: 2,
                mode: PrintSequenceMode.ManualDuplex, id: "REMEDY-NUP");
            var snapshot = await coordinator.RunAsync(job, new PrintSafetyGate());
            Assert.Equal(PrintJobPhase.AwaitingOperator, snapshot.Phase);
            Assert.Equal(2, snapshot.PagesSent); // 8 源页 4-up → 2 物理页 → 2 张纸第 1 趟各 1 面
            Assert.Equal(2, backend.Commands.Count);
            Assert.All(backend.Commands, command =>
            {
                Assert.Equal(ColorModes.Color, command.ColorMode);
                Assert.False(command.Side.Monochrome);
            });
            Assert.Equal(new int?[] { 1, 1 }, backend.Commands.Select(c => c.Side.PageNumber).ToArray());

            var skipped = await coordinator.SkipCurrentAsync();
            Assert.Equal(PrintJobPhase.Skipped, skipped.Phase);
            var record = Assert.Single(DuplexRemedyLedger.ForConfigDirectory(dir).LoadAll());
            Assert.Equal(2, PdfRasterizer.GetPageCount(record.Pdf)); // 补救保存的是已拼版终稿
            Assert.Equal(2, record.SheetCount);
            Assert.Equal(4, record.TotalSides);
            Assert.Equal(2, record.Items[0].PageCount);
            Assert.Equal(2, record.FilePlans.Count); // collate=false 已按份/张展开
            Assert.All(record.FilePlans, plan =>
            {
                Assert.Equal(new[] { 1, 2 }, plan.Pages.ToArray());
                Assert.True(plan.Duplex);
                Assert.Equal("color", plan.ExtensionData["color_mode"].GetString());
            });
            Assert.Equal("color", record.ExtensionData["color_mode"].GetString());
            Assert.Equal(1, record.ExtensionData["pages_per_sheet"].GetInt32());

            var fromRemedy = PrintSprintCoordinator.JobFromRemedy(record);
            Assert.Equal(1, fromRemedy.PagesPerSheet);
            Assert.Equal("color", fromRemedy.ColorMode);
            Assert.False(fromRemedy.Monochrome);
            Assert.Equal(new[] { 1, 2 }, fromRemedy.Pages.ToArray());

            var rebuilt = DuplexRemedyLedger.BuildPlan(record);
            Assert.True(rebuilt.Success);
            Assert.Equal(2, rebuilt.Plan!.SheetCount);
            Assert.Equal(new int?[] { 1, 1 }, rebuilt.Plan.PassPages(1).ToArray());
            Assert.Equal(new int?[] { 2, 2 }, rebuilt.Plan.PassPages(2).ToArray());
            Assert.All(rebuilt.Plan.PassColorModes(1), color => Assert.Equal("color", color));
            Assert.All(rebuilt.Plan.PassColorModes(2), color => Assert.Equal("color", color));
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Stack_coordinator_uses_nup_physical_sheets_per_file_color_collate_append_and_persists_for_resume()
    {
        var dir = TempDir();
        try
        {
            var pdfA = WritePdf(Path.Combine(dir, "a.pdf"), 8, "AA");
            var pdfB = WritePdf(Path.Combine(dir, "b.pdf"), 4, "BB");
            var pdfC = WritePdf(Path.Combine(dir, "c.pdf"), 4, "CC");
            var sink = new Sink();
            var backend = new RecordingBackend();
            var nupDir = Path.Combine(dir, "stack-nup");
            using var coordinator = new DuplexStackCoordinator(
                dir, sink, backendFactory: _ => backend, nupDirectory: nupDir);
            var jobA = Job(pdfA, Enumerable.Range(1, 8).ToList(), pagesPerSheet: 4,
                colorMode: ColorModes.Color, mode: PrintSequenceMode.ManualDuplex, id: "A");
            var jobB = Job(pdfB, Enumerable.Range(1, 4).ToList(), pagesPerSheet: 2,
                colorMode: ColorModes.Bw, mode: PrintSequenceMode.ManualDuplex, id: "B");
            var started = await coordinator.StartBatchAsync(new[] { jobA, jobB }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, started.Phase);
            Assert.Equal(2, started.EntryCount);
            Assert.Equal(2, started.TotalSheets); // A: 8→2 物理页=1 张；B: 4→2 物理页=1 张
            Assert.Equal(2, started.LastPass1Sides);
            Assert.Equal(2, backend.Commands.Count);
            Assert.Equal(new int?[] { 1, 3 }, backend.Commands.Select(c => c.Side.PageNumber).ToArray());
            Assert.Equal(new[] { "color", "bw" }, backend.Commands.Select(c => c.ColorMode).ToArray());
            Assert.Equal(new[] { PrintBitmapFormat.Bgra32, PrintBitmapFormat.Mono1 }, backend.Commands.Select(c => c.BitmapFormat).ToArray());

            var stack = coordinator.Stack!;
            var entryA = stack.Entries[0];
            var entryB = stack.Entries[1];
            Assert.Equal(2, entryA.PageCount);
            Assert.Equal(2, entryB.PageCount);
            Assert.Equal("color", entryA.FilePlans[0].ExtensionData["color_mode"].GetString());
            Assert.Equal("bw", entryB.FilePlans[0].ExtensionData["color_mode"].GetString());
            Assert.Equal(2, PdfRasterizer.GetPageCount(entryA.Pdf));
            Assert.Equal(2, PdfRasterizer.GetPageCount(entryB.Pdf));
            Assert.StartsWith(Path.GetFullPath(nupDir), Path.GetFullPath(entryA.Pdf));

            // 追加第三单：4 页 2-up → 2 物理页=1 张，灰度；只打新增第 1 趟。
            backend.Commands.Clear();
            var jobC = Job(pdfC, Enumerable.Range(1, 4).ToList(), pagesPerSheet: 2,
                colorMode: ColorModes.Grayscale, mode: PrintSequenceMode.ManualDuplex, id: "C");
            var appended = await coordinator.AppendBatchAsync(new[] { jobC }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, appended.Phase);
            Assert.Equal(3, appended.EntryCount);
            Assert.Equal(3, appended.TotalSheets);
            Assert.Equal(1, appended.LastPass1Sides);
            Assert.Equal(new int?[] { 5 }, backend.Commands.Select(c => c.Side.PageNumber).ToArray());
            Assert.Equal(ColorModes.Grayscale, Assert.Single(backend.Commands).ColorMode);
            Assert.Equal(PrintBitmapFormat.Mono1, Assert.Single(backend.Commands).BitmapFormat);

            // 第 2 趟：整叠 3 张逆序 [6(灰度), 4(bw), 2(color)]。
            backend.Commands.Clear();
            var pass2 = await coordinator.ContinuePass2Async(new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingPickup, pass2.Phase);
            Assert.Equal(3, pass2.LastPass2Sides);
            Assert.Equal(new int?[] { 6, 4, 2 }, backend.Commands.Select(c => c.Side.PageNumber).ToArray());
            Assert.Equal(new[] { "grayscale", "bw", "color" }, backend.Commands.Select(c => c.ColorMode).ToArray());

            // 模拟重启：清单与拼版 PDF 仍在，Resume 后第 2 趟不重打且颜色保持。
            coordinator.Dispose();
            var resumedCoordinator = new DuplexStackCoordinator(dir, sink, backendFactory: _ => backend, nupDirectory: nupDir);
            var resumed = resumedCoordinator.Resume();
            Assert.Equal(StackRunPhase.AwaitingPickup, resumed.Phase);
            Assert.Equal(3, resumed.TotalSheets);
            Assert.True(File.Exists(entryA.Pdf));
            Assert.True(File.Exists(entryB.Pdf));
            var collected = await resumedCoordinator.CollectAndReconcileAsync();
            Assert.Equal(StackRunPhase.Completed, collected.Phase);
            Assert.Equal(3, sink.Events.Count);
            Assert.All(sink.Events, evt =>
            {
                Assert.Equal(PrintSprintEventKind.Printed, evt.Kind);
                Assert.Equal(2, evt.Snapshot.PagesSent); // 每单均为 N-up 后 2 物理页，而非原 8/4 页
            });
            Assert.Equal(ColorModes.Color, sink.Events.Single(e => e.Job.Id == "A").Plan!.ColorMode);
            Assert.Equal(ColorModes.Bw, sink.Events.Single(e => e.Job.Id == "B").Plan!.ColorMode);
            Assert.Equal(ColorModes.Grayscale, sink.Events.Single(e => e.Job.Id == "C").Plan!.ColorMode);
            resumedCoordinator.Dispose();
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Stack_coordinator_collate_false_orders_physical_sheets_uncollated_and_survives_resume()
    {
        var dir = TempDir();
        try
        {
            var pdf = WritePdf(Path.Combine(dir, "ten.pdf"), 10);
            var sink = new Sink();
            var backend = new RecordingBackend();
            var job = Job(pdf, Enumerable.Range(1, 10).ToList(), pagesPerSheet: 4,
                colorMode: ColorModes.Bw, collate: false, copies: 2,
                mode: PrintSequenceMode.ManualDuplex, id: "UNCOLLATED");
            var first = new DuplexStackCoordinator(dir, sink, backendFactory: _ => backend);
            var started = await first.StartBatchAsync(new[] { job }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, started.Phase);
            // 10 源页 4-up → 3 物理页 → 每份 2 张（(1,2),(3,blank)），2 份共 4 张；
            // 非对照按张展开：第 1 趟 [1,1,3,3]。
            Assert.Equal(4, started.TotalSheets);
            Assert.Equal(4, started.LastPass1Sides);
            Assert.Equal(new int?[] { 1, 1, 3, 3 }, backend.Commands.Select(c => c.Side.PageNumber).ToArray());
            Assert.All(backend.Commands, c => Assert.Equal(ColorModes.Bw, c.ColorMode));
            var imposed = first.Stack!.Entries[0].Pdf;
            Assert.Equal(3, PdfRasterizer.GetPageCount(imposed));
            first.Dispose(); // 未翻纸/未取走，模拟重启

            var second = new DuplexStackCoordinator(dir, sink, backendFactory: _ => backend);
            var resumed = second.Resume();
            Assert.Equal(StackRunPhase.AwaitingFlip, resumed.Phase);
            Assert.True(File.Exists(imposed));
            backend.Commands.Clear();
            var pass2 = await second.ContinuePass2Async(new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingPickup, pass2.Phase);
            Assert.Equal(4, pass2.LastPass2Sides);
            Assert.Equal(new int?[] { null, null, 2, 2 }, backend.Commands.Select(c => c.Side.PageNumber).ToArray());
            Assert.All(backend.Commands, c => Assert.Equal(ColorModes.Bw, c.ColorMode));
            var collected = await second.CollectAndReconcileAsync();
            Assert.Equal(StackRunPhase.Completed, collected.Phase);
            Assert.Equal(3, Assert.Single(sink.Events).Snapshot.PagesSent);
            second.Dispose();
        }
        finally
        {
            Cleanup(dir);
        }
    }

    [Fact]
    public async Task Stack_coordinator_collate_true_uses_collated_sheet_order()
    {
        var dir = TempDir();
        try
        {
            var pdf = WritePdf(Path.Combine(dir, "ten.pdf"), 10);
            var sink = new Sink();
            var backend = new RecordingBackend();
            using var coordinator = new DuplexStackCoordinator(dir, sink, backendFactory: _ => backend);
            var job = Job(pdf, Enumerable.Range(1, 10).ToList(), pagesPerSheet: 4,
                colorMode: ColorModes.Grayscale, collate: true, copies: 2,
                mode: PrintSequenceMode.ManualDuplex, id: "COLLATED");
            var started = await coordinator.StartBatchAsync(new[] { job }, new PrintSafetyGate());
            Assert.Equal(StackRunPhase.AwaitingFlip, started.Phase);
            Assert.Equal(4, started.TotalSheets);
            Assert.Equal(new int?[] { 1, 3, 1, 3 }, backend.Commands.Select(c => c.Side.PageNumber).ToArray());
            Assert.All(backend.Commands, c => Assert.Equal(ColorModes.Grayscale, c.ColorMode));
        }
        finally
        {
            Cleanup(dir);
        }
    }
}
