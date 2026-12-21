using Hn.PrintWatch;

namespace Hn.Integration.Tests;

public class ExternalPrintIngestTests
{
    private static string TempLedger()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-ingest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "external_prints.json");
    }

    private static ExternalPrintJob Job(int jobId = 1, long submitted = 100, string detected = "2026-12-21 10:00:00", int pages = 4, string duplex = "on", string printer = "TEST-Printer") => new()
    {
        Printer = printer, JobId = jobId, Document = "TEST-文档.docx", User = "TEST-User", Pages = pages,
        PagesSource = ExternalPrintConstants.SourceAuto, Duplex = duplex, Color = ExternalPrintConstants.ColorMono,
        Copies = 1, SizeBytes = 1234, DetectedAt = detected, Submitted = submitted,
    };

    [Fact]
    public void Ingest_with_known_pages_and_duplex_auto_confirms_and_persists()
    {
        var path = TempLedger();
        try
        {
            var store = new ExternalPrintStore(path);
            var result = ExternalPrintIngest.Ingest(store, Job());
            Assert.True(result.Added);
            Assert.NotNull(result.Record);
            Assert.Equal("confirmed", result.Record!.Status);
            Assert.Equal("on", result.Record.Duplex);
            Assert.Equal("TEST-文档.docx", result.Record.Document);
            Assert.Single(store.Load());
            Assert.Equal("confirmed", new ExternalPrintStore(path).Load()[0].Status);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Ingest_with_missing_pages_or_unknown_duplex_stays_new_and_single_page_on_normalizes_off()
    {
        var path = TempLedger();
        try
        {
            var store = new ExternalPrintStore(path);
            var unknownPages = ExternalPrintIngest.Ingest(store, Job(jobId: 1) with { Pages = 0 });
            Assert.True(unknownPages.Added);
            Assert.Equal("new", unknownPages.Record!.Status);
            var unknownDuplex = ExternalPrintIngest.Ingest(store, Job(jobId: 2, submitted: 101) with { Duplex = "" });
            Assert.True(unknownDuplex.Added);
            Assert.Equal("new", unknownDuplex.Record!.Status);
            var single = ExternalPrintIngest.Ingest(store, Job(jobId: 3, submitted: 102, pages: 1, duplex: "on"));
            Assert.True(single.Added);
            Assert.Equal("off", single.Record!.Duplex);
            Assert.Equal("confirmed", single.Record.Status);
            Assert.Equal(3, store.Count);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Ingest_rejects_blank_printer_and_negative_job_id_and_normalizes_copies()
    {
        var path = TempLedger();
        try
        {
            var store = new ExternalPrintStore(path);
            var noPrinter = ExternalPrintIngest.Ingest(store, Job(printer: "   "));
            Assert.Equal(ExternalPrintIngestOutcome.Rejected, noPrinter.Outcome);
            Assert.False(noPrinter.Added);
            Assert.Null(noPrinter.Record);
            var negative = ExternalPrintIngest.Ingest(store, Job(jobId: -1));
            Assert.Equal(ExternalPrintIngestOutcome.Rejected, negative.Outcome);
            Assert.Empty(store.Load());

            var copies = ExternalPrintIngest.Ingest(store, Job() with { Copies = 0, Pages = -5, Duplex = "weird", Color = 99 });
            Assert.True(copies.Added);
            Assert.Equal(1, copies.Record!.Copies);
            Assert.Equal(0, copies.Record.Pages);
            Assert.Equal("", copies.Record.Duplex); // 页数未知(0) 不猜单面；与 Python normalize_duplex 对齐
            Assert.Equal(ExternalPrintConstants.ColorUnknown, copies.Record.Color);
            Assert.Equal("new", copies.Record.Status);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Duplicate_key_is_distinguished_from_duplicate_identity_and_ledger_is_unchanged()
    {
        var path = TempLedger();
        try
        {
            var store = new ExternalPrintStore(path);
            Assert.True(ExternalPrintIngest.Ingest(store, Job()).Added);
            var sameKey = ExternalPrintIngest.Ingest(store, Job() with { Pages = 99, Document = "TEST-changed" });
            Assert.Equal(ExternalPrintIngestOutcome.DuplicateKey, sameKey.Outcome);
            Assert.Equal(4, store.Load()[0].Pages);
            Assert.Equal("TEST-文档.docx", store.Load()[0].Document);

            var sameIdentityNewEvent = ExternalPrintIngest.Ingest(store, Job(detected: "2026-12-21 10:05:00") with { Pages = 99 });
            Assert.Equal(ExternalPrintIngestOutcome.DuplicateIdentity, sameIdentityNewEvent.Outcome);
            Assert.Single(store.Load());
            Assert.Equal(4, store.Load()[0].Pages);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Same_job_id_with_new_submitted_after_spooler_restart_is_added_and_simplex_pages_preserved()
    {
        var path = TempLedger();
        try
        {
            var store = new ExternalPrintStore(path);
            Assert.True(ExternalPrintIngest.Ingest(store, Job(jobId: 12, submitted: 0, detected: "2026-12-20 08:00:00")).Added);
            var restarted = ExternalPrintIngest.Ingest(store, Job(jobId: 12, submitted: 1000, detected: "2026-12-21 09:00:00") with { SimplexPages = "1", Pages = 5 });
            Assert.True(restarted.Added);
            Assert.Equal("1", restarted.Record!.SimplexPages);
            Assert.Equal(2, store.Count);
            Assert.True(store.Has("TEST-Printer", 12, 0));
            Assert.True(store.Has("TEST-Printer", 12, 1000));
            Assert.Equal(ExternalPrintIngestOutcome.DuplicateIdentity, ExternalPrintIngest.Ingest(store, Job(jobId: 12, submitted: 1000, detected: "2026-12-21 09:30:00")).Outcome);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: true); } catch (IOException) { }
        }
    }
}
