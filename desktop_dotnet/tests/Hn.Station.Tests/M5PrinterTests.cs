using Hn.Core.Duplex;
using Hn.Core.Printing;
using Hn.Documents.Conversion;
using Hn.Printing;
using Hn.Raster;

namespace Hn.Station.Tests;

public class M5PrinterTests : IDisposable
{
    private readonly string _dir;

    public M5PrinterTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "hn-m5-printer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string PathFor(string name) => Path.Combine(_dir, name);

    private string WritePdf(string name, int pages)
    {
        var path = PathFor(name);
        Assert.True(DryRunPdf.WriteDryRunPdf(path, pages, overwrite: true, title: name));
        return path;
    }

    private static StationPreparedPdf Prep(int[] pages, bool nup = false, int pagesPerSheet = 1) =>
        new(
            PdfPath: Path.Combine(Path.GetTempPath(), "hn-m5-dummy.pdf"),
            TotalPages: pages.Length == 0 ? 0 : pages.Max(),
            SourcePageIndices: pages.ToArray(),
            EffectivePageIndices: pages.ToArray(),
            EffectivePageRange: string.Empty,
            PagesPerSheet: pagesPerSheet,
            NupApplied: nup);

    // ------------------------------------------------------------------ Recording backend
    private sealed class RecordingBackend : IPrintBackend
    {
        private readonly bool _failOnPrint;
        private readonly int _failAfterPages;
        private readonly string _failCode;
        private readonly string _failMessage;

        public RecordingBackend(
            bool recordOnly = true,
            bool failOnPrint = false,
            int failAfterPages = 0,
            string failCode = PrintErrorCodes.PrintFailed,
            string failMessage = "simulated failure")
        {
            RecordOnly = recordOnly;
            _failOnPrint = failOnPrint;
            _failAfterPages = failAfterPages;
            _failCode = failCode;
            _failMessage = failMessage;
        }

        public string Name => "recording";
        public bool RecordOnly { get; }
        public List<PrintJobSpec> Jobs { get; } = new();
        public List<PrintSide> Sides { get; } = new();
        public List<PrintPageCommand> Pages { get; } = new();
        public List<string> Events { get; } = new();
        public int DisposeCount { get; private set; }
        public int AbortCount { get; private set; }

        public void BeginJob(PrintJobSpec job)
        {
            Jobs.Add(job);
            Events.Add("BeginJob");
        }

        public void BeginChunk(PrintChunkPlan chunk, PrintJobSpec job) => Events.Add("BeginChunk");

        public void PrintPage(PrintPageCommand page, PrintJobSpec job)
        {
            if (_failOnPrint && Pages.Count >= _failAfterPages)
            {
                throw new PrintBackendException(_failCode, _failMessage, Pages.Count, 1);
            }

            Pages.Add(page);
            Sides.Add(page.Side);
            Events.Add("PrintPage");
        }

        public void EndChunk(PrintChunkPlan chunk, PrintJobSpec job) => Events.Add("EndChunk");

        public DrainResult WaitChunkDrained(PrintChunkPlan chunk, PrintJobSpec job, CancellationToken cancellationToken)
        {
            Events.Add("WaitChunkDrained");
            return DrainResult.DrainedNow();
        }

        public void EndJob(PrintJobSpec job) => Events.Add("EndJob");

        public void AbortJob(PrintJobSpec job, string reason)
        {
            AbortCount++;
            Events.Add("AbortJob");
        }

        public void Dispose() => DisposeCount++;
    }

    private static Func<string, string, DocumentConversionOptions, DocumentConversionResult> PdfConverter(
        int pages = 2,
        Action<DocumentConversionOptions>? inspect = null) =>
        (source, output, options) =>
        {
            inspect?.Invoke(options);
            File.WriteAllBytes(output, DryRunPdf.BuildPdf(pages));
            return new DocumentConversionResult(true, null, output, "fake");
        };

    // ------------------------------------------------------------------ 1. DryRunPdf
    [Fact]
    public void EscapePdfText_matches_python_rules()
    {
        Assert.Equal("a\\(b\\)c\\\\d  ??", DryRunPdf.EscapePdfText("a(b)c\\d\n\t中文"));
        Assert.Equal("plain 123", DryRunPdf.EscapePdfText("plain 123"));
        Assert.Equal(string.Empty, DryRunPdf.EscapePdfText(null));
    }

    [Fact]
    public void BuildPdf_one_and_three_pages_are_valid_pdfium_documents()
    {
        var one = PathFor("one.pdf");
        Assert.True(DryRunPdf.WriteDryRunPdf(one, 1));
        using (var doc = new PdfiumGrayDocument(one))
        {
            Assert.Equal(1, doc.PageCount);
        }

        var three = PathFor("three.pdf");
        Assert.True(DryRunPdf.WriteDryRunPdf(
            three,
            3,
            overwrite: false,
            title: "测试(1)\\x",
            batchId: "batch-x",
            lines: new[] { "line(a)\\b 中文", "第二行" }));
        using (var doc = new PdfiumGrayDocument(three))
        {
            Assert.Equal(3, doc.PageCount);
            var text = doc.ExtractPageText(0);
            Assert.Contains("DRY RUN", text, StringComparison.Ordinal);
            Assert.Contains("(1)", text, StringComparison.Ordinal);
            Assert.Contains("line(a)", text, StringComparison.Ordinal);
            Assert.Contains("??", text, StringComparison.Ordinal);
        }

        var raw = File.ReadAllBytes(three);
        Assert.StartsWith("%PDF-1.4", System.Text.Encoding.ASCII.GetString(raw, 0, 8), StringComparison.Ordinal);
        Assert.Contains("%%EOF", System.Text.Encoding.ASCII.GetString(raw), StringComparison.Ordinal);
    }

    [Fact]
    public void WriteDryRunPdf_does_not_overwrite_unless_requested()
    {
        var path = PathFor("overwrite.pdf");
        Assert.True(DryRunPdf.WriteDryRunPdf(path, 2, title: "first"));
        var first = File.ReadAllBytes(path);

        Assert.False(DryRunPdf.WriteDryRunPdf(path, 3, overwrite: false, title: "second"));
        Assert.Equal(first, File.ReadAllBytes(path));
        using (var doc = new PdfiumGrayDocument(path))
        {
            Assert.Equal(2, doc.PageCount);
        }

        Assert.True(DryRunPdf.WriteDryRunPdf(path, 3, overwrite: true, title: "second"));
        using (var doc = new PdfiumGrayDocument(path))
        {
            Assert.Equal(3, doc.PageCount);
        }

        Assert.NotEqual(first, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public void BuildPdf_supports_the_5000_page_boundary()
    {
        var bytes = DryRunPdf.BuildPdf(5000, title: "large", batchId: "large-batch");
        Assert.True(bytes.Length > 1_000_000);
        Assert.StartsWith("%PDF-1.4", System.Text.Encoding.ASCII.GetString(bytes, 0, 8), StringComparison.Ordinal);
        Assert.Contains("%%EOF", System.Text.Encoding.ASCII.GetString(bytes, bytes.Length - 32, 32), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(5001)]
    public void BuildPdf_rejects_out_of_range_page_counts(int count)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DryRunPdf.BuildPdf(count));
        var path = PathFor($"invalid-{count}.pdf");
        Assert.Throws<ArgumentOutOfRangeException>(() => DryRunPdf.WriteDryRunPdf(path, count));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void BatchPdfPath_uses_dryrun_directory_and_validates_batch_id()
    {
        var batchId = Guid.NewGuid().ToString("D");
        var expected = Path.Combine(_dir, "dryrun", batchId + ".pdf");
        Assert.Equal(expected, DryRunPdf.BatchPdfPath(_dir, batchId));
        Assert.Throws<ProtocolException>(() => DryRunPdf.BatchPdfPath(_dir, "NOT-A-UUID"));
        Assert.Throws<ProtocolException>(() => DryRunPdf.BatchPdfPath(_dir, Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public void RenderBatch_uses_ledger_page_count_falls_back_to_expected_sheets_and_throws_when_missing()
    {
        var ledgerPath = PathFor("dryrun-ledger.db");
        using var ledger = new StationLedger(ledgerPath, "STATION-TEST-1");
        var batchWithPages = Guid.NewGuid().ToString("D");
        var batchWithSheets = Guid.NewGuid().ToString("D");
        var batchEmpty = Guid.NewGuid().ToString("D");
        var (_, created) = ledger.BeginBatch(
            batchWithPages,
            orderId: "order-77",
            taskIds: new[] { "task-1" },
            expectedSheets: 4,
            pageCount: 2);
        Assert.True(created);
        ledger.BeginBatch(batchWithSheets, expectedSheets: 3, pageCount: 0);
        ledger.BeginBatch(batchEmpty, expectedSheets: 0, pageCount: 0);

        var expectedPath = Path.Combine(_dir, "dryrun", batchWithPages + ".pdf");
        var path = DryRunPdf.RenderBatch(ledger, batchWithPages, _dir);
        Assert.Equal(expectedPath, path);
        Assert.True(File.Exists(path));
        using (var doc = new PdfiumGrayDocument(path))
        {
            Assert.Equal(2, doc.PageCount);
            var text = doc.ExtractPageText(0);
            Assert.Contains("order order-77", text, StringComparison.Ordinal);
            Assert.Contains(batchWithPages, text, StringComparison.Ordinal);
        }

        // overwrite=false：返回已有路径且绝不覆盖。
        var unchangedPath = DryRunPdf.RenderBatch(ledger, batchWithPages, _dir, pageCount: 5, overwrite: false);
        Assert.Equal(expectedPath, unchangedPath);
        using (var doc = new PdfiumGrayDocument(expectedPath))
        {
            Assert.Equal(2, doc.PageCount);
        }

        // overwrite=true：按显式页数重写。
        var overwritten = DryRunPdf.RenderBatch(ledger, batchWithPages, _dir, pageCount: 5, overwrite: true);
        Assert.Equal(expectedPath, overwritten);
        using (var doc = new PdfiumGrayDocument(expectedPath))
        {
            Assert.Equal(5, doc.PageCount);
        }

        // Python render_batch 只读账本：不改 page_count/expected_sheets/dryrun_path。
        var record = ledger.GetBatch(batchWithPages)!;
        Assert.Equal(2, record.PageCount);
        Assert.Equal(4, record.ExpectedSheets);
        Assert.Equal(string.Empty, record.DryrunPath);

        // 没有 page_count ⇒ expected_sheets；两者都 0 ⇒ 1 页。
        var sheetsPath = DryRunPdf.RenderBatch(ledger, batchWithSheets, _dir);
        using (var doc = new PdfiumGrayDocument(sheetsPath))
        {
            Assert.Equal(3, doc.PageCount);
            Assert.Contains("batch " + batchWithSheets, doc.ExtractPageText(0), StringComparison.Ordinal);
        }

        var emptyPath = DryRunPdf.RenderBatch(ledger, batchEmpty, _dir);
        using (var doc = new PdfiumGrayDocument(emptyPath))
        {
            Assert.Equal(1, doc.PageCount);
        }

        var missing = Guid.NewGuid().ToString("D");
        Assert.Throws<LedgerException>(() => DryRunPdf.RenderBatch(ledger, missing, _dir));
        Assert.False(File.Exists(Path.Combine(_dir, "dryrun", missing + ".pdf")));
    }

    // ------------------------------------------------------------------ 2/3/4. PreparePdf
    [Fact]
    public void PreparePdf_pdf_passthrough_respects_page_range_and_selection()
    {
        var source = WritePdf("range-src.pdf", 5);
        var output = PathFor("range-out.pdf");
        using var printer = new RealStationPrinter("Queue-A", "A4");
        var prepared = printer.PreparePdf(
            source,
            output,
            "md5",
            new StationPrintOptions { PageRange = "2-4", FileName = "range-src.pdf" });

        Assert.Equal(Path.GetFullPath(output), prepared.PdfPath);
        Assert.True(File.Exists(output));
        Assert.Equal(5, prepared.TotalPages);
        Assert.Equal(new[] { 2, 3, 4 }, prepared.SourcePageIndices.ToArray());
        Assert.Equal(new[] { 2, 3, 4 }, prepared.EffectivePageIndices.ToArray());
        Assert.Equal("2-4", prepared.EffectivePageRange);
        Assert.Equal(1, prepared.PagesPerSheet);
        Assert.False(prepared.NupApplied);
        using (var doc = new PdfiumGrayDocument(output))
        {
            Assert.Equal(5, doc.PageCount);
        }

        var all = printer.PreparePdf(
            source,
            PathFor("range-all.pdf"),
            "md5",
            new StationPrintOptions { PageRange = "not-a-range", FileName = "range-src.pdf" });
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, all.SourcePageIndices.ToArray());
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, all.EffectivePageIndices.ToArray());
        Assert.Equal("not-a-range", all.EffectivePageRange);

        var empty = printer.PreparePdf(
            source,
            PathFor("range-empty.pdf"),
            "md5",
            new StationPrintOptions { PageRange = "", FileName = "range-src.pdf" });
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, empty.SourcePageIndices.ToArray());
        Assert.Equal(string.Empty, empty.EffectivePageRange);
    }

    [Fact]
    public void PreparePdf_pdf_same_source_and_output_is_noop()
    {
        var path = WritePdf("same.pdf", 3);
        var before = File.ReadAllBytes(path);
        using var printer = new RealStationPrinter("Queue-A");
        var prepared = printer.PreparePdf(path, path, "", new StationPrintOptions { FileName = "same.pdf" });
        Assert.Equal(Path.GetFullPath(path), prepared.PdfPath);
        Assert.Equal(before, File.ReadAllBytes(path));
        using var doc = new PdfiumGrayDocument(path);
        Assert.Equal(3, doc.PageCount);
    }

    [Fact]
    public void PreparePdf_pdf_same_path_with_nup_replaces_in_place()
    {
        var path = WritePdf("inplace-nup.pdf", 4);
        using var printer = new RealStationPrinter("Queue-A");
        var prepared = printer.PreparePdf(
            path,
            path,
            "md5",
            new StationPrintOptions { FileName = "inplace-nup.pdf", PagesPerSheet = 2 });
        Assert.True(prepared.NupApplied);
        Assert.Equal(2, prepared.PagesPerSheet);
        Assert.Equal(new[] { 1, 2 }, prepared.EffectivePageIndices.ToArray());
        using var doc = new PdfiumGrayDocument(path);
        Assert.Equal(2, doc.PageCount);
    }

    [Fact]
    public void PreparePdf_accepts_converter_that_writes_the_final_output_path_directly()
    {
        var source = PathFor("direct.txt");
        File.WriteAllText(source, "x");
        var output = PathFor("direct-out.pdf");
        var converter = new Func<string, string, DocumentConversionOptions, DocumentConversionResult>(
            (src, outPath, opt) =>
            {
                File.WriteAllBytes(output, DryRunPdf.BuildPdf(2));
                return new DocumentConversionResult(true, null, output, "fake");
            });
        using var printer = new RealStationPrinter("Queue-A", converter: converter);
        var prepared = printer.PreparePdf(source, output, "md5", new StationPrintOptions { FileName = "direct.txt" });
        Assert.False(prepared.NupApplied);
        Assert.True(File.Exists(output));
        Assert.False(File.Exists(output + ".part.pdf"));
        using var doc = new PdfiumGrayDocument(output);
        Assert.Equal(2, doc.PageCount);
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void PreparePdf_allow_cloud_com_requires_admin_and_explicit_allow(bool admin, bool allow, bool expected)
    {
        var source = PathFor($"cloud-{admin}-{allow}.txt");
        File.WriteAllText(source, "hello");
        DocumentConversionOptions? captured = null;
        var output = PathFor($"cloud-{admin}-{allow}.pdf");
        using var printer = new RealStationPrinter(
            "Queue-A",
            "a4",
            converter: PdfConverter(2, opt => captured = opt));

        var prepared = printer.PreparePdf(
            source,
            output,
            "md5",
            new StationPrintOptions
            {
                UploaderIsAdmin = admin,
                AllowCloudCom = allow,
                ImageOrientation = "landscape",
                FileName = "cloud.txt",
            });

        Assert.NotNull(captured);
        Assert.True(captured!.FromCloud);
        Assert.Equal(expected, captured.AllowCloudCom);
        Assert.Equal("landscape", captured.ImageOrientation);
        Assert.Null(captured.PptLayout);
        Assert.Equal(2, prepared.TotalPages);
        Assert.True(File.Exists(output));
        Assert.False(File.Exists(output + ".part.pdf"));
        using var doc = new PdfiumGrayDocument(output);
        Assert.Equal(2, doc.PageCount);
    }

    [Fact]
    public void PreparePdf_invalid_image_orientation_falls_back_to_auto()
    {
        var source = PathFor("orient.txt");
        File.WriteAllText(source, "hello");
        DocumentConversionOptions? captured = null;
        using var printer = new RealStationPrinter(
            "Queue-A",
            converter: PdfConverter(1, opt => captured = opt));
        printer.PreparePdf(
            source,
            PathFor("orient.pdf"),
            "md5",
            new StationPrintOptions
            {
                UploaderIsAdmin = true,
                AllowCloudCom = true,
                ImageOrientation = "sideways",
                FileName = "orient.txt",
            });
        Assert.NotNull(captured);
        Assert.Equal("auto", captured!.ImageOrientation);
        Assert.True(captured.AllowCloudCom);
    }

    [Theory]
    [InlineData("deck.pptx", "{\"layout\":\"handouts\",\"slides_per_page\":4,\"handout_order\":\"vertical\"}", true)]
    [InlineData("doc.docx", "{\"layout\":\"handouts\",\"slides_per_page\":4}", false)]
    [InlineData("deck.pptx", "{}", false)]
    [InlineData("notes.txt", "{\"layout\":\"handouts\"}", false)]
    public void PreparePdf_passes_ppt_layout_only_for_presentations_with_real_options(
        string fileName,
        string pptJson,
        bool expectLayout)
    {
        var source = PathFor("src-" + Guid.NewGuid().ToString("N") + Path.GetExtension(fileName));
        File.WriteAllText(source, "dummy");
        DocumentConversionOptions? captured = null;
        using var printer = new RealStationPrinter(
            "Queue-A",
            converter: PdfConverter(1, opt => captured = opt));

        printer.PreparePdf(
            source,
            PathFor("ppt-" + Guid.NewGuid().ToString("N") + ".pdf"),
            "md5",
            new StationPrintOptions { PptOptionsJson = pptJson, FileName = fileName });

        Assert.NotNull(captured);
        if (expectLayout)
        {
            Assert.NotNull(captured!.PptLayout);
            Assert.Equal("handouts", captured.PptLayout!.Layout);
            Assert.Equal(4, captured.PptLayout.SlidesPerPage);
            Assert.Equal("vertical", captured.PptLayout.HandoutOrder);
        }
        else
        {
            Assert.Null(captured!.PptLayout);
        }
    }

    [Fact]
    public void PreparePdf_conversion_failure_cleans_part_and_preserves_code()
    {
        var source = PathFor("bad.txt");
        File.WriteAllText(source, "x");
        var output = PathFor("bad-out.pdf");
        Func<string, string, DocumentConversionOptions, DocumentConversionResult> failing =
            (src, outPath, opt) =>
            {
                File.WriteAllBytes(outPath, new byte[] { 1, 2, 3, 4 });
                return new DocumentConversionResult(false, "转换引擎失败", outPath, "fake", "UNSUPPORTED_FORMAT");
            };
        using var printer = new RealStationPrinter("Queue-A", converter: failing);
        var exception = Assert.Throws<StationPrintException>(() =>
            printer.PreparePdf(source, output, "md5", new StationPrintOptions { FileName = "bad.txt" }));
        Assert.Equal("UNSUPPORTED_FORMAT", exception.Code);
        Assert.Contains("转换引擎失败", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(output + ".part.pdf"));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void PreparePdf_converter_exception_is_wrapped_as_convert_failed_and_cleans_part()
    {
        var source = PathFor("throw.txt");
        File.WriteAllText(source, "x");
        var output = PathFor("throw-out.pdf");
        Func<string, string, DocumentConversionOptions, DocumentConversionResult> throwing =
            (src, outPath, opt) =>
            {
                File.WriteAllBytes(outPath, new byte[] { 1, 2, 3, 4 });
                throw new InvalidOperationException("converter exploded");
            };
        using var printer = new RealStationPrinter("Queue-A", converter: throwing);
        var exception = Assert.Throws<StationPrintException>(() =>
            printer.PreparePdf(source, output, "md5", new StationPrintOptions { FileName = "throw.txt" }));
        Assert.Equal("CONVERT_FAILED", exception.Code);
        Assert.Contains("converter exploded", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(output + ".part.pdf"));
        Assert.False(File.Exists(output));
    }

    [Fact]
    public void PreparePdf_cancellation_cleans_part_and_throws_cancelled_code()
    {
        var source = PathFor("cancel.txt");
        File.WriteAllText(source, "x");
        var output = PathFor("cancel-out.pdf");
        using var printer = new RealStationPrinter("Queue-A", converter: PdfConverter(2));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var exception = Assert.Throws<StationPrintException>(() =>
            printer.PreparePdf(source, output, "md5", new StationPrintOptions(), cts.Token));
        Assert.Equal("CANCELLED", exception.Code);
        Assert.False(File.Exists(output + ".part.pdf"));
        Assert.False(File.Exists(output));

        Func<string, string, DocumentConversionOptions, DocumentConversionResult> cancelled =
            (src, outPath, opt) =>
            {
                File.WriteAllBytes(outPath, new byte[] { 1, 2, 3, 4 });
                return new DocumentConversionResult(false, "取消", outPath, "fake", "CANCELLED");
            };
        using var printer2 = new RealStationPrinter("Queue-A", converter: cancelled);
        var output2 = PathFor("cancel-out2.pdf");
        var exception2 = Assert.Throws<StationPrintException>(() =>
            printer2.PreparePdf(source, output2, "md5", new StationPrintOptions()));
        Assert.Equal("CANCELLED", exception2.Code);
        Assert.False(File.Exists(output2 + ".part.pdf"));
        Assert.False(File.Exists(output2));
    }

    // ------------------------------------------------------------------ 4. N-up
    [Fact]
    public void PreparePdf_nup_two_up_uses_selected_pages()
    {
        var source = WritePdf("nup-src.pdf", 5);
        var output = PathFor("nup-out.pdf");
        using var printer = new RealStationPrinter("Queue-A");
        var prepared = printer.PreparePdf(
            source,
            output,
            "md5",
            new StationPrintOptions { FileName = "doc.pdf", PagesPerSheet = 2, PageRange = "2-4" });

        Assert.True(prepared.NupApplied);
        Assert.Equal(2, prepared.PagesPerSheet);
        Assert.Equal(new[] { 2, 3, 4 }, prepared.SourcePageIndices.ToArray());
        Assert.Equal(new[] { 1, 2 }, prepared.EffectivePageIndices.ToArray());
        Assert.Equal(string.Empty, prepared.EffectivePageRange);
        Assert.Equal(Path.GetFullPath(output), prepared.PdfPath);
        Assert.False(File.Exists(output + ".part.pdf"));
        using var doc = new PdfiumGrayDocument(output);
        Assert.Equal(2, doc.PageCount);
    }

    [Theory]
    [InlineData("doc.pdf", 1)]
    [InlineData("photo.png", 2)]
    [InlineData("archive.zip", 4)]
    public void PreparePdf_skips_nup_when_not_applicable_or_one_per_sheet(string fileName, int pagesPerSheet)
    {
        var source = WritePdf("nonup-" + Guid.NewGuid().ToString("N") + ".pdf", 5);
        var output = PathFor("nonup-out-" + Guid.NewGuid().ToString("N") + ".pdf");
        using var printer = new RealStationPrinter("Queue-A");
        var prepared = printer.PreparePdf(
            source,
            output,
            "md5",
            new StationPrintOptions { FileName = fileName, PagesPerSheet = pagesPerSheet });

        Assert.False(prepared.NupApplied);
        Assert.Equal(1, prepared.PagesPerSheet);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, prepared.SourcePageIndices.ToArray());
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, prepared.EffectivePageIndices.ToArray());
        using var doc = new PdfiumGrayDocument(output);
        Assert.Equal(5, doc.PageCount);
    }

    [Fact]
    public void PreparePdf_nup_applies_after_conversion_and_cleans_part()
    {
        var source = PathFor("deck.docx");
        File.WriteAllText(source, "dummy");
        var output = PathFor("deck-out.pdf");
        using var printer = new RealStationPrinter("Queue-A", converter: PdfConverter(4));
        var prepared = printer.PreparePdf(
            source,
            output,
            "md5",
            new StationPrintOptions { FileName = "deck.docx", PagesPerSheet = 4, PageRange = "1-4" });

        Assert.True(prepared.NupApplied);
        Assert.Equal(4, prepared.PagesPerSheet);
        Assert.Equal(new[] { 1, 2, 3, 4 }, prepared.SourcePageIndices.ToArray());
        Assert.Equal(new[] { 1 }, prepared.EffectivePageIndices.ToArray());
        Assert.Equal(string.Empty, prepared.EffectivePageRange);
        Assert.False(File.Exists(output + ".part.pdf"));
        using var doc = new PdfiumGrayDocument(output);
        Assert.Equal(1, doc.PageCount);
    }

    // ------------------------------------------------------------------ 5. PrintPdf
    [Fact]
    public void PrintPdf_large_job_uses_shared_chunking_and_drain_guard()
    {
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var prepared = Prep(Enumerable.Range(1, 61).ToArray());
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions
            {
                FileName = "large.pdf",
                JobName = "Large-Job",
                Duplex = "off",
                Paper = "A4",
            });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(61, backend.Pages.Count);
        Assert.Equal(2, backend.Events.Count(e => e == "BeginChunk"));
        Assert.Equal(2, backend.Events.Count(e => e == "EndChunk"));
        Assert.Contains("WaitChunkDrained", backend.Events);
        Assert.Equal(0, backend.AbortCount);
    }

    [Fact]
    public void PrintPdf_simplex_collated_color_uses_planner_order_and_job_fields()
    {
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "a4", backendFactory: () => backend);
        var prepared = Prep(new[] { 1, 2, 3 });
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions
            {
                FileName = "doc.pdf",
                JobName = "Job-1",
                Copies = 2,
                Collate = true,
                ColorMode = "color",
                Duplex = "off",
                Paper = "A4",
                PrinterName = "ignored-queue",
            });

        Assert.True(result.Ok, result.Message);
        Assert.Single(backend.Jobs);
        var job = backend.Jobs[0];
        Assert.Equal("Queue-A", job.PrinterName);
        Assert.Equal("A4", job.Paper);
        Assert.Equal("off", job.Duplex);
        Assert.Equal("color", job.ColorMode);
        Assert.False(job.Monochrome);
        Assert.Equal(1, job.Copies);
        Assert.Equal(new int?[] { 1, 2, 3, 1, 2, 3 }, backend.Sides.Select(s => s.PageNumber).ToArray());
        Assert.All(backend.Sides, side =>
        {
            Assert.Equal("color", side.ColorMode);
            Assert.False(side.Monochrome);
            Assert.Equal("doc.pdf", side.Label);
        });
        Assert.Equal(1, backend.DisposeCount);
        Assert.Equal(0, backend.AbortCount);
    }

    [Fact]
    public void PrintPdf_simplex_uncollated_repeats_each_page()
    {
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var prepared = Prep(new[] { 1, 2, 3 });
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions { FileName = "doc.pdf", Copies = 3, Collate = false, ColorMode = "grayscale" });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(
            new int?[] { 1, 1, 1, 2, 2, 2, 3, 3, 3 },
            backend.Sides.Select(s => s.PageNumber).ToArray());
    }

    [Fact]
    public void PrintPdf_auto_duplex_4_pages_sets_duplex_on_and_short_edge()
    {
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var prepared = Prep(new[] { 1, 2, 3, 4 });
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions
            {
                FileName = "doc.pdf",
                Duplex = "on",
                DuplexMode = "short_edge",
                Copies = 1,
                ColorMode = "bw",
            });

        Assert.True(result.Ok, result.Message);
        Assert.Equal("on", backend.Jobs[0].Duplex);
        Assert.Equal("short-edge", backend.Jobs[0].DuplexMode);
        Assert.Equal(new int?[] { 1, 2, 3, 4 }, backend.Sides.Select(s => s.PageNumber).ToArray());
        Assert.All(backend.Sides, side =>
        {
            Assert.Equal("bw", side.ColorMode);
            Assert.True(side.Monochrome);
        });
        Assert.True(backend.Jobs[0].Monochrome);
    }

    [Fact]
    public void PrintPdf_single_page_duplex_on_applies_hard_gate_off()
    {
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var prepared = Prep(new[] { 1 });
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions
            {
                FileName = "one.pdf",
                Duplex = "on",
                Copies = 2,
                Collate = true,
                ColorMode = "color",
            });

        Assert.True(result.Ok, result.Message);
        var job = backend.Jobs[0];
        Assert.Equal("off", job.Duplex);
        Assert.Equal("color", job.ColorMode);
        Assert.Equal(new int?[] { 1, 1 }, backend.Sides.Select(s => s.PageNumber).ToArray());
    }

    [Fact]
    public void PrintPdf_without_simplex_pages_page_order_equals_PrintSequencePlanner_result()
    {
        var pages = new[] { 1, 2, 3, 4, 5 };
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var prepared = Prep(pages);
        var options = new StationPrintOptions
        {
            FileName = "doc.pdf",
            Duplex = "on",
            Copies = 2,
            Collate = false,
            ColorMode = "grayscale",
            DuplexMode = "long-edge",
        };

        var result = printer.PrintPdf(prepared.PdfPath, prepared, options);
        Assert.True(result.Ok, result.Message);
        Assert.Single(backend.Jobs);
        Assert.Equal("on", backend.Jobs[0].Duplex);

        // 没有 simplex_pages 时整单页序完全由 PrintSequencePlanner 决定。
        var expected = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Label = "doc.pdf",
            Pages = pages,
            Copies = 2,
            Mode = PrintSequenceMode.AutoDuplex,
            Collate = false,
            ColorMode = "grayscale",
            DuplexMode = "long-edge",
            PrinterName = "Queue-A",
            Paper = "A4",
            Orientation = "portrait",
        });
        Assert.Equal(
            expected.SingleSides!.Select(s => s.PageNumber).ToArray(),
            backend.Sides.Select(s => s.PageNumber).ToArray());
        Assert.Equal(
            expected.SingleSides!.Select(s => s.SheetIndex).ToArray(),
            backend.Sides.Select(s => s.SheetIndex).ToArray());
    }

    [Fact]
    public void PrintPdf_split_simplex_pages_prints_simplex_job_then_auto_duplex_job()
    {
        var backend = new RecordingBackend();
        var factoryCalls = 0;
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            backendFactory: () =>
            {
                factoryCalls++;
                return backend;
            });
        var prepared = Prep(new[] { 1, 2, 3, 4 });
        var options = new StationPrintOptions
        {
            FileName = "doc.pdf",
            JobName = "Job",
            Duplex = "on",
            Copies = 1,
            Collate = true,
            ColorMode = "color",
            SimplexPages = "1",
        };

        var result = printer.PrintPdf(prepared.PdfPath, prepared, options);

        Assert.True(result.Ok, result.Message);
        Assert.Equal(2, backend.Jobs.Count);
        Assert.Equal(2, factoryCalls);
        Assert.Equal(2, backend.DisposeCount);
        var coverJob = backend.Jobs[0];
        var bodyJob = backend.Jobs[1];
        Assert.Equal("off", coverJob.Duplex);
        Assert.Equal("on", bodyJob.Duplex);
        Assert.Contains("[simplex]", coverJob.JobName, StringComparison.Ordinal);
        Assert.Contains("[auto]", bodyJob.JobName, StringComparison.Ordinal);
        Assert.Equal(new int?[] { 1, 2, 3, 4 }, backend.Sides.Select(s => s.PageNumber).ToArray());
        Assert.Equal(new int?[] { 1 }, backend.Sides.Take(1).Select(s => s.PageNumber).ToArray());
        Assert.Equal(new int?[] { 2, 3, 4 }, backend.Sides.Skip(1).Select(s => s.PageNumber).ToArray());
        Assert.All(backend.Sides, side =>
        {
            Assert.Equal("color", side.ColorMode);
            Assert.False(side.Monochrome);
        });
        Assert.Equal("color", coverJob.ColorMode);
        Assert.Equal("color", bodyJob.ColorMode);
    }

    [Fact]
    public void PrintPdf_split_all_selected_pages_simplex_becomes_single_simplex_job()
    {
        var backend = new RecordingBackend();
        var factoryCalls = 0;
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            backendFactory: () =>
            {
                factoryCalls++;
                return backend;
            });
        var prepared = Prep(new[] { 1, 2, 3, 4 });
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions
            {
                FileName = "doc.pdf",
                JobName = "Job",
                Duplex = "on",
                Copies = 1,
                Collate = true,
                SimplexPages = "1-4",
            });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(1, factoryCalls);
        Assert.Single(backend.Jobs);
        Assert.Equal("off", backend.Jobs[0].Duplex);
        Assert.Contains("[simplex]", backend.Jobs[0].JobName, StringComparison.Ordinal);
        Assert.Equal(new int?[] { 1, 2, 3, 4 }, backend.Sides.Select(s => s.PageNumber).ToArray());
        Assert.Equal(1, backend.DisposeCount);
    }

    [Fact]
    public void PrintPdf_split_body_single_page_still_applies_hard_gate()
    {
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var prepared = Prep(new[] { 1, 2, 3, 4 });
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions
            {
                FileName = "doc.pdf",
                JobName = "Job",
                Duplex = "on",
                Copies = 1,
                Collate = true,
                SimplexPages = "1-3",
            });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(2, backend.Jobs.Count);
        Assert.Equal("off", backend.Jobs[0].Duplex);
        Assert.Equal("off", backend.Jobs[1].Duplex);
        Assert.Equal(new int?[] { 1, 2, 3 }, backend.Sides.Take(3).Select(s => s.PageNumber).ToArray());
        Assert.Equal(new int?[] { 4 }, backend.Sides.Skip(3).Select(s => s.PageNumber).ToArray());
    }

    [Fact]
    public void PrintPdf_split_with_no_simplex_intersection_keeps_single_auto_duplex_job()
    {
        var backend = new RecordingBackend();
        var factoryCalls = 0;
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            backendFactory: () =>
            {
                factoryCalls++;
                return backend;
            });
        var prepared = Prep(new[] { 1, 2, 3, 4 });
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions
            {
                FileName = "doc.pdf",
                JobName = "Job",
                Duplex = "on",
                Copies = 1,
                Collate = true,
                SimplexPages = "99",
            });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(1, factoryCalls);
        Assert.Single(backend.Jobs);
        Assert.Equal("on", backend.Jobs[0].Duplex);
        Assert.Equal(new int?[] { 1, 2, 3, 4 }, backend.Sides.Select(s => s.PageNumber).ToArray());
    }

    [Fact]
    public void PrintPdf_ignores_simplex_pages_when_nup_applied()
    {
        var backend = new RecordingBackend();
        var factoryCalls = 0;
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            backendFactory: () =>
            {
                factoryCalls++;
                return backend;
            });
        var prepared = new StationPreparedPdf(
            PdfPath: "dummy.pdf",
            TotalPages: 4,
            SourcePageIndices: new[] { 1, 2, 3, 4 },
            EffectivePageIndices: new[] { 1, 2 },
            EffectivePageRange: string.Empty,
            PagesPerSheet: 2,
            NupApplied: true);
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions
            {
                FileName = "doc.pdf",
                JobName = "Job",
                Duplex = "on",
                Copies = 1,
                Collate = true,
                SimplexPages = "1,2",
            });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(1, factoryCalls);
        Assert.Single(backend.Jobs);
        Assert.Equal("on", backend.Jobs[0].Duplex);
        Assert.Equal(new int?[] { 1, 2 }, backend.Sides.Select(s => s.PageNumber).ToArray());
    }

    [Fact]
    public void PrintPdf_split_applies_copies_and_collate_to_both_plans()
    {
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var prepared = Prep(new[] { 1, 2, 3, 4 });
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions
            {
                FileName = "doc.pdf",
                JobName = "Job",
                Duplex = "on",
                Copies = 2,
                Collate = true,
                SimplexPages = "1",
            });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(2, backend.Jobs.Count);
        Assert.Equal("off", backend.Jobs[0].Duplex);
        Assert.Equal("on", backend.Jobs[1].Duplex);
        var coverExpected = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Label = "doc.pdf",
            Pages = new[] { 1 },
            Copies = 2,
            Mode = PrintSequenceMode.Simplex,
            Collate = true,
            PrinterName = "Queue-A",
            Paper = "A4",
            Orientation = "portrait",
        });
        var bodyExpected = PrintSequencePlanner.Build(new PrintSequenceOptions
        {
            Label = "doc.pdf",
            Pages = new[] { 2, 3, 4 },
            Copies = 2,
            Mode = PrintSequenceMode.AutoDuplex,
            Collate = true,
            PrinterName = "Queue-A",
            Paper = "A4",
            Orientation = "portrait",
        });
        var coverSides = coverExpected.SingleSides!;
        var bodySides = bodyExpected.SingleSides!;
        Assert.Equal(new int?[] { 1, 1 }, coverSides.Select(s => s.PageNumber).ToArray());
        Assert.Equal(
            coverSides.Select(s => s.PageNumber).ToArray(),
            backend.Sides.Take(coverSides.Count).Select(s => s.PageNumber).ToArray());
        Assert.Equal(
            bodySides.Select(s => s.PageNumber).ToArray(),
            backend.Sides.Skip(coverSides.Count).Select(s => s.PageNumber).ToArray());
        Assert.Equal(coverSides.Count + bodySides.Count, backend.Sides.Count);
    }

    [Fact]
    public void PrintPdf_split_intersects_simplex_pages_with_effective_indices_and_preserves_order()
    {
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var prepared = Prep(new[] { 2, 3, 4, 5 });
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions
            {
                FileName = "doc.pdf",
                JobName = "Job",
                Duplex = "on",
                Copies = 1,
                Collate = true,
                PageRange = "2-5",
                SimplexPages = "1,3,5",
            });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(2, backend.Jobs.Count);
        Assert.Equal("off", backend.Jobs[0].Duplex);
        Assert.Equal("on", backend.Jobs[1].Duplex);
        Assert.Equal(new int?[] { 3, 5, 2, 4 }, backend.Sides.Select(s => s.PageNumber).ToArray());
    }

    [Fact]
    public void PrintPdf_after_nup_prints_effective_nup_pages()
    {
        var source = WritePdf("nup-print-src.pdf", 5);
        var output = PathFor("nup-print-out.pdf");
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var prepared = printer.PreparePdf(
            source,
            output,
            "md5",
            new StationPrintOptions { FileName = "doc.pdf", PagesPerSheet = 2, PageRange = "2-4" });
        Assert.Equal(new[] { 1, 2 }, prepared.EffectivePageIndices.ToArray());

        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions { FileName = "doc.pdf", Duplex = "on", Copies = 1, ColorMode = "grayscale" });

        Assert.True(result.Ok, result.Message);
        Assert.Equal("on", backend.Jobs[0].Duplex);
        Assert.Equal(new int?[] { 1, 2 }, backend.Sides.Select(s => s.PageNumber).ToArray());
    }

    [Theory]
    [InlineData("bw", true)]
    [InlineData("grayscale", true)]
    [InlineData("color", false)]
    public void PrintPdf_color_mode_is_normalized_and_forwarded(string colorMode, bool expectedMonochrome)
    {
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var prepared = Prep(new[] { 1, 2 });
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions { FileName = "doc.pdf", ColorMode = colorMode, Copies = 1 });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(colorMode, backend.Jobs[0].ColorMode);
        Assert.Equal(expectedMonochrome, backend.Jobs[0].Monochrome);
        Assert.All(backend.Sides, side =>
        {
            Assert.Equal(colorMode, side.ColorMode);
            Assert.Equal(expectedMonochrome, side.Monochrome);
        });
    }

    [Fact]
    public void PrintPdf_runs_three_pages_on_RecordOnlyBackend_without_throwing()
    {
        var source = WritePdf("record-only.pdf", 3);
        var backend = new RecordOnlyBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var prepared = printer.PreparePdf(
            source,
            PathFor("record-only-out.pdf"),
            "md5",
            new StationPrintOptions { FileName = "record-only.pdf" });

        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions { FileName = "record-only.pdf", Copies = 1 });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(3, backend.PagesRecorded);
        Assert.Contains(backend.Events, e => e.Kind == PrintRecordKind.BeginJob);
        Assert.Contains(backend.Events, e => e.Kind == PrintRecordKind.EndJob);
    }

    [Fact]
    public void PrintPdf_backend_factory_exception_returns_failure()
    {
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            backendFactory: () => throw new InvalidOperationException("no spooler"));
        var prepared = Prep(new[] { 1, 2 });
        var result = printer.PrintPdf(prepared.PdfPath, prepared, new StationPrintOptions { FileName = "doc.pdf" });
        Assert.False(result.Ok);
        Assert.Contains("no spooler", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PrintPdf_partial_output_exception_is_marked_and_not_retried()
    {
        var backend = new RecordingBackend(recordOnly: true, failOnPrint: true, failAfterPages: 1);
        var factoryCalls = 0;
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            backendFactory: () =>
            {
                factoryCalls++;
                return backend;
            });
        var prepared = Prep(new[] { 1, 2, 3 });
        var result = printer.PrintPdf(prepared.PdfPath, prepared, new StationPrintOptions { FileName = "doc.pdf", Copies = 1 });

        Assert.False(result.Ok);
        Assert.Contains("[部分出纸]", result.Message, StringComparison.Ordinal);
        Assert.Equal(1, factoryCalls);
        Assert.Single(backend.Pages);
        Assert.Equal(1, backend.DisposeCount);
        Assert.Equal(1, backend.AbortCount);
    }

    [Fact]
    public void PrintPdf_cancelled_before_start_does_not_create_backend()
    {
        var factoryCalls = 0;
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            backendFactory: () =>
            {
                factoryCalls++;
                return new RecordingBackend();
            });
        var prepared = Prep(new[] { 1, 2 });
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var result = printer.PrintPdf(prepared.PdfPath, prepared, new StationPrintOptions(), cts.Token);
        Assert.False(result.Ok);
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public void PrintPdf_renders_each_side_when_backend_is_not_record_only()
    {
        var source = WritePdf("render-src.pdf", 2);
        var output = PathFor("render-out.pdf");
        var backend = new RecordingBackend(recordOnly: false);
        using var printer = new RealStationPrinter("Queue-A", "A5", backendFactory: () => backend);
        var prepared = printer.PreparePdf(
            source,
            output,
            "md5",
            new StationPrintOptions { FileName = "render-src.pdf" });
        var result = printer.PrintPdf(
            prepared.PdfPath,
            prepared,
            new StationPrintOptions { FileName = "render-src.pdf", ColorMode = "grayscale", Copies = 1 });

        Assert.True(result.Ok, result.Message);
        Assert.Equal(2, backend.Pages.Count);
        Assert.All(backend.Pages, page =>
        {
            Assert.NotEqual(IntPtr.Zero, page.PixelPointer);
            Assert.Equal(PrintBitmapFormat.Mono1, page.BitmapFormat);
        });
        Assert.Equal(1, backend.DisposeCount);
        Assert.Equal("A5", backend.Jobs[0].Paper);
    }

    // ------------------------------------------------------------------ 6. Manual duplex
    [Theory]
    [InlineData(new[] { 1, 2, 3 }, 1, true, "long-edge", true)]
    [InlineData(new[] { 1, 2, 3 }, 2, false, "long-edge", true)]
    [InlineData(new[] { 1, 2, 3, 4 }, 2, true, "short-edge", false)]
    [InlineData(new[] { 1, 2, 3, 4, 5 }, 2, false, "long-edge", false)]
    public void PlanManualDuplex_exactly_matches_ManualDuplexPlanner(
        int[] pages,
        int copies,
        bool collate,
        string duplexMode,
        bool secondRotate180)
    {
        using var printer = new RealStationPrinter("Queue-A");
        var options = new StationPrintOptions
        {
            FileName = "doc.pdf",
            Copies = copies,
            Collate = collate,
            ColorMode = "color",
            Duplex = "on",
            DuplexMode = duplexMode,
        };
        var prepared = Prep(pages);
        var actual = printer.PlanManualDuplex(prepared, options, secondRotate180);

        var expected = ExpectedManualPlan(pages, options, secondRotate180);
        Assert.Equal(expected.Sheets.Count, actual.Sheets.Count);
        Assert.Equal(expected.PassPages(1).ToArray(), actual.PassPages(1).ToArray());
        Assert.Equal(expected.PassPages(2).ToArray(), actual.PassPages(2).ToArray());
        Assert.Equal(expected.PassColorModes(1).ToArray(), actual.PassColorModes(1).ToArray());
        Assert.Equal(expected.PassColorModes(2).ToArray(), actual.PassColorModes(2).ToArray());
        Assert.Equal(expected.FirstPass.Select(s => s.SheetIndex).ToArray(), actual.FirstPass.Select(s => s.SheetIndex).ToArray());
        Assert.Equal(expected.SecondPass.Select(s => s.SheetIndex).ToArray(), actual.SecondPass.Select(s => s.SheetIndex).ToArray());
        Assert.Equal(expected.FirstPass.Select(s => s.Rotate).ToArray(), actual.FirstPass.Select(s => s.Rotate).ToArray());
        Assert.Equal(expected.SecondPass.Select(s => s.Rotate).ToArray(), actual.SecondPass.Select(s => s.Rotate).ToArray());
    }

    private static PrintPlan ExpectedManualPlan(
        int[] pages,
        StationPrintOptions options,
        bool secondRotate180,
        IEnumerable<int>? simplexPages = null)
    {
        var colorMode = ColorModes.Normalize(options.ColorMode);
        var secondRotate = ManualDuplexPlanner.RotateSecondFor(secondRotate180, options.DuplexMode);
        var filePlans = ManualDuplexPlanner.FilePlansForPages(
            options.FileName,
            pages,
            duplex: pages.Length > 1,
            simplexPages: simplexPages,
            secondRotate: secondRotate,
            colorMode: colorMode);
        return ManualDuplexPlanner.PlanPasses(
            filePlans,
            copies: options.Copies,
            first: ManualDuplexPlanner.FirstOdd,
            reverseSecond: true,
            secondRotate180: secondRotate180,
            collate: options.Collate);
    }

    [Fact]
    public void PlanManualDuplex_five_page_expected_order()
    {
        using var printer = new RealStationPrinter("Queue-A");
        var plan = printer.PlanManualDuplex(
            Prep(new[] { 1, 2, 3, 4, 5 }),
            new StationPrintOptions { FileName = "doc.pdf", Duplex = "on", Copies = 1, Collate = true, ColorMode = "grayscale" },
            secondRotate180: true);

        Assert.Equal(new int?[] { 1, 3, 5 }, plan.PassPages(1).ToArray());
        Assert.Equal(new int?[] { null, 4, 2 }, plan.PassPages(2).ToArray());
        Assert.All(plan.PassSlots(2), slot => Assert.True(slot.Rotate));
        Assert.All(plan.PassSlots(1), slot => Assert.False(slot.Rotate));
    }

    [Fact]
    public void PlanManualDuplex_single_page_is_simplex_plan()
    {
        using var printer = new RealStationPrinter("Queue-A");
        var plan = printer.PlanManualDuplex(
            Prep(new[] { 1 }),
            new StationPrintOptions { FileName = "one.pdf", Duplex = "on" });

        Assert.Single(plan.Sheets);
        Assert.Equal(new int?[] { 1 }, plan.PassPages(1).ToArray());
        Assert.Equal(new int?[] { null }, plan.PassPages(2).ToArray());
        Assert.All(plan.PassSlots(1), slot => Assert.False(slot.Rotate));
    }

    [Theory]
    [InlineData("long-edge", true, true)]
    [InlineData("long-edge", false, false)]
    [InlineData("short-edge", true, false)]
    [InlineData("short-edge", false, true)]
    public void PlanManualDuplex_second_rotation_follows_RotateSecondFor(
        string duplexMode,
        bool secondRotate180,
        bool expectedRotate)
    {
        using var printer = new RealStationPrinter("Queue-A");
        var plan = printer.PlanManualDuplex(
            Prep(new[] { 1, 2, 3, 4 }),
            new StationPrintOptions { FileName = "doc.pdf", Duplex = "on", DuplexMode = duplexMode },
            secondRotate180);

        Assert.Equal(expectedRotate, ManualDuplexPlanner.RotateSecondFor(secondRotate180, duplexMode));
        Assert.All(plan.PassSlots(2), slot => Assert.Equal(expectedRotate, slot.Rotate));
        Assert.All(plan.PassSlots(1), slot => Assert.False(slot.Rotate));
    }

    [Fact]
    public void PlanManualDuplex_applies_simplex_pages_through_planner()
    {
        var pages = new[] { 1, 2, 3, 4, 5 };
        using var printer = new RealStationPrinter("Queue-A");
        var options = new StationPrintOptions
        {
            FileName = "doc.pdf",
            Duplex = "on",
            Copies = 1,
            Collate = true,
            ColorMode = "grayscale",
            SimplexPages = "2,4",
        };
        var actual = printer.PlanManualDuplex(Prep(pages), options, secondRotate180: true);
        var expected = ExpectedManualPlan(pages, options, true, simplexPages: new[] { 2, 4 });

        Assert.Equal(expected.PassPages(1).ToArray(), actual.PassPages(1).ToArray());
        Assert.Equal(expected.PassPages(2).ToArray(), actual.PassPages(2).ToArray());
        Assert.Equal(expected.FirstPass.Select(s => s.SheetIndex).ToArray(), actual.FirstPass.Select(s => s.SheetIndex).ToArray());
        Assert.Equal(expected.SecondPass.Select(s => s.SheetIndex).ToArray(), actual.SecondPass.Select(s => s.SheetIndex).ToArray());
        Assert.Contains(actual.Sheets, sheet => sheet.SideA == 2 && sheet.SideB is null);
        Assert.Contains(actual.Sheets, sheet => sheet.SideA == 4 && sheet.SideB is null);
    }

    [Fact]
    public void PlanManualDuplex_ignores_simplex_pages_when_nup_applied()
    {
        var prepared = new StationPreparedPdf(
            PdfPath: "dummy.pdf",
            TotalPages: 2,
            SourcePageIndices: new[] { 1, 2 },
            EffectivePageIndices: new[] { 1, 2 },
            EffectivePageRange: string.Empty,
            PagesPerSheet: 2,
            NupApplied: true);
        using var printer = new RealStationPrinter("Queue-A");
        var options = new StationPrintOptions
        {
            FileName = "doc.pdf",
            Duplex = "on",
            SimplexPages = "1",
            Copies = 1,
            Collate = true,
        };
        var actual = printer.PlanManualDuplex(prepared, options, secondRotate180: true);
        var expected = ExpectedManualPlan(new[] { 1, 2 }, options, true, simplexPages: null);

        Assert.Equal(expected.PassPages(1).ToArray(), actual.PassPages(1).ToArray());
        Assert.Equal(expected.PassPages(2).ToArray(), actual.PassPages(2).ToArray());
        Assert.Equal(new int?[] { 1 }, actual.PassPages(1).ToArray());
        Assert.Equal(new int?[] { 2 }, actual.PassPages(2).ToArray());
    }

    [Fact]
    public void PrintPlanPass_pass1_and_pass2_match_plan_and_job_fields()
    {
        var prepared = Prep(new[] { 1, 2, 3, 4, 5 });
        var backend1 = new RecordingBackend();
        using var printer1 = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend1);
        var options = new StationPrintOptions
        {
            FileName = "doc.pdf",
            JobName = "JobX",
            ColorMode = "color",
            Duplex = "on",
            DuplexMode = "long-edge",
            Copies = 1,
            Collate = true,
        };
        var plan = printer1.PlanManualDuplex(prepared, options, secondRotate180: true);

        var firstResult = printer1.PrintPlanPass(prepared.PdfPath, plan, 1, true, options);
        Assert.True(firstResult.Ok, firstResult.Message);
        Assert.Equal("off", backend1.Jobs[0].Duplex);
        Assert.False(backend1.Jobs[0].SplitAllowed);
        Assert.Equal(1, backend1.Jobs[0].Copies);
        Assert.Contains("JobX [pass 1]", backend1.Jobs[0].JobName, StringComparison.Ordinal);
        Assert.Equal("Queue-A", backend1.Jobs[0].PrinterName);
        Assert.Equal("color", backend1.Jobs[0].ColorMode);
        Assert.Equal(plan.PassSlots(1).Select(s => s.Page).ToArray(), backend1.Sides.Select(s => s.PageNumber).ToArray());
        Assert.Equal(plan.PassSlots(1).Select(s => s.SheetIndex).ToArray(), backend1.Sides.Select(s => s.SheetIndex).ToArray());
        Assert.All(backend1.Sides, side =>
        {
            Assert.Equal(PrintRotation.None, side.Rotation);
            Assert.Equal("color", side.ColorMode);
            Assert.False(side.Monochrome);
            Assert.Equal(1, side.Pass);
        });
        Assert.Equal(1, backend1.DisposeCount);

        var backend2 = new RecordingBackend();
        using var printer2 = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend2);
        var secondResult = printer2.PrintPlanPass(prepared.PdfPath, plan, 2, true, options);
        Assert.True(secondResult.Ok, secondResult.Message);
        Assert.Contains("[pass 2]", backend2.Jobs[0].JobName, StringComparison.Ordinal);
        Assert.Equal("off", backend2.Jobs[0].Duplex);
        Assert.False(backend2.Jobs[0].SplitAllowed);
        Assert.Equal(plan.PassSlots(2).Select(s => s.Page).ToArray(), backend2.Sides.Select(s => s.PageNumber).ToArray());
        Assert.Equal(plan.PassSlots(2).Select(s => s.SheetIndex).ToArray(), backend2.Sides.Select(s => s.SheetIndex).ToArray());
        Assert.Equal(
            plan.PassSlots(2).Select(s => s.Rotate ? PrintRotation.Rotate180 : PrintRotation.None).ToArray(),
            backend2.Sides.Select(s => s.Rotation).ToArray());
        Assert.All(backend2.Sides, side => Assert.Equal(2, side.Pass));
        Assert.Contains(backend2.Sides, side => side.Rotation == PrintRotation.Rotate180);
    }

    [Fact]
    public void PrintPlanPass_uses_slot_color_and_bw_monochrome()
    {
        var backend = new RecordingBackend();
        using var printer = new RealStationPrinter("Queue-A", "A4", backendFactory: () => backend);
        var options = new StationPrintOptions
        {
            FileName = "doc.pdf",
            JobName = "JobX",
            ColorMode = "bw",
            Duplex = "on",
            Copies = 1,
        };
        var plan = printer.PlanManualDuplex(Prep(new[] { 1, 2 }), options, secondRotate180: true);
        var result = printer.PrintPlanPass("dummy.pdf", plan, 1, true, options);
        Assert.True(result.Ok, result.Message);
        Assert.Equal("bw", backend.Jobs[0].ColorMode);
        Assert.True(backend.Jobs[0].Monochrome);
        Assert.All(backend.Sides, side =>
        {
            Assert.Equal("bw", side.ColorMode);
            Assert.True(side.Monochrome);
        });
    }

    // ------------------------------------------------------------------ 7. CheckReady / constructor
    [Fact]
    public void Constructor_validates_printer_name_and_normalizes_paper()
    {
        Assert.Throws<ArgumentException>(() => new RealStationPrinter(""));
        Assert.Throws<ArgumentException>(() => new RealStationPrinter("   "));
        Assert.Throws<ArgumentException>(() => new RealStationPrinter(null!));

        using var printer = new RealStationPrinter(" Queue-A ", " a5 ");
        Assert.Equal("Queue-A", printer.PrinterName);
        Assert.Equal("A5", printer.Paper);
        using var defaultPaper = new RealStationPrinter("Queue-A");
        Assert.Equal("A4", defaultPaper.Paper);
    }

    [Fact]
    public void CheckReady_queue_check_false_fails_without_conversion_or_backend()
    {
        var converterCalls = 0;
        var backendCalls = 0;
        var queueCalls = 0;
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            backendFactory: () =>
            {
                backendCalls++;
                return new RecordingBackend();
            },
            converter: (source, output, options) =>
            {
                converterCalls++;
                return new DocumentConversionResult(true, null, output, "fake");
            },
            queueChecker: _ =>
            {
                queueCalls++;
                return false;
            });

        var result = printer.CheckReady();
        Assert.False(result.Ok);
        Assert.False(string.IsNullOrWhiteSpace(result.Detail));
        Assert.Equal(1, queueCalls);
        Assert.Equal(0, converterCalls);
        Assert.Equal(0, backendCalls);
    }

    [Fact]
    public void CheckReady_queue_true_ok_and_does_not_call_converter_or_backend()
    {
        var converterCalls = 0;
        var backendCalls = 0;
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            backendFactory: () =>
            {
                backendCalls++;
                return new RecordingBackend();
            },
            converter: (source, output, options) =>
            {
                converterCalls++;
                return new DocumentConversionResult(true, null, output, "fake");
            },
            queueChecker: _ => true);

        var result = printer.CheckReady();
        Assert.True(result.Ok, result.Detail);
        Assert.False(string.IsNullOrWhiteSpace(result.Detail));
        Assert.Equal(0, converterCalls);
        Assert.Equal(0, backendCalls);
    }

    [Fact]
    public void CheckReady_queue_checker_exception_returns_false()
    {
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            queueChecker: _ => throw new InvalidOperationException("queue boom"));
        var result = printer.CheckReady();
        Assert.False(result.Ok);
        Assert.Contains("queue boom", result.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0x00000400u, 0u, "WorkOffline")]
    [InlineData(0u, 0x00000080u, "Offline")]
    [InlineData(0u, 0x00000008u, "卡纸")]
    [InlineData(0u, 0x00000010u, "缺纸")]
    [InlineData(0u, 0x00400000u, "门未关")]
    [InlineData(0u, 0x00000001u, "已暂停")]
    [InlineData(0u, 0x00000040u, "纸张问题")]
    public void EvaluatePrinterState_hard_unavailable_flags_fail_with_readable_reason(
        uint attributes, uint status, string expectedReason)
    {
        var result = RealStationPrinter.EvaluatePrinterState(attributes, status);
        Assert.False(result.Ok);
        Assert.Contains(expectedReason, result.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void EvaluatePrinterState_ignores_benign_busy_and_toner_low_flags()
    {
        // Printing/Busy/IOActive/TonerLow 不是硬不可用态。
        var result = RealStationPrinter.EvaluatePrinterState(0u, 0x00000400u | 0x00000200u | 0x00000100u | 0x00020000u);
        Assert.True(result.Ok, result.Detail);
        Assert.Equal("打印机状态正常", result.Detail);
    }

    [Fact]
    public void CheckReady_readiness_probe_failure_returns_readable_reason_without_conversion_or_backend()
    {
        var converterCalls = 0;
        var backendCalls = 0;
        var probeCalls = 0;
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            backendFactory: () =>
            {
                backendCalls++;
                return new RecordingBackend();
            },
            converter: (source, output, options) =>
            {
                converterCalls++;
                return new DocumentConversionResult(true, null, output, "fake");
            },
            queueChecker: _ => true,
            readinessProbe: _ =>
            {
                probeCalls++;
                return RealStationPrinter.EvaluatePrinterState(0x400u, 0u);
            });

        var result = printer.CheckReady();
        Assert.False(result.Ok);
        Assert.Contains("WorkOffline", result.Detail, StringComparison.Ordinal);
        Assert.Contains("队列已设为脱机", result.Detail, StringComparison.Ordinal);
        Assert.Equal(1, probeCalls);
        Assert.Equal(0, converterCalls);
        Assert.Equal(0, backendCalls);
    }

    [Fact]
    public void CheckReady_readiness_probe_exception_returns_false()
    {
        using var printer = new RealStationPrinter(
            "Queue-A",
            "A4",
            queueChecker: _ => true,
            readinessProbe: _ => throw new InvalidOperationException("probe boom"));
        var result = printer.CheckReady();
        Assert.False(result.Ok);
        Assert.Contains("probe boom", result.Detail, StringComparison.Ordinal);
    }
}
