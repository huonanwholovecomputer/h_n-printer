using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Duplex;
using Hn.Core.Pages;
using Hn.Station;

namespace Hn.Station.Tests;

internal sealed class CaptureLog : IStationLog
{
    private readonly object _gate = new();
    private readonly List<(string Level, string Message)> _entries = new();

    public void Debug(string message) { lock (_gate) _entries.Add(("DEBUG", message)); }
    public void Info(string message) { lock (_gate) _entries.Add(("INFO", message)); }
    public void Warning(string message) { lock (_gate) _entries.Add(("WARNING", message)); }
    public void Error(string message) { lock (_gate) _entries.Add(("ERROR", message)); }

    public IReadOnlyList<(string Level, string Message)> Entries
    {
        get { lock (_gate) return _entries.ToList(); }
    }

    public bool Contains(string text)
    {
        lock (_gate) return _entries.Any(e => e.Message.Contains(text, StringComparison.Ordinal));
    }

    public bool HasLevel(string level, string text)
    {
        lock (_gate) return _entries.Any(e => e.Level == level && e.Message.Contains(text, StringComparison.Ordinal));
    }
}

internal sealed record DownloadCall(
    string Url, string DestinationPath, long MaxBytes, string? ExpectedSha256, string? ExpectedMd5);

internal sealed class FakeCloud : IStationCloud
{
    private readonly object _gate = new();
    private readonly Queue<CloudPullResult> _pullResults = new();
    private readonly Queue<Exception?> _pullFailures = new();
    private readonly Queue<JsonObject> _commands = new();
    private readonly List<StationMessage> _events = new();
    private readonly List<string> _timeline = new();
    private readonly List<(bool Force, int Limit)> _flushes = new();
    private readonly List<(string CmdId, bool Ok, string Message)> _acks = new();
    private readonly List<DownloadCall> _downloads = new();
    private readonly List<(string Type, string BatchId, JsonObject Data)> _sendNowAttempts = new();
    private int _pullCalls;
    private int _commandPollCalls;
    private int _closed;

    public FakeCloud(StationConfig config, StationLedger ledger)
    {
        Config = config;
        Ledger = ledger;
    }

    public StationConfig Config { get; }
    public StationLedger Ledger { get; }

    public Func<bool, int, FlushResult>? OnFlush { get; set; }
    public CloudReportOutcome ReportResult { get; set; } = new(true, false);
    public Exception? ReportException { get; set; }
    public Exception? PollCommandsException { get; set; }
    public Exception? AckException { get; set; }
    public bool AckResult { get; set; } = true;
    public Exception? SendNowException { get; set; }
    public Exception? DownloadException { get; set; }
    public byte[] DownloadBytes { get; set; } = Encoding.UTF8.GetBytes("FAKE-DOC");
    public bool DownloadCreatesFile { get; set; } = true;

    public void EnqueuePull(params JsonObject[] orders)
        => EnqueuePullResult(new CloudPullResult(orders.ToList(), true));

    public void EnqueuePullResult(CloudPullResult result)
    {
        lock (_gate) _pullResults.Enqueue(result);
    }

    public void EnqueuePullFailure(Exception? exception)
    {
        lock (_gate) _pullFailures.Enqueue(exception);
    }

    public void EnqueueCommand(JsonObject command)
    {
        lock (_gate) _commands.Enqueue((JsonObject)command.DeepClone());
    }

    public int PullCalls { get { lock (_gate) return _pullCalls; } }
    public int CommandPollCalls { get { lock (_gate) return _commandPollCalls; } }
    public int FlushCount { get { lock (_gate) return _flushes.Count; } }
    public int SendNowCalls { get { lock (_gate) return _sendNowAttempts.Count; } }
    public bool Closed => Volatile.Read(ref _closed) != 0;

    public List<(bool Force, int Limit)> Flushes { get { lock (_gate) return _flushes.ToList(); } }
    public List<(string CmdId, bool Ok, string Message)> Acks { get { lock (_gate) return _acks.ToList(); } }
    public List<DownloadCall> Downloads { get { lock (_gate) return _downloads.ToList(); } }
    public List<StationMessage> Events { get { lock (_gate) return _events.ToList(); } }
    public List<string> Timeline { get { lock (_gate) return _timeline.ToList(); } }
    public List<(string Type, string BatchId, JsonObject Data)> SendNowAttempts
    {
        get { lock (_gate) return _sendNowAttempts.ToList(); }
    }

    public List<StationMessage> EventsOf(string type)
    {
        lock (_gate) return _events.Where(e => e.Type == type).ToList();
    }

    public Task<CloudPullResult> PullAsync(int? limit = null, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _pullCalls++;
            _timeline.Add("pull");
            if (_pullFailures.Count > 0)
            {
                var failure = _pullFailures.Dequeue();
                if (failure is not null)
                {
                    throw failure;
                }
            }
            var result = _pullResults.Count > 0
                ? _pullResults.Dequeue()
                : new CloudPullResult(Array.Empty<JsonObject>(), true);
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<JsonObject>> PollCommandsAsync(int limit = 20, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _commandPollCalls++;
            _timeline.Add("commands");
            if (PollCommandsException is not null)
            {
                throw PollCommandsException;
            }
            var list = new List<JsonObject>();
            while (list.Count < limit && _commands.Count > 0)
            {
                list.Add((JsonObject)_commands.Dequeue().DeepClone());
            }
            return Task.FromResult<IReadOnlyList<JsonObject>>(list);
        }
    }

    public Task<bool> AckCommandAsync(string cmdId, bool ok, string message = "", CancellationToken ct = default)
    {
        lock (_gate)
        {
            _acks.Add((cmdId, ok, message));
            _timeline.Add($"ack:{cmdId}:{(ok ? "true" : "false")}:{message}");
            if (AckException is not null)
            {
                throw AckException;
            }
            return Task.FromResult(AckResult);
        }
    }

    public Task<CloudReportOutcome> ReportAsync(StationMessage message, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _timeline.Add("report:" + message.Type);
            if (ReportException is not null)
            {
                throw ReportException;
            }
            _events.Add(message);
            return Task.FromResult(ReportResult);
        }
    }

    public Task SendNowAsync(StationMessage message, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _sendNowAttempts.Add((message.Type, message.BatchId, (JsonObject)message.Data.DeepClone()));
            if (SendNowException is not null)
            {
                throw SendNowException;
            }
            _events.Add(message);
            _timeline.Add("sendnow:" + message.Type);
            return Task.CompletedTask;
        }
    }

    public Task<FlushResult> FlushOutboxAsync(bool force = false, int limit = 100, CancellationToken ct = default)
    {
        lock (_gate)
        {
            _flushes.Add((force, limit));
            _timeline.Add("flush:" + (force ? "force" : "soft"));
            if (OnFlush is not null)
            {
                return Task.FromResult(OnFlush(force, limit));
            }
        }

        // 默认行为：把 pending outbox 按 seq 直接投递并标记 sent（等价于 CloudLink 的成功路径）。
        var entries = Ledger.PendingOutbox(limit);
        var sent = 0;
        foreach (var entry in entries)
        {
            var message = StationProtocolCodec.DecodeMessage(entry.Payload);
            lock (_gate)
            {
                _events.Add(message);
                _timeline.Add("flush-event:" + message.Type);
            }
            Ledger.MarkOutboxSent(entry.EventId);
            sent++;
        }
        return Task.FromResult(new FlushResult(sent, 0, Ledger.OutboxPendingCount()));
    }

    public Task<CloudDownloadInfo> DownloadToFileAsync(
        string url,
        string destinationPath,
        long maxBytes = 100 * 1024 * 1024,
        string? expectedSha256 = null,
        string? expectedMd5 = null,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            _downloads.Add(new DownloadCall(url, destinationPath, maxBytes, expectedSha256, expectedMd5));
            _timeline.Add("download");
            if (DownloadException is not null)
            {
                throw DownloadException;
            }
        }
        if (DownloadCreatesFile)
        {
            var dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllBytes(destinationPath, DownloadBytes);
        }
        return Task.FromResult(new CloudDownloadInfo(
            destinationPath, DownloadBytes.Length, "", expectedMd5 ?? ""));
    }

    public void Close() => Interlocked.Exchange(ref _closed, 1);

    public void Dispose() => Close();
}

internal sealed record PrepareCall(
    string SourcePath, string OutputPdfPath, string SourceMd5, StationPrintOptions Options);

internal sealed record PlanCall(
    StationPreparedPdf Prepared, StationPrintOptions Options, bool SecondRotate180);

internal sealed record PrintPdfCall(
    string PdfPath, StationPreparedPdf Prepared, StationPrintOptions Options);

internal sealed record PrintPassCall(
    string PdfPath, PrintPlan Plan, int Which, bool SecondRotate180, StationPrintOptions Options);

internal sealed class FakePrinter : IStationPrinter
{
    private readonly object _gate = new();
    private readonly List<PrepareCall> _prepareCalls = new();
    private readonly List<PlanCall> _planCalls = new();
    private readonly List<PrintPdfCall> _printPdfCalls = new();
    private readonly List<PrintPassCall> _printPassCalls = new();
    private int _disposeCount;

    public FakePrinter(string printerName = "FAKE-PRINTER", string paper = "A4")
    {
        PrinterName = printerName;
        Paper = paper;
    }

    public string PrinterName { get; }
    public string Paper { get; }

    public int TotalPages { get; set; } = 3;
    public IReadOnlyList<int>? EffectivePages { get; set; }
    public IReadOnlyList<int>? SourcePages { get; set; }
    public bool NupApplied { get; set; }
    public int PreparedPagesPerSheet { get; set; } = 1;

    public Exception? PrepareException { get; set; }
    public Exception? PlanException { get; set; }
    public Exception? PrintPdfException { get; set; }
    public Exception? PrintPlanPassException { get; set; }
    public StationPrintResult PrintPdfResult { get; set; } = new(true, "ok");
    public Func<int, StationPrintResult>? PrintPlanPassResult { get; set; }
    public Action? PrintPdfCallback { get; set; }
    public Action<int>? PrintPlanPassCallback { get; set; }
    public Action<string, string, string, StationPrintOptions>? PrepareCallback { get; set; }

    public List<PrepareCall> PrepareCalls { get { lock (_gate) return _prepareCalls.ToList(); } }
    public List<PlanCall> PlanCalls { get { lock (_gate) return _planCalls.ToList(); } }
    public List<PrintPdfCall> PrintPdfCalls { get { lock (_gate) return _printPdfCalls.ToList(); } }
    public List<PrintPassCall> PrintPassCalls { get { lock (_gate) return _printPassCalls.ToList(); } }
    public int DisposeCount => Volatile.Read(ref _disposeCount);

    public StationCheckResult CheckReady() => new(true, "ok");

    public StationPreparedPdf PreparePdf(
        string sourcePath,
        string outputPdfPath,
        string sourceMd5,
        StationPrintOptions options,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            _prepareCalls.Add(new PrepareCall(sourcePath, outputPdfPath, sourceMd5, options));
        }
        PrepareCallback?.Invoke(sourcePath, outputPdfPath, sourceMd5, options);
        if (PrepareException is not null)
        {
            throw PrepareException;
        }
        var effective = EffectivePages ?? Enumerable.Range(1, Math.Max(0, TotalPages)).ToArray();
        var source = SourcePages ?? effective;
        return new StationPreparedPdf(
            outputPdfPath,
            TotalPages,
            source,
            effective,
            options.PageRange ?? "",
            PreparedPagesPerSheet,
            NupApplied);
    }

    public PrintPlan PlanManualDuplex(
        StationPreparedPdf prepared,
        StationPrintOptions options,
        bool secondRotate180 = true)
    {
        lock (_gate)
        {
            _planCalls.Add(new PlanCall(prepared, options, secondRotate180));
        }
        if (PlanException is not null)
        {
            throw PlanException;
        }
        var pages = prepared.EffectivePageIndices?.ToList() ?? new List<int>();
        IReadOnlySet<int>? simplex = null;
        if (!prepared.NupApplied && !string.IsNullOrWhiteSpace(options.SimplexPages) && pages.Count > 0)
        {
            simplex = PageRange.SimplexPageSet(options.PageRange, prepared.TotalPages, options.SimplexPages);
        }
        var filePlans = ManualDuplexPlanner.FilePlansForPages(
            options.FileName,
            pages,
            duplex: pages.Count > 1,
            simplexPages: simplex,
            secondRotate: ManualDuplexPlanner.RotateSecondFor(secondRotate180, options.DuplexMode),
            colorMode: options.ColorMode);
        return ManualDuplexPlanner.PlanPasses(
            filePlans,
            copies: Math.Max(1, options.Copies),
            secondRotate180: secondRotate180,
            collate: options.Collate);
    }

    public StationPrintResult PrintPdf(
        string pdfPath,
        StationPreparedPdf prepared,
        StationPrintOptions options,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            _printPdfCalls.Add(new PrintPdfCall(pdfPath, prepared, options));
        }
        PrintPdfCallback?.Invoke();
        if (PrintPdfException is not null)
        {
            throw PrintPdfException;
        }
        return PrintPdfResult;
    }

    public StationPrintResult PrintPlanPass(
        string pdfPath,
        PrintPlan plan,
        int which,
        bool secondRotate180,
        StationPrintOptions options,
        CancellationToken ct = default)
    {
        lock (_gate)
        {
            _printPassCalls.Add(new PrintPassCall(pdfPath, plan, which, secondRotate180, options));
        }
        PrintPlanPassCallback?.Invoke(which);
        if (PrintPlanPassException is not null)
        {
            throw PrintPlanPassException;
        }
        return PrintPlanPassResult?.Invoke(which) ?? new StationPrintResult(true, $"pass{which} ok");
    }

    public void Dispose() => Interlocked.Increment(ref _disposeCount);
}

internal sealed class RunnerHarness : IDisposable
{
    public TempDir Temp { get; }
    public string DataDir { get; }
    public StationConfig Config { get; }
    public StationLedger Ledger { get; }
    public FakeCloud Cloud { get; }
    public FakePrinter Printer { get; }
    public CaptureLog Log { get; }
    public StationRunner Runner { get; }

    public RunnerHarness(
        bool dryRun = true,
        string duplexMode = "none",
        bool autoStart = true,
        bool secondRotate180 = true,
        double keepaliveInterval = 45.0,
        double pollInterval = 5.0,
        Func<StationLedger, string, StationConfig, int, string>? renderer = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        TimeProvider? clock = null,
        Action<StationConfig>? configure = null,
        string? configPath = null)
    {
        Temp = new TempDir();
        DataDir = Path.Combine(Temp.Path, "data");
        Config = new StationConfig
        {
            StationId = "STATION-TEST-1",
            Token = "TEST-TOKEN",
            ApiUrl = "http://127.0.0.1:5000",
            DryRun = dryRun,
            DataDir = DataDir,
            PrinterName = "FAKE-PRINTER",
            Paper = "A4",
            DuplexMode = duplexMode,
            AutoStart = autoStart,
            SecondRotate180 = secondRotate180,
            PollIntervalSeconds = pollInterval,
        };
        configure?.Invoke(Config);
        if (!string.IsNullOrEmpty(configPath))
        {
            Config.Save(configPath);
        }
        Config.EnsureDirs();
        Ledger = new StationLedger(Config.LedgerPath, Config.StationId);
        Cloud = new FakeCloud(Config, Ledger);
        Printer = new FakePrinter();
        Log = new CaptureLog();
        Runner = new StationRunner(
            Config,
            Ledger,
            Cloud,
            printer: Printer,
            renderer: renderer,
            clock: clock,
            log: Log,
            keepaliveInterval: keepaliveInterval,
            delay: delay);
    }

    public void Dispose()
    {
        try { Runner.Dispose(); } catch { }
        try { Cloud.Close(); } catch { }
        try { Ledger.Dispose(); } catch { }
        Temp.Dispose();
    }
}

internal sealed class MutableTimeProvider : TimeProvider
{
    private DateTimeOffset _now;
    private long _timestampTicks;

    public MutableTimeProvider(DateTimeOffset? start = null)
    {
        _now = start ?? new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.FromHours(8));
        _timestampTicks = 1000L * TimestampFrequency;
    }

    public override long TimestampFrequency => 10_000_000;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow() => _now;

    public override long GetTimestamp() => _timestampTicks;

    public void Advance(TimeSpan span)
    {
        _now = _now + span;
        _timestampTicks += (long)(span.TotalSeconds * TimestampFrequency);
    }
}

internal static class RunnerTestData
{
    public static JsonObject Order(
        string taskId = "101",
        string orderId = "2001",
        string fileName = "TEST-doc.pdf",
        int pages = 1,
        int copies = 1,
        string duplex = "off",
        string? md5 = null)
    {
        var order = new JsonObject
        {
            ["task_id"] = taskId,
            ["order_id"] = orderId,
            ["page_count"] = pages,
            ["copies"] = copies,
            ["duplex"] = duplex,
            ["file_name"] = fileName,
            ["download_url"] = "http://127.0.0.1:5000/dl/" + taskId,
        };
        if (md5 is not null)
        {
            order["source_md5"] = md5;
        }
        return order;
    }

    public static string Md5Hex(string content)
        => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    public static string BatchIdOf(JsonObject order, string stationId = "STATION-TEST-1")
        => IncomingTask.FromOrder(order, stationId).BatchId;

    public static JsonObject Json(string text) => (JsonObject)JsonNode.Parse(text)!;

    public static JsonObject Cmd(
        string command,
        string cmdId = "cmd-1",
        object? taskId = null,
        object? orderId = null,
        string? batchId = null,
        JsonObject? payload = null,
        object? ttl = null)
    {
        var obj = new JsonObject
        {
            ["cmd_id"] = cmdId,
            ["command"] = command,
        };
        if (taskId is not null) obj["task_id"] = JsonSerializer.SerializeToNode(taskId);
        if (orderId is not null) obj["order_id"] = JsonSerializer.SerializeToNode(orderId);
        if (batchId is not null) obj["batch_id"] = batchId;
        if (payload is not null) obj["payload"] = payload.DeepClone();
        if (ttl is not null) obj["ttl_seconds"] = JsonSerializer.SerializeToNode(ttl);
        return obj;
    }
}
