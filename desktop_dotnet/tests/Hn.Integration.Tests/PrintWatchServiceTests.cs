using System.IO;
using Hn.PrintWatch;

namespace Hn.Integration.Tests;

public class PrintWatchServiceTests
{
    private sealed class FakeReader : ISpoolerReader
    {
        public List<string> Printers { get; } = new();
        public Dictionary<string, List<SpoolerJobInfo>> Jobs { get; } = new();
        public Exception? ListPrintersError { get; set; }
        public Exception? ListJobsError { get; set; }
        public int ListCalls { get; private set; }
        public int JobCalls { get; private set; }

        public IReadOnlyList<string> ListPrinters()
        {
            ListCalls++;
            if (ListPrintersError is not null) throw ListPrintersError;
            return Printers;
        }

        public IReadOnlyList<SpoolerJobInfo> ListJobs(string printer)
        {
            JobCalls++;
            if (ListJobsError is not null) throw ListJobsError;
            return Jobs.TryGetValue(printer, out var jobs) ? jobs : Array.Empty<SpoolerJobInfo>();
        }
    }

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-watch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static SpoolerJobInfo Job(int id, string document = "TEST-external.pdf", int totalPages = 4, int pagesPrinted = 0, uint status = 0, int duplex = 2, int color = 1, int copies = 1, long submitted = 0, long size = 1000) => new()
    {
        Printer = "TEST-Queue",
        JobId = id,
        Document = document,
        User = "TEST-User",
        TotalPages = totalPages,
        PagesPrinted = pagesPrinted,
        Status = status,
        DevModeDuplex = duplex,
        DevModeColor = color,
        DevModeCopies = copies,
        SubmittedUnix = submitted,
        SizeBytes = size,
    };

    [Fact]
    public void Scan_filters_self_spooling_virtual_stale_and_dedupes_by_identity_then_ingests_confirmed()
    {
        var dir = TempDir();
        try
        {
            var store = new ExternalPrintStore(Path.Combine(dir, "external_prints.json"));
            var reader = new FakeReader();
            reader.Printers.AddRange(new[] { "TEST-Queue", "Microsoft Print to PDF" });
            var now = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.FromHours(8));
            var epoch = now.ToUnixTimeSeconds();
            reader.Jobs["TEST-Queue"] = new()
            {
                Job(1, "HN|TEST-self.pdf", 2, submitted: epoch),
                Job(2, "TEST-a.pdf", 4, duplex: 2, color: 1, submitted: epoch - 10),
                Job(3, "TEST-spooling.pdf", 5, status: 0x0008, submitted: epoch - 9),
                Job(4, "TEST-stale.pdf", 3, submitted: epoch - 49 * 3600),
                Job(5, "TEST-unknown-pages.pdf", 0, 0, duplex: 0, submitted: epoch - 8),
                Job(0, "TEST-no-id.pdf", 2, submitted: epoch),
            };
            reader.Jobs["Microsoft Print to PDF"] = new() { Job(9, "TEST-pdf.pdf", 2, submitted: epoch) };
            var logs = new List<string>();
            using var service = new PrintWatchService(store, reader, new PrintWatchOptions { Clock = () => now }, logs.Add);

            var first = service.ScanOnce();
            Assert.Equal(2, first);
            var items = store.Load(force: true);
            Assert.Equal(2, items.Count);
            var a = Assert.Single(items, item => item.Document == "TEST-a.pdf");
            Assert.Equal(4, a.Pages);
            Assert.Equal("auto", a.PagesSource);
            Assert.Equal("on", a.Duplex);
            Assert.Equal("confirmed", a.Status);
            Assert.Equal(1, a.Color);
            Assert.Equal(epoch - 10, a.Submitted);
            Assert.Equal(now.ToString("yyyy-MM-ddTHH:mm:ss"), a.DetectedAt);
            Assert.Equal(1, a.Copies);
            var unknown = Assert.Single(items, item => item.Document == "TEST-unknown-pages.pdf");
            Assert.Equal(0, unknown.Pages);
            Assert.Equal("unknown", unknown.PagesSource);
            Assert.Equal("new", unknown.Status);
            Assert.Equal("", unknown.Duplex);
            Assert.Contains(logs, line => line.Contains("虚拟打印机", StringComparison.Ordinal) && line.Contains("Microsoft Print to PDF", StringComparison.Ordinal));

            // 第二轮：同一身份已记账 → 不重复；自作业/虚拟/旧陈/仍 spooling 也不记账；虚拟日志只一次
            var second = service.ScanOnce();
            Assert.Equal(0, second);
            Assert.Equal(2, store.Count);
            Assert.Equal(1, logs.Count(line => line.Contains("跳过虚拟打印机", StringComparison.Ordinal)));

            // spooler 重启后同 JobId 新 Submitted → 新身份允许入账；单页请求双面 → 硬闸门 off
            var restarted = epoch + 200;
            now = now.AddSeconds(300);
            reader.Jobs["TEST-Queue"] = new() { Job(2, "TEST-a-restarted.pdf", 1, duplex: 2, submitted: restarted) };
            Assert.Equal(1, service.ScanOnce());
            var newOne = Assert.Single(store.Load(force: true), item => item.Submitted == restarted);
            Assert.Equal(2, newOne.JobId);
            Assert.Equal("off", newOne.Duplex);
            Assert.Equal("confirmed", newOne.Status);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public void Pages_fall_back_total_to_printed_to_unknown_and_never_guess_one()
    {
        var dir = TempDir();
        try
        {
            var store = new ExternalPrintStore(Path.Combine(dir, "external_prints.json"));
            var reader = new FakeReader { Printers = { "TEST-Queue" } };
            var now = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
            var epoch = now.ToUnixTimeSeconds();
            reader.Jobs["TEST-Queue"] = new()
            {
                Job(11, "TEST-total.pdf", totalPages: 5, pagesPrinted: 2, submitted: epoch),
                Job(12, "TEST-printed.pdf", totalPages: 0, pagesPrinted: 7, duplex: 1, submitted: epoch + 1),
                Job(13, "TEST-blank.pdf", totalPages: 0, pagesPrinted: 0, duplex: 0, submitted: epoch + 2),
            };
            using var service = new PrintWatchService(store, reader, new PrintWatchOptions { Clock = () => now });
            Assert.Equal(3, service.ScanOnce());
            var items = store.Load(force: true);
            Assert.Equal((5, "auto", "confirmed"), (items.Single(i => i.JobId == 11).Pages, items.Single(i => i.JobId == 11).PagesSource, items.Single(i => i.JobId == 11).Status));
            Assert.Equal((7, "auto", "confirmed", "off"), (items.Single(i => i.JobId == 12).Pages, items.Single(i => i.JobId == 12).PagesSource, items.Single(i => i.JobId == 12).Status, items.Single(i => i.JobId == 12).Duplex));
            var unknown = items.Single(i => i.JobId == 13);
            Assert.Equal(0, unknown.Pages);
            Assert.Equal("unknown", unknown.PagesSource);
            Assert.Equal("new", unknown.Status);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public void Rpc_failure_uses_exponential_backoff_skips_reads_during_backoff_and_recovers_with_audit_log()
    {
        var dir = TempDir();
        try
        {
            var store = new ExternalPrintStore(Path.Combine(dir, "external_prints.json"));
            var reader = new FakeReader { Printers = { "TEST-Queue" } };
            var now = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
            reader.Jobs["TEST-Queue"] = new() { Job(21, "TEST-after-rpc.pdf", 2, submitted: now.ToUnixTimeSeconds()) };
            reader.ListPrintersError = new SpoolerRpcException("RPC 不可用", 1722);
            var mono = 0.0;
            var logs = new List<string>();
            using var service = new PrintWatchService(store, reader, new PrintWatchOptions
            {
                Clock = () => now,
                MonotonicSeconds = () => mono,
                InitialBackoffSeconds = 2,
                MaxBackoffSeconds = 6,
                EscalateAfterSeconds = 300,
            }, logs.Add);

            Assert.Equal(0, service.ScanOnce());
            Assert.Equal(1, service.Status.ConsecutiveRpcFailures);
            Assert.Equal(2.0, service.Status.BackoffSecondsRemaining, 3);
            Assert.Equal(1, reader.ListCalls);
            mono = 1.9;
            Assert.Equal(0, service.ScanOnce());
            Assert.Equal(1, reader.ListCalls); // 退避中不碰 spooler
            mono = 2.0;
            Assert.Equal(0, service.ScanOnce());
            Assert.Equal(2, reader.ListCalls);
            Assert.Equal(2, service.Status.ConsecutiveRpcFailures);
            Assert.Equal(4.0, service.Status.BackoffSecondsRemaining, 3);
            mono = 5.5;
            Assert.Equal(0, service.ScanOnce());
            Assert.Equal(2, reader.ListCalls);
            mono = 6.0;
            Assert.Equal(0, service.ScanOnce());
            Assert.Equal(3, service.Status.ConsecutiveRpcFailures);
            Assert.Equal(6.0, service.Status.BackoffSecondsRemaining, 3); // 2×2^(3-1)=8 → 封顶 6
            reader.ListPrintersError = null;
            mono = 12.0;
            Assert.Equal(1, service.ScanOnce());
            Assert.Equal(0, service.Status.ConsecutiveRpcFailures);
            Assert.False(service.Status.Escalated);
            Assert.Equal(12.0, service.Status.LastOutageSeconds, 3);
            Assert.Contains(logs, line => line.Contains("已恢复", StringComparison.Ordinal));
            Assert.Single(store.Load(force: true));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public void Persistent_rpc_outage_escalates_once_after_threshold()
    {
        var dir = TempDir();
        try
        {
            var store = new ExternalPrintStore(Path.Combine(dir, "external_prints.json"));
            var reader = new FakeReader { ListPrintersError = new SpoolerRpcException("RPC 不可用", 1722) };
            var mono = 0.0;
            var logs = new List<string>();
            using var service = new PrintWatchService(store, reader, new PrintWatchOptions
            {
                MonotonicSeconds = () => mono,
                InitialBackoffSeconds = 1,
                MaxBackoffSeconds = 10,
                EscalateAfterSeconds = 300,
            }, logs.Add);
            Assert.Equal(0, service.ScanOnce()); // t=0 failure, backoff until 1
            mono = 301;
            Assert.Equal(0, service.ScanOnce()); // second failure -> elapsed 301 > 300 -> escalate once
            Assert.Equal(2, service.Status.ConsecutiveRpcFailures);
            Assert.True(service.Status.Escalated);
            Assert.Equal(1, logs.Count(line => line.Contains("不可用已超过", StringComparison.Ordinal)));
            mono = 400;
            Assert.Equal(0, service.ScanOnce());
            Assert.Equal(1, logs.Count(line => line.Contains("不可用已超过", StringComparison.Ordinal)));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task Background_start_polls_and_stop_is_graceful()
    {
        var dir = TempDir();
        try
        {
            var store = new ExternalPrintStore(Path.Combine(dir, "external_prints.json"));
            var now = new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);
            var reader = new FakeReader { Printers = { "TEST-Queue" } };
            reader.Jobs["TEST-Queue"] = new() { Job(31, "TEST-poll.pdf", 2, submitted: now.ToUnixTimeSeconds()) };
            var service = new PrintWatchService(store, reader, new PrintWatchOptions { PollInterval = TimeSpan.FromMilliseconds(20), Clock = () => now });
            Assert.True(service.Start());
            Assert.True(service.Start()); // 幂等
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (store.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
            Assert.Equal(1, store.Count);
            Assert.True(service.IsRunning);
            Assert.True(await service.StopAsync(TimeSpan.FromSeconds(3)));
            Assert.False(service.IsRunning);
            var callsAfterStop = reader.ListCalls;
            await Task.Delay(80);
            Assert.Equal(callsAfterStop, reader.ListCalls);
            await service.DisposeAsync();
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }
}
