using System.Globalization;

namespace Hn.PrintWatch;

public sealed record PrintWatchOptions
{
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);
    public int MaxJobsPerPrinter { get; init; } = 99;
    public double InitialBackoffSeconds { get; init; } = 2.0;
    public double MaxBackoffSeconds { get; init; } = 120.0;
    public double EscalateAfterSeconds { get; init; } = 300.0;
    public double StaleAfterSeconds { get; init; } = 48 * 3600;
    public string SelfTag { get; init; } = "HN|";
    public Func<string, bool> VirtualCheck { get; init; } = IsVirtualPrinterName;
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.Now;
    public Func<double> MonotonicSeconds { get; init; } = () => Environment.TickCount64 / 1000.0;

    /// <summary>对齐 pdf_printer._looks_virtual 队列名/驱动名关键字（同口径；无驱动信息时只按队列名）。</summary>
    public static bool IsVirtualPrinterName(string? name)
    {
        var text = (name ?? "").Trim().ToLowerInvariant();
        if (text.Length == 0) return false;
        string[] marks =
        {
            "print to pdf", "xps document writer", "print to onenote", "onenote", "pdfcreator", "cute pdf", "cutepdf",
            "pdf24", "novapdf", "bullzip", "primopdf", "pdf-xchange", "docucom", "adobe pdf", "wps pdf", "foxit pdf",
            "print to file", "virtual printer", "portprompt:", "file:", "nul:", ".pdf",
        };
        return marks.Any(mark => text.Contains(mark, StringComparison.Ordinal));
    }
}

public sealed record PrintWatchStatus(
    bool Running,
    int ConsecutiveRpcFailures,
    bool Escalated,
    double BackoffSecondsRemaining,
    double LastOutageSeconds,
    long TotalAdded,
    int LastScanAdded,
    string LastError);

/// <summary>
/// 外部打印监视（真实 WinSpool 只读轮询版；对齐 print_watch.py 的过滤/身份去重/RPC 退避）：
///   · 后台 timer 以 PollInterval 调用 ScanOnce()；只调用 ISpoolerReader.ListPrinters/ListJobs（只读 EnumPrinters/EnumJobs）；
///   · RPC 异常：连续失败按 InitialBackoffSeconds × 2^(n-1) 封顶 MaxBackoffSeconds 的退避（退避期间不扫），
///     超过 EscalateAfterSeconds 升级日志一次；恢复时记中断时长并清零；不因失败丢掉账本里已有记录；
///   · should_record 同 Python：JobId≤0 no_id；Status 含 SPOOLING(0x8) spooling（此时文档名/页数是占位，不判）；
///     文档名带 HN| 前缀或登记的自作业名 self；虚拟打印机 virtual（每队列只记一次日志）；身份 (printer,job_id,submitted)
///     已在账本 duplicate；submitted>0 超过 48h stale；其余 ok；
///   · 页数三级 TotalPages → PagesPrinted → 0/unknown（绝不猜 1）；1 页硬闸门 duplex=off；DEVMODE 缺省=unknown；
///     作业经 ExternalPrintIngest 进 ExternalPrintStore（自动确认、去重、容量 2000 不变）；
///   · 不持有任何 UI；无头自检/诊断模式不 Start（由 MainWindow 按配置决定）。
/// </summary>
public sealed class PrintWatchService : IAsyncDisposable, IDisposable
{
    private readonly ExternalPrintStore _store;
    private readonly ISpoolerReader _reader;
    private readonly PrintWatchOptions _options;
    private readonly Action<string> _log;
    private readonly Action<ExternalPrintRecord>? _onAdded;
    private readonly HashSet<string> _virtualLogged = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<IEnumerable<string>>? _selfTitlesProvider;

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _started;
    private int _disposed;

    private int _failures;
    private double _failureSince;
    private bool _escalated;
    private double _backoffUntil;
    private double _lastOutage;
    private long _totalAdded;
    private int _lastScanAdded;
    private string _lastError = "";

    public PrintWatchService(
        ExternalPrintStore store,
        ISpoolerReader? reader = null,
        PrintWatchOptions? options = null,
        Action<string>? log = null,
        Action<ExternalPrintRecord>? onAdded = null,
        Func<IEnumerable<string>>? selfTitles = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _reader = reader ?? new WinSpoolReader();
        _options = options ?? new PrintWatchOptions();
        _log = log ?? (_ => { });
        _onAdded = onAdded;
        _selfTitlesProvider = selfTitles;
    }

    public bool IsRunning => Volatile.Read(ref _started) == 1 && _loop is { IsCompleted: false };
    public ExternalPrintStore Store => _store;

    public PrintWatchStatus Status
    {
        get
        {
            var now = _options.MonotonicSeconds();
            return new PrintWatchStatus(IsRunning, _failures, _escalated, Math.Max(0, _backoffUntil - now), _lastOutage, _totalAdded, _lastScanAdded, _lastError);
        }
    }

    public bool Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) == 1) return IsRunning;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loop = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try { await Task.Delay(_options.PollInterval, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                ScanOnce();
            }
        }, token);
        _log("外部打印监视已启动（WinSpool 只读轮询）");
        return true;
    }

    public async Task<bool> StopAsync(TimeSpan? timeout = null)
    {
        if (Interlocked.Exchange(ref _started, 0) != 1) return true;
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        var loop = _loop;
        _loop = null;
        var done = true;
        if (loop is not null)
        {
            var wait = Task.WhenAny(loop, Task.Delay(timeout ?? TimeSpan.FromSeconds(3)));
            done = await wait.ConfigureAwait(false) == loop;
        }
        _cts?.Dispose();
        _cts = null;
        _log("外部打印监视已停止");
        return done;
    }

    /// <summary>单次轮询（测试直接调；后台循环也调它）。RPC 失败按退避时钟返回 0。</summary>
    public int ScanOnce()
    {
        var nowTs = _options.Clock();
        var mono = _options.MonotonicSeconds();
        if (_failures > 0 && mono < _backoffUntil) return 0;
        IReadOnlyList<string> printers;
        try
        {
            printers = _reader.ListPrinters();
        }
        catch (Exception exception) when (exception is SpoolerRpcException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            NoteFailure(mono, "枚举打印机失败：" + exception.Message);
            return 0;
        }

        if (_failures > 0)
        {
            _lastOutage = Math.Max(0, mono - _failureSince);
            _log($"外部打印监视已恢复（中断 {_lastOutage:0.#}s，累计失败 {_failures} 次）");
            _failures = 0;
            _escalated = false;
            _backoffUntil = 0;
        }

        _lastScanAdded = 0;
        var selfTitles = new HashSet<string>(_selfTitlesProvider?.Invoke() ?? Array.Empty<string>(), StringComparer.Ordinal);
        foreach (var printer in printers.Where(name => !string.IsNullOrWhiteSpace(name)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyList<SpoolerJobInfo> jobs;
            try
            {
                jobs = _reader.ListJobs(printer);
            }
            catch (Exception exception) when (exception is SpoolerRpcException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or IOException or InvalidOperationException)
            {
                NoteFailure(mono, $"枚举队列作业失败（{printer}）：{exception.Message}");
                break;
            }

            foreach (var job in jobs)
            {
                try
                {
                    if (Consider(printer, job, nowTs, selfTitles)) _lastScanAdded++;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
                {
                    _lastError = "摄入外部作业失败：" + exception.Message;
                    _log(_lastError);
                }
            }
        }

        return _lastScanAdded;
    }

    public bool Consider(string printer, SpoolerJobInfo job, DateTimeOffset? now = null, IReadOnlySet<string>? selfTitles = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        var moment = now ?? _options.Clock();
        var name = string.IsNullOrWhiteSpace(printer) ? job.Printer : printer;
        var (ok, reason) = ShouldRecord(name, job, moment, selfTitles ?? new HashSet<string>());
        if (!ok)
        {
            if (reason == "virtual" && _virtualLogged.Add(name))
            {
                _log($"外部打印监视：跳过虚拟打印机「{name}」（不出纸，不记账；同一队列只记一次）");
            }
            return false;
        }

        var pages = job.TotalPages > 0 ? job.TotalPages : job.PagesPrinted > 0 ? job.PagesPrinted : 0;
        var pagesSource = pages > 0 ? ExternalPrintConstants.SourceAuto : ExternalPrintConstants.SourceUnknown;
        var duplexRaw = job.DevModeDuplex switch
        {
            2 or 3 => ExternalPrintConstants.DuplexOn,
            1 => ExternalPrintConstants.DuplexOff,
            _ => ExternalPrintConstants.DuplexUnknown,
        };
        var duplex = ExternalPrintRules.NormalizeDuplex(pages, duplexRaw);
        var color = job.DevModeColor switch
        {
            1 => ExternalPrintConstants.ColorMono,
            2 => ExternalPrintConstants.ColorColor,
            _ => ExternalPrintConstants.ColorUnknown,
        };
        var detected = moment.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        var ingest = ExternalPrintIngest.Ingest(_store, new ExternalPrintJob
        {
            Printer = name,
            JobId = job.JobId,
            Document = job.Document,
            User = job.User,
            Pages = pages,
            PagesSource = pagesSource,
            Duplex = duplex,
            Color = color,
            Copies = job.DevModeCopies > 0 ? job.DevModeCopies : 1,
            SizeBytes = Math.Max(0, job.SizeBytes),
            DetectedAt = detected,
            Submitted = job.SubmittedUnix,
            PrinterVirtual = false,
        });
        if (!ingest.Added) return false;
        _totalAdded++;
        if (ingest.Record is not null)
        {
            try { _onAdded?.Invoke(ingest.Record); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _log("外部打印监视回调异常：" + exception.Message);
            }
        }
        return true;
    }

    private (bool Ok, string Reason) ShouldRecord(string printer, SpoolerJobInfo job, DateTimeOffset now, IReadOnlySet<string> selfTitles)
    {
        if (job.JobId <= 0) return (false, "no_id");
        if ((job.Status & 0x0008) != 0) return (false, "spooling");
        var title = job.Document ?? "";
        if (title.StartsWith(_options.SelfTag, StringComparison.Ordinal) || (title.Length > 0 && selfTitles.Contains(title))) return (false, "self");
        try
        {
            if (!string.IsNullOrWhiteSpace(printer) && _options.VirtualCheck(printer)) return (false, "virtual");
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _log($"外部打印监视：虚拟打印机判定异常（{printer}）：{exception.Message}");
        }

        var submitted = job.SubmittedUnix;
        if (submitted > 0)
        {
            var age = now.ToUnixTimeSeconds() - submitted;
            if (age > _options.StaleAfterSeconds) return (false, "stale");
        }

        var known = _store.KnownJobKeys();
        if (known.Contains((printer, job.JobId, submitted))) return (false, "duplicate");
        if (submitted <= 0 && _store.Has(printer, job.JobId)) return (false, "duplicate");
        return (true, "ok");
    }

    private void NoteFailure(double mono, string message)
    {
        _lastError = message;
        if (_failures == 0)
        {
            _failureSince = mono;
            _log("外部打印监视：" + message + " —— 出纸对账暂停，恢复正常时会再记一条");
        }

        _failures++;
        if (!_escalated && mono - _failureSince >= _options.EscalateAfterSeconds)
        {
            _escalated = true;
            _log($"外部打印监视不可用已超过 {_options.EscalateAfterSeconds:0}s（累计失败 {_failures} 次）—— 请检查 Print Spooler 服务是否在跑");
        }

        var exponent = Math.Min(20, Math.Max(0, _failures - 1));
        var backoff = Math.Min(_options.MaxBackoffSeconds, _options.InitialBackoffSeconds * Math.Pow(2, exponent));
        _backoffUntil = mono + Math.Max(0, backoff);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await StopAsync().ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); } catch (InvalidOperationException) { }
    }
}
