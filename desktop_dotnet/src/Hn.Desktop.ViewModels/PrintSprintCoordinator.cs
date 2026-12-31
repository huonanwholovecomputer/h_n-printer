using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Duplex;
using Hn.Core.Interaction;
using Hn.Core.Pages;
using Hn.Core.Printing;
using Hn.Persistence;
using Hn.Printing;
using Hn.Printing.Capabilities;
using Hn.Printing.ManualDuplex;
using Hn.Raster;

namespace Hn.Desktop.ViewModels;

/// <summary>
/// 主窗口受控打印状态机（无 WPF；纯编排/状态机，可无头 xUnit）：
///   · 默认 RecordOnly；只有调用方传 PrintSafetyGate(WinGdi, PhysicalPrintConfirmed=true, 队列名) 才创建 WinGdiPrintBackend，
///     否则一律 RecordOnlyBackend（即使注入的 backendFactory 返回 WinGdi 也拒绝，防绕过）；
///   · 手动双面：RunAsync 只发第 1 趟并停在 AwaitingOperator；ContinuePass2Async 仅在操作员显式调用且
///     ManualDuplexPrintController.Continue() 成功后才发第 2 趟；SkipCurrentAsync/Dispose 走 DuplexRemedyOutcomeSink 写补救台账（不计失败）；
///   · 桥接 DuplexRemedyLedger.KeepPdf（只保存独立快照，不指向源文件），补救记录字段与 PrintFileCommand 同口径；
///   · 忙时不丢活：print-active.lock 被占用或已有活动任务时，把任务（含完整 sprint_job 描述与 file_path/remedy_pending）写入 print_config.json
///     的 print_queue（resume=true），返回 Queued；ResumeQueueAsync 只在显式调用时按磁盘队列续打（不自动触发）；
///   · 成功后回调 IPrintSprintSink（主窗口接云端回执/缩略图上传）；失败/Skip 也通知；
///   · 终态后调用 FileRetention.SweepFileCache（keepPathsProvider 保留当前列表/活动任务；默认保留当前任务）；
///   · 自动双面真机：队列能力档案必须 source=manual 且 auto_duplex=true（硬规矩 20），虚拟打印机豁免；单页硬闸门由 PrintSequencePlanner。
/// </summary>
public sealed class PrintSprintCoordinator : IDisposable
{
    private readonly string _dataDirectory;
    private readonly string _configPath;
    private readonly string _fileCacheRoot;
    private readonly IPrintSprintSink _sink;
    private readonly Func<PrintSprintJob, byte[]?> _thumbnailFactory;
    private readonly Func<PrintSprintJob, IPrintBackend>? _backendFactory;
    private readonly Func<IEnumerable<string>>? _keepPathsProvider;
    private readonly Func<DateTime> _clock;
    private readonly Func<double>? _sessionClock;
    private readonly string _nupDirectory;
    private readonly object _notifyGate = new();

    private FileStream? _activeLock;
    private PrintSprintJob? _currentJob;
    private PrintSafetyGate? _currentGate;
    private PrintSequencePlan? _currentPlan;
    private PrintWorker? _currentWorker;
    private DuplexRemedyOutcomeSink? _currentRemedySink;
    private DeviceFrameRenderer? _currentRenderer;
    private ManualDuplexSession? _currentSession;
    private PrintJobPhase _currentPhase = PrintJobPhase.Pending;
    private PrintJobRunResult? _lastResult;
    private string? _lastError;
    private string? _lastRemedyId;
    private int _lastQueueId;
    private PrintSprintSnapshot? _lastTerminal;
    private PrintChunkHooks? _currentHooks;
    private int _passProgressBase;
    private int _jobSidesSent;
    private bool _disposed;

    public PrintSprintCoordinator(
        string dataDirectory,
        IPrintSprintSink sink,
        Func<PrintSprintJob, byte[]?>? thumbnailFactory = null,
        Func<PrintSprintJob, IPrintBackend>? backendFactory = null,
        Func<IEnumerable<string>>? keepPathsProvider = null,
        Func<DateTime>? clock = null,
        Func<double>? monotonicClock = null,
        string? nupDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _configPath = Path.Combine(_dataDirectory, "print_config.json");
        _fileCacheRoot = Path.Combine(_dataDirectory, "file_cache");
        _nupDirectory = Path.GetFullPath(string.IsNullOrWhiteSpace(nupDirectory)
            ? Path.Combine(_dataDirectory, "nup_cache")
            : nupDirectory);
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _thumbnailFactory = thumbnailFactory ?? DefaultThumbnail;
        _backendFactory = backendFactory;
        _keepPathsProvider = keepPathsProvider;
        _clock = clock ?? (() => DateTime.UtcNow);
        _sessionClock = monotonicClock;
    }

    public string LastSinkError { get; private set; } = "";
    public string ConfigPath => _configPath;
    public string FileCacheRoot => _fileCacheRoot;
    /// <summary>N-up 拼版缓存目录（默认 dataDirectory/nup_cache；可由构造函数注入）。</summary>
    public string NupDirectory => _nupDirectory;
    public ManualDuplexTimingPolicy.Timing? LastManualTiming { get; private set; }

    /// <summary>当前正在执行的任务（翻纸确认窗读取订单号/显示名；null = 无进行中任务）。</summary>
    public PrintSprintJob? CurrentJob => _currentJob;

    /// <summary>当前手动双面状态机（供翻纸窗读取真实第 1 趟已用秒数、闸门等待、600s 超时倒计时）。</summary>
    public ManualDuplexSession? ActiveManualSession => _currentSession;

    /// <summary>当前手动双面状态机快照（含 Pass1SeenSeconds / FlipLeftSeconds / GateWaitSeconds）。</summary>
    public FlipSessionSnapshot? CurrentManualSessionSnapshot => _currentSession?.Snapshot();

    public PrintSprintSnapshot CurrentSnapshot
    {
        get
        {
            if (_currentJob is null)
            {
                return _lastTerminal ?? new PrintSprintSnapshot(PrintJobPhase.Pending, null, null, false, false, false, null, null, 0, 0, null, null);
            }

            var manual = _currentWorker?.Snapshot;
            var continueEnabled = _currentPhase == PrintJobPhase.AwaitingOperator && manual is { IsManualDuplex: true, ContinueEnabled: true };
            return new PrintSprintSnapshot(
                _currentPhase,
                _currentJob.Id,
                _currentJob.DisplayName,
                manual?.IsManualDuplex == true,
                continueEnabled,
                manual?.Skipped == true || _currentPhase == PrintJobPhase.Skipped,
                _lastError,
                _lastRemedyId,
                _lastResult?.PagesSent ?? 0,
                _lastQueueId,
                _currentPlan,
                _lastResult);
        }
    }

    public async Task<PrintSprintSnapshot> RunAsync(
        PrintSprintJob job,
        PrintSafetyGate gate,
        CancellationToken cancellationToken = default,
        PrintChunkHooks? hooks = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(gate);
        if (_currentJob is not null)
        {
            return await EnqueueAsync(job, "已有打印任务进行中").ConfigureAwait(false);
        }

        var lockHandle = TryAcquireLock();
        if (lockHandle is null)
        {
            return await EnqueueAsync(job, "另一进程正在打印").ConfigureAwait(false);
        }

        _activeLock = lockHandle;
        _currentJob = job;
        _currentGate = gate;
        _lastError = null;
        _lastRemedyId = null;
        _lastQueueId = 0;
        _lastResult = null;
        _lastTerminal = null;
        _currentPlan = null;
        _currentHooks = hooks;
        _passProgressBase = 0;
        _jobSidesSent = 0;
        IPrintBackend? backend = null;
        try
        {
            ValidateJob(job);
            var colorMode = PrintColorResolver.Effective(job.ColorMode, job.Monochrome);
            var render = PrepareRenderSource(job);
            var options = BuildSequenceOptions(job, gate, render.Pages, colorMode);
            var plan = PrintSequencePlanner.Build(options);
            _currentPlan = plan;
            var workerHooks = BuildWorkerHooks(hooks, plan, allowChunkCallbacks: true);
            var capabilityError = CheckAutoDuplexCapability(gate, plan, options.PrinterName);
            if (capabilityError is not null) throw new PrintFlowException(capabilityError);
            if (gate.IsPhysical && !gate.PhysicalAllowed)
            {
                throw new PrintFlowException("真实出纸被安全闸门拒绝：必须显式勾选确认并填写打印机队列名");
            }

            backend = gate.IsPhysical
                ? WinGdiPrintBackend.CreateReal()
                : (_backendFactory?.Invoke(job) ?? new RecordOnlyBackend());
            if (backend is WinGdiPrintBackend && !gate.PhysicalAllowed)
            {
                throw new PrintFlowException("真实 WinGdi 后端被安全闸门拒绝：未获显式出纸确认");
            }

            Func<PrintSide, RenderedPrintFrame?>? frameProvider = null;
            if (backend is WinGdiPrintBackend real)
            {
                _currentRenderer = new DeviceFrameRenderer(real, render.PdfPath, colorMode, job.ScaleMode, job.ScalePercent, job.RenderDpi);
                frameProvider = side => _currentRenderer.GetFrame(side);
            }

            if (plan.SingleJob is not null)
            {
                var worker = PrintWorker.ForSinglePass(backend, plan.SingleJob, plan.SingleSides!, frameProvider, workerHooks);
                _currentWorker = worker;
                _currentPhase = PrintJobPhase.Running;
                backend = null; // worker 接管释放
                PrintJobRunResult result;
                try
                {
                    result = await Task.Run(() => worker.Run(cancellationToken), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (IsPrintException(exception))
                {
                    return await FailCurrentAsync(exception).ConfigureAwait(false);
                }

                return await CompleteCurrentAsync(result).ConfigureAwait(false);
            }

            var ledger = DuplexRemedyLedger.ForConfigDirectory(_dataDirectory);
            var remedySink = new DuplexRemedyOutcomeSink(
                ledger,
                outcome => BuildRemedyRecord(outcome, options, plan, job, render.PdfPath, ledger),
                (id, _) => _lastRemedyId = id);
            _currentRemedySink = remedySink;
            var timing = ResolveManualTiming(options.PrinterName, plan.Sheets);
            LastManualTiming = timing;
            var session = new ManualDuplexSession(_sessionClock);
            _currentSession = session;
            var manualPlan = new ManualDuplexJobPlan(
                new ManualDuplexPassJob(plan.Pass1Job!, plan.Pass1Sides!),
                new ManualDuplexPassJob(plan.Pass2Job!, plan.Pass2Sides!),
                EstimateSeconds: timing.EstimateSeconds,
                GateRatio: timing.GateRatio,
                GateExtra: timing.GateExtra,
                Sheets: plan.Sheets,
                FlipTimeoutSeconds: FlipGate.DefaultFlipTimeoutSeconds);
            var manualWorker = PrintWorker.ForManualDuplex(
                backend,
                session,
                manualPlan,
                remedySink,
                frameProvider,
                BuildWorkerHooks(hooks, plan, allowChunkCallbacks: false));
            _currentWorker = manualWorker;
            _currentPhase = PrintJobPhase.Running;
            backend = null; // worker 接管释放
            try
            {
                var pass1 = await Task.Run(() => manualWorker.Run(cancellationToken), cancellationToken).ConfigureAwait(false);
                _lastResult = pass1;
                _currentPhase = PrintJobPhase.AwaitingOperator;
                return CurrentSnapshot;
            }
            catch (Exception exception) when (IsPrintException(exception))
            {
                return await FailCurrentAsync(exception).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is PrintFlowException or ArgumentException or ArgumentOutOfRangeException or IOException or UnauthorizedAccessException or InvalidOperationException or PrintBackendException or PdfRasterException)
        {
            _lastError = exception.Message;
            _lastRemedyId = _currentRemedySink?.LastRecordId;
            _currentPhase = PrintJobPhase.Failed;
            backend?.Dispose();
            var snapshot = CurrentSnapshot;
            _lastTerminal = snapshot;
            await NotifyAsync(new PrintSprintEvent(PrintSprintEventKind.Failed, job, snapshot, _currentPlan, _lastResult, null, exception.Message, _lastRemedyId), cancellationToken).ConfigureAwait(false);
            SweepRetention(job);
            ReleaseActive();
            return snapshot;
        }
    }

    /// <summary>只由操作员显式点击「继续打第 2 趟」调用：先过核心闸门，成功后发第 2 趟；绝不自动调用。</summary>
    public async Task<PrintSprintSnapshot> ContinuePass2Async(CancellationToken cancellationToken = default)
    {
        var worker = _currentWorker;
        var job = _currentJob;
        if (worker is null || job is null || !worker.IsManualDuplex || _currentPhase != PrintJobPhase.AwaitingOperator)
        {
            return CurrentSnapshot;
        }

        if (!worker.Continue())
        {
            return CurrentSnapshot;
        }

        // 操作员点击继续即冻结第 1 趟用时：按档案采样规则记录速度样本（不抛错、不影响出纸）。
        if (_currentSession is { Pass1FrozenByClick: true } session && _currentPlan is { Sheets: > 0 } plan
            && _currentGate is { IsPhysical: true } gate && !string.IsNullOrWhiteSpace(gate.PrinterName))
        {
            RecordSpeedSample(_configPath, gate.PrinterName, plan.Sheets, session.Pass1FinalSeconds);
        }

        _currentPhase = PrintJobPhase.ReadyForPass2;
        _passProgressBase = _currentPlan?.Pass1Sides?.Count ?? 0;
        try
        {
            var result = await Task.Run(() => worker.RunPass2(cancellationToken), cancellationToken).ConfigureAwait(false);
            return await CompleteCurrentAsync(result).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsPrintException(exception))
        {
            return await FailCurrentAsync(exception).ConfigureAwait(false);
        }
    }

    /// <summary>跳过/关闭翻纸窗：交补救台账（不计失败），不发第 2 趟；通知 sink 后释放锁。</summary>
    public async Task<PrintSprintSnapshot> SkipCurrentAsync(CancellationToken cancellationToken = default)
    {
        var worker = _currentWorker;
        var job = _currentJob;
        if (worker is null || job is null || !worker.IsManualDuplex || _currentPhase != PrintJobPhase.AwaitingOperator)
        {
            return CurrentSnapshot;
        }

        worker.Skip();
        _lastRemedyId = _currentRemedySink?.LastRecordId ?? _lastRemedyId;
        _currentPhase = PrintJobPhase.Skipped;
        var snapshot = CurrentSnapshot;
        _lastTerminal = snapshot;
        await NotifyAsync(new PrintSprintEvent(PrintSprintEventKind.Skipped, job, snapshot, _currentPlan, _lastResult, null, "翻纸未继续/已跳过，已入补救台账", _lastRemedyId), cancellationToken).ConfigureAwait(false);
        SweepRetention(job);
        ReleaseActive();
        return snapshot;
    }

    /// <summary>补救台账显式「作废」：仅 pending 记录可作废；通知 sink（RemedyAbandoned）后由云端桥发 print_fail。</summary>
    public async Task<DuplexRemedyRecord?> AbandonRemedyAsync(string remedyId, string note = "", CancellationToken cancellationToken = default)
    {
        var ledger = DuplexRemedyLedger.ForConfigDirectory(_dataDirectory);
        var existing = ledger.Get(remedyId);
        if (existing is null) return null;
        if (!string.Equals(existing.State, DuplexRemedyLedger.StatePending, StringComparison.Ordinal)) return existing;
        var record = ledger.Abandon(remedyId, note);
        if (record is null) return null;
        var job = JobFromRemedy(record);
        var snapshot = new PrintSprintSnapshot(PrintJobPhase.Skipped, record.Id, job.DisplayName, true, false, true,
            "补救台账已作废：" + note, record.Id, 0, 0, null, null);
        await NotifyAsync(new PrintSprintEvent(PrintSprintEventKind.RemedyAbandoned, job, snapshot, Error: note, RemedyId: record.Id, Remedy: record), cancellationToken).ConfigureAwait(false);
        return record;
    }

    /// <summary>补救台账补打第 2 趟并 Resolve 成功后通知 sink（RemedyReprintCompleted），由云端桥发 print_success；不改台账。</summary>
    public async Task NotifyRemedyReprintCompletedAsync(DuplexRemedyRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!string.Equals(record.State, DuplexRemedyLedger.StateResolved, StringComparison.Ordinal)) return;
        var job = JobFromRemedy(record);
        var snapshot = new PrintSprintSnapshot(PrintJobPhase.Completed, record.Id, job.DisplayName, true, false, false, null, record.Id, 0, 0, null, null);
        await NotifyAsync(new PrintSprintEvent(PrintSprintEventKind.RemedyReprintCompleted, job, snapshot, RemedyId: record.Id, Remedy: record), cancellationToken).ConfigureAwait(false);
    }

    public static PrintSprintJob JobFromRemedy(DuplexRemedyRecord record)
    {
        var item = record.Items.FirstOrDefault() ?? new DuplexRemedyItem();
        var plan = record.FilePlans.FirstOrDefault();
        List<int> pages;
        if (record.FilePlans.Count > 0 && record.FilePlans.Any(fp => fp.Pages is { Count: > 0 }))
        {
            pages = record.FilePlans
                .SelectMany(fp => fp.Pages ?? new List<int>())
                .Where(page => page > 0)
                .Distinct()
                .OrderBy(page => page)
                .ToList();
        }
        else
        {
            pages = item.PageCount > 0 ? Enumerable.Range(1, item.PageCount).ToList() : new List<int>();
        }

        var colorMode = ReadRemedyColorMode(record, plan);
        var color = IsColor(colorMode);
        return new PrintSprintJob
        {
            Id = record.Id,
            SourcePath = item.FilePath,
            StagedPath = item.FilePath,
            DisplayName = string.IsNullOrWhiteSpace(item.DisplayName) ? item.FilePath : item.DisplayName,
            OrderNumber = string.IsNullOrWhiteSpace(item.OrderNumber) ? null : item.OrderNumber,
            CloudTaskId = item.TaskId > 0 ? item.TaskId : null,
            OwnerName = string.IsNullOrWhiteSpace(item.OwnerName) ? null : item.OwnerName,
            IsAdminPrint = item.IsAdminPrint,
            PageRange = item.PageRange,
            Pages = pages,
            Copies = Math.Max(1, item.Copies),
            Mode = PrintSequenceMode.ManualDuplex,
            First = string.IsNullOrWhiteSpace(record.First) ? "odd" : record.First,
            ReverseSecond = record.ReverseSecond,
            SecondRotate180 = record.SecondRotate180,
            PrinterName = record.Printer,
            // 补救 PDF 已是最终打印件（N-up 已拼版），不可再次套用原 PagesPerSheet/页码范围。
            PagesPerSheet = 1,
            Collate = true,
            ColorMode = colorMode,
            Monochrome = !color,
            SourcePageCount = pages.Count,
        };
    }

    private static string ReadRemedyColorMode(DuplexRemedyRecord record, DuplexRemedyFilePlan? plan)
    {
        static string FromExtension(IReadOnlyDictionary<string, JsonElement>? data)
        {
            if (data is not null && data.TryGetValue("color_mode", out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString() ?? string.Empty;
            }

            return string.Empty;
        }

        var raw = FromExtension(plan?.ExtensionData);
        if (string.IsNullOrWhiteSpace(raw)) raw = FromExtension(record.ExtensionData);
        return string.IsNullOrWhiteSpace(raw) ? ColorModes.Grayscale : ColorModes.Normalize(raw);
    }

    private static bool IsColor(string? colorMode) => ColorModes.IsColor(colorMode);

    private async Task<PrintSprintSnapshot> CompleteCurrentAsync(PrintJobRunResult result)
    {
        var job = _currentJob!;
        _lastResult = result;
        _currentPhase = PrintJobPhase.Completed;
        byte[]? thumbnail = null;
        try { thumbnail = _thumbnailFactory(job); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or PdfRasterException) { }
        var snapshot = CurrentSnapshot;
        _lastTerminal = snapshot;
        await NotifyAsync(new PrintSprintEvent(PrintSprintEventKind.Printed, job, snapshot, _currentPlan, result, thumbnail), CancellationToken.None).ConfigureAwait(false);
        SweepRetention(job);
        ReleaseActive();
        return snapshot;
    }

    private async Task<PrintSprintSnapshot> FailCurrentAsync(Exception exception)
    {
        var job = _currentJob!;
        _currentPhase = PrintJobPhase.Failed;
        _lastError = exception.Message;
        _lastRemedyId = _currentRemedySink?.LastRecordId ?? _lastRemedyId;
        var snapshot = CurrentSnapshot;
        _lastTerminal = snapshot;
        await NotifyAsync(new PrintSprintEvent(PrintSprintEventKind.Failed, job, snapshot, _currentPlan, _lastResult, null, exception.Message, _lastRemedyId), CancellationToken.None).ConfigureAwait(false);
        SweepRetention(job);
        ReleaseActive();
        return snapshot;
    }

    private async Task<PrintSprintSnapshot> EnqueueAsync(PrintSprintJob job, string reason)
    {
        var queueId = EnqueueBusyPrint(job);
        _lastQueueId = queueId;
        var snapshot = new PrintSprintSnapshot(PrintJobPhase.Queued, job.Id, job.DisplayName, job.Mode == PrintSequenceMode.ManualDuplex, false, false, null, null, 0, queueId, null, null);
        _lastTerminal = snapshot;
        await NotifyAsync(new PrintSprintEvent(PrintSprintEventKind.Queued, job, snapshot, null, null, null, reason, null, queueId), CancellationToken.None).ConfigureAwait(false);
        return snapshot;
    }

    public async Task<PrintSprintSnapshot?> ResumeQueueAsync(PrintSafetyGate gate, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_currentJob is not null) return null;
        var queue = PrintQueueStore.Read(_configPath);
        var view = PrintQueueStore.BuildResumeView(queue);
        PrintSprintSnapshot? last = null;
        foreach (var batchState in view.Where(state => state.CanResume))
        {
            var jobs = new List<PrintSprintJob>();
            foreach (var element in batchState.Batch.Jobs)
            {
                if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("sprint_job", out var descriptor) || descriptor.ValueKind != JsonValueKind.String) continue;
                try
                {
                    if (JsonSerializer.Deserialize<PrintSprintJob>(descriptor.GetString() ?? "") is { } job) jobs.Add(job);
                }
                catch (JsonException)
                {
                }
            }

            if (jobs.Count == 0) continue;
            PrintQueueStore.Remove(_configPath, batchState.Batch.Id);
            foreach (var job in jobs)
            {
                last = await RunAsync(job, gate, cancellationToken).ConfigureAwait(false);
                if (last.Phase == PrintJobPhase.AwaitingOperator) return last;
            }
        }

        return last;
    }

    /// <summary>把整批打印任务写入 print_config.json 的 print_queue（硬规矩 15：忙时不丢活，落盘恒写 resume=true）。</summary>
    public static int EnqueueBatchToStore(string configPath, IReadOnlyList<PrintSprintJob> jobs, string tabName = "local")
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var elements = new List<JsonElement>(jobs.Count);
        foreach (var job in jobs)
        {
            var descriptor = JsonSerializer.Serialize(job);
            var payload = new JsonObject
            {
                ["file_path"] = job.StagedPath.Length > 0 ? job.StagedPath : job.SourcePath,
                ["display_name"] = job.DisplayName,
                ["duplex"] = job.Mode switch { PrintSequenceMode.AutoDuplex => "auto", PrintSequenceMode.ManualDuplex => "manual", _ => "off" },
                ["copies"] = job.Copies,
                ["color_mode"] = job.EffectiveColorMode,
                ["pages_per_sheet"] = NupLayout.NormalizePagesPerSheet(job.PagesPerSheet),
                ["collate"] = job.Collate,
                ["first"] = job.First,
                ["printer"] = job.PrinterName,
                ["remedy_pending"] = "",
                ["source"] = "csharp-main-print-queue",
                ["sprint_job"] = descriptor,
            };
            elements.Add(JsonSerializer.SerializeToElement(payload));
        }

        var added = PrintQueueStore.Enqueue(
            configPath,
            new QueuedPrintBatch
            {
                Tab = string.IsNullOrWhiteSpace(tabName) ? "local" : tabName,
                Created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
                Resume = true,
                Jobs = elements,
            });
        return added.Id;
    }

    /// <summary>按批次 ID 从 print_queue 取出任务列表（不执行）；若该批不存在或含受限项返回空。</summary>
    public static List<PrintSprintJob> TakeQueuedBatch(string configPath, int batchId)
    {
        var queue = PrintQueueStore.Read(configPath);
        var view = PrintQueueStore.BuildResumeView(queue);
        var match = view.FirstOrDefault(s => s.Batch.Id == batchId && s.CanResume);
        if (match is null) return new List<PrintSprintJob>();
        var jobs = new List<PrintSprintJob>();
        foreach (var element in match.Batch.Jobs)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty("sprint_job", out var descriptor) || descriptor.ValueKind != JsonValueKind.String) continue;
            try
            {
                if (JsonSerializer.Deserialize<PrintSprintJob>(descriptor.GetString() ?? "") is { } job) jobs.Add(job);
            }
            catch (JsonException)
            {
            }
        }

        if (jobs.Count > 0)
        {
            PrintQueueStore.Remove(configPath, batchId);
        }

        return jobs;
    }

    /// <summary>从 print_queue 中提取全部排队文件路径，供 FileRetention.SweepFileCache 保留（防误删排队中文件的缓存）。</summary>
    public static IEnumerable<string> CollectQueuedFilePaths(string configPath)
    {
        var paths = new List<string>();
        try
        {
            var queue = PrintQueueStore.Read(configPath);
            if (!queue.Readable) return paths;
            foreach (var batch in queue.Items)
            {
                foreach (var job in batch.Jobs)
                {
                    if (job.ValueKind != JsonValueKind.Object) continue;
                    if (job.TryGetProperty("file_path", out var fp) && fp.ValueKind == JsonValueKind.String)
                    {
                        var text = fp.GetString();
                        if (!string.IsNullOrWhiteSpace(text)) paths.Add(text);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
        }

        return paths;
    }

    /// <summary>向 printer_profiles.json 追加一条人工确认速度样本 [sheets, seconds]（保留最近 30 条，离群值忽略）。</summary>
    public static bool RecordSpeedSample(string configPath, string printerName, int sheets, double seconds)
    {
        if (string.IsNullOrWhiteSpace(configPath) || string.IsNullOrWhiteSpace(printerName)) return false;
        if (sheets < 1 || !double.IsFinite(seconds) || seconds < 0.5 || seconds > sheets * 60.0 + 180.0) return false;
        try
        {
            var profilesPath = PrinterProfileStore.ProfilesPathFor(configPath);
            var read = PrinterProfileStore.ReadFile(profilesPath);
            var profiles = read.Profiles;
            if (!profiles.TryGetValue(printerName, out var profile))
            {
                profile = new PrinterProfile();
                profiles[printerName] = profile;
            }

            profile.SpeedSamples ??= new List<List<double>>();
            profile.SpeedSamples.Add(new List<double> { sheets, Math.Round(seconds, 2) });
            const int maxSamples = 30;
            if (profile.SpeedSamples.Count > maxSamples)
            {
                profile.SpeedSamples.RemoveRange(0, profile.SpeedSamples.Count - maxSamples);
            }

            PrinterProfileStore.WriteFileWithBackup(profilesPath, profiles, read.TopLevelExtra);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    private int EnqueueBusyPrint(PrintSprintJob job) => EnqueueBatchToStore(_configPath, new[] { job }, "local");

    private static void ValidateJob(PrintSprintJob job)
    {
        var path = job.StagedPath.Length > 0 ? job.StagedPath : job.SourcePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw new PrintFlowException("打印文件不存在：" + path);
        if (job.Pages is null || job.Pages.Count == 0) throw new PrintFlowException("没有可打印页：" + job.DisplayName);
        if (job.Copies < 1) throw new PrintFlowException("份数必须 ≥ 1");
        if (!path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) throw new PrintFlowException("主窗口打印只支持 PDF：" + job.DisplayName);
    }

    private PrintSequenceOptions BuildSequenceOptions(
        PrintSprintJob job,
        PrintSafetyGate gate,
        IReadOnlyList<int> pages,
        string colorMode)
    {
        var printer = gate.IsPhysical ? gate.PrinterName.Trim() : (string.IsNullOrWhiteSpace(job.PrinterName) ? "record-only" : job.PrinterName);
        var path = job.StagedPath.Length > 0 ? job.StagedPath : job.SourcePath;
        return new PrintSequenceOptions
        {
            Label = string.IsNullOrWhiteSpace(job.DisplayName) ? Path.GetFileName(path) : job.DisplayName,
            Pages = pages,
            Copies = job.Copies,
            Mode = job.Mode,
            First = job.First,
            ReverseSecond = job.ReverseSecond,
            SecondRotate180 = job.SecondRotate180,
            PrinterName = printer,
            JobName = "HN|main print: " + (string.IsNullOrWhiteSpace(job.DisplayName) ? Path.GetFileName(path) : job.DisplayName),
            Paper = job.Paper,
            Orientation = job.Orientation,
            DuplexMode = job.DuplexMode,
            Monochrome = colorMode != ColorModes.Color,
            ColorMode = colorMode,
            Collate = job.Collate,
            ChunkSides = job.ChunkSides,
            ChunkThreshold = job.ChunkThreshold,
            ChunkPauseMs = job.ChunkPauseMs,
            DrainTimeoutSeconds = job.DrainTimeoutSeconds,
            HealthGate = job.HealthGate,
        };
    }

    /// <summary>
    /// 打印前按 job.Pages + PagesPerSheet + 适用格式决定是否做 N-up：适用则在注入的缓存目录生成
    /// 矢量拼版 PDF 并返回拼版后的物理页（1..P）；不适用时保持原 PDF 与原页。原 page_range 不再二次应用。
    /// </summary>
    private (string PdfPath, IReadOnlyList<int> Pages) PrepareRenderSource(PrintSprintJob job)
    {
        var sourcePdf = job.StagedPath.Length > 0 ? job.StagedPath : job.SourcePath;
        var requested = NupLayout.NormalizePagesPerSheet(job.PagesPerSheet);
        if (requested <= 1 || !NupApplies(job))
        {
            return (sourcePdf, job.Pages);
        }

        var indices = job.Pages.Select(page => page - 1).ToList();
        var rangeKey = BuildNupRangeKey(job, sourcePdf);
        var imposed = NupPdfComposer.ComposeCached(
            sourcePdf,
            _nupDirectory,
            requested,
            pageIndices: indices,
            pageRange: rangeKey);
        var physicalPages = PdfRasterizer.GetPageCount(imposed);
        if (physicalPages <= 0)
        {
            throw new PrintBackendException(PrintErrorCodes.RenderFailed, $"N-up 拼版未生成可打印页面：{job.DisplayName}");
        }

        return (imposed, Enumerable.Range(1, physicalPages).ToList());
    }

    private static bool NupApplies(PrintSprintJob job) =>
        NupLayout.Applies(job.SourcePath) || NupLayout.Applies(job.DisplayName);

    private static string BuildNupRangeKey(PrintSprintJob job, string sourcePdf)
    {
        var range = (job.PageRange ?? string.Empty).Trim();
        if (range.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            var total = PdfRasterizer.GetPageCount(sourcePdf);
            var parsed = PageRange.Parse(range, total).ToList();
            if (parsed.Count == job.Pages.Count && parsed.SequenceEqual(job.Pages))
            {
                return range;
            }
        }
        catch (Exception exception) when (exception is PdfRasterException or ArgumentException)
        {
        }

        // 子集任务（封面/拆单/补救等）与 PageRange 不再一一对应：按实际选中页做隔离键。
        return "pages:" + string.Join(",", job.Pages);
    }

    private string? CheckAutoDuplexCapability(PrintSafetyGate gate, PrintSequencePlan plan, string printer)
    {
        if (!gate.IsPhysical || plan.Mode != "auto") return null;
        if (CapabilityResolver.IsVirtualPrinter(printer)) return null;
        var profilesPath = PrinterProfileStore.ProfilesPathFor(_configPath);
        var read = PrinterProfileStore.ReadFile(profilesPath);
        if (!read.Healthy) return $"能力档案不可读或损坏：{profilesPath}；auto 真机打印被拒绝";
        if (!read.Profiles.TryGetValue(printer, out var profile)) return $"能力档案中没有队列 \"{printer}\" 的条目；auto 真机打印被拒绝";
        var (verdict, source) = CapabilityResolver.Effective(profile);
        if (!string.Equals(source, CapabilityResolver.Manual, StringComparison.Ordinal))
        {
            return $"队列 \"{printer}\" 的自动双面能力来源为 {source}（auto_duplex={verdict?.ToString() ?? "null"}），未人工盖章；auto 真机打印被拒绝";
        }

        if (verdict != true) return $"队列 \"{printer}\" 的人工能力档案为不支持自动双面（source=manual, auto_duplex=false）；请改用 manual 或 off";
        return null;
    }

    private FileStream? TryAcquireLock()
    {
        try
        {
            Directory.CreateDirectory(_dataDirectory);
            return new FileStream(Path.Combine(_dataDirectory, "print-active.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private ManualDuplexTimingPolicy.Timing ResolveManualTiming(string printerName, int sheets)
    {
        var profilesPath = PrinterProfileStore.ProfilesPathFor(_configPath);
        var read = PrinterProfileStore.ReadFile(profilesPath);
        read.Profiles.TryGetValue(printerName ?? "", out var profile);
        return ManualDuplexTimingPolicy.Resolve(profile, sheets);
    }

    private DuplexRemedyRecord? BuildRemedyRecord(ManualDuplexOutcomeEvent outcome, PrintSequenceOptions options, PrintSequencePlan plan, PrintSprintJob job, string pdfPath, DuplexRemedyLedger ledger)
    {
        var recordId = DuplexRemedyLedger.GenerateId(ledger.LoadAll().Select(record => record.Id));
        var ledgerPdf = ledger.KeepPdf(pdfPath, recordId);
        var expandedPlans = ManualDuplexPlanner.ExpandPlansForCopies(
            new[] { new FilePlan(options.Label, options.Pages, Duplex: true, SecondRotate: null, ColorMode: options.ColorMode) },
            options.Copies,
            options.Collate);
        var remedyFilePlans = expandedPlans.Select(filePlan =>
        {
            var model = new DuplexRemedyFilePlan
            {
                Label = filePlan.Label,
                Pages = filePlan.Pages.ToList(),
                Duplex = filePlan.Duplex,
                SecondRotate = filePlan.SecondRotate,
            };
            model.ExtensionData["color_mode"] = JsonSerializer.SerializeToElement(
                string.IsNullOrWhiteSpace(filePlan.ColorMode) ? options.ColorMode : filePlan.ColorMode);
            return model;
        }).ToList();
        var reason = outcome.Kind switch
        {
            ManualDuplexOutcomeKind.Skipped => "翻纸未确认/被跳过",
            ManualDuplexOutcomeKind.Pass1Failed => "第 1 趟失败且已出纸",
            ManualDuplexOutcomeKind.Pass2Failed => "第 2 趟失败",
            _ => "手动双面半成品补救",
        };
        var record = DuplexRemedyLedger.MakeRecord(
            stage: outcome.Kind == ManualDuplexOutcomeKind.Pass1Failed ? DuplexRemedyLedger.StagePass2Partial : DuplexRemedyLedger.StagePass1Done,
            reason: reason,
            printer: options.PrinterName,
            paper: options.Paper,
            dpi: job.RenderDpi > 0 ? job.RenderDpi : 600,
            first: options.First,
            reverseSecond: options.ReverseSecond,
            secondRotate180: options.SecondRotate180,
            sheetCount: plan.Sheets,
            totalSides: plan.TotalSides,
            filePlans: remedyFilePlans,
            items: new[]
            {
                new DuplexRemedyItem
                {
                    Idx = 0,
                    TabKey = job.CloudTaskId is null ? "local" : "cloud",
                    TaskId = job.CloudTaskId ?? 0,
                    DisplayName = options.Label,
                    FilePath = pdfPath,
                    Copies = options.Copies,
                    Duplex = "on",
                    OrderNumber = job.OrderNumber ?? "",
                    PageRange = job.PageRange,
                    PageCount = options.Pages.Count,
                    OwnerName = job.OwnerName ?? "",
                    IsAdminPrint = job.IsAdminPrint,
                },
            },
            pdf: ledgerPdf);
        record.ScaleMode = string.IsNullOrWhiteSpace(job.ScaleMode) ? "fit" : job.ScaleMode;
        record.ScalePercent = job.ScalePercent > 0 ? (int)Math.Round(job.ScalePercent) : 100;
        record.ExtensionData["color_mode"] = JsonSerializer.SerializeToElement(options.ColorMode);
        record.ExtensionData["pages_per_sheet"] = JsonSerializer.SerializeToElement(1); // 留存 PDF 已是拼版终稿
        record.ExtensionData["collate"] = JsonSerializer.SerializeToElement(options.Collate);
        if (recordId.Length > 0) record.Id = recordId;
        return record;
    }

    private static bool IsPrintException(Exception exception) =>
        exception is PrintBackendException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or PdfRasterException or ObjectDisposedException;

    private async Task NotifyAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken)
    {
        try
        {
            await _sink.HandleAsync(printEvent, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            LastSinkError = exception.Message;
        }
    }

    private void SweepRetention(PrintSprintJob job)
    {
        try
        {
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_keepPathsProvider is not null)
            {
                foreach (var path in _keepPathsProvider())
                {
                    if (!string.IsNullOrWhiteSpace(path)) keep.Add(path);
                }
            }

            if (!string.IsNullOrWhiteSpace(job.SourcePath)) keep.Add(job.SourcePath);
            if (!string.IsNullOrWhiteSpace(job.StagedPath)) keep.Add(job.StagedPath);
            FileRetention.SweepFileCache(_fileCacheRoot, keep, job.RetentionHours ?? FileRetention.DefaultRetentionHours);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    private static byte[]? DefaultThumbnail(PrintSprintJob job)
    {
        var path = job.StagedPath.Length > 0 ? job.StagedPath : job.SourcePath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || !path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return null;
        var temp = Path.Combine(Path.GetTempPath(), "hn-main-thumb-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            PdfRasterizer.RenderPageToPng(path, 1, 72, temp);
            return File.ReadAllBytes(temp);
        }
        catch (Exception exception) when (exception is PdfRasterException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }

    private void ReleaseActive()
    {
        try { _currentWorker?.Dispose(); } catch (Exception exception) when (exception is ObjectDisposedException or IOException) { }
        try { _currentRenderer?.Dispose(); } catch (Exception exception) when (exception is ObjectDisposedException) { }
        try { _currentSession?.Finish(); } catch (Exception exception) when (exception is ObjectDisposedException) { }
        try { _activeLock?.Dispose(); } catch (Exception exception) when (exception is IOException) { }
        _activeLock = null;
        _currentJob = null;
        _currentGate = null;
        _currentPlan = null;
        _currentWorker = null;
        _currentRemedySink = null;
        _currentRenderer = null;
        _currentSession = null;
        _currentHooks = null;
        _passProgressBase = 0;
        _jobSidesSent = 0;
        _currentPhase = PrintJobPhase.Pending;
    }

    /// <summary>
    /// 把编排层的「本次运行已送 / 本次运行总面数」折算成「本任务累计已送 / 本任务总面数」
    /// （手动双面两趟合起来算一个任务；第 2 趟从第 1 趟结束处接着数），再转发给对话框 hooks。
    /// </summary>
    private PrintChunkHooks? BuildWorkerHooks(PrintChunkHooks? source, PrintSequencePlan plan, bool allowChunkCallbacks)
    {
        if (source is null)
        {
            return null;
        }

        var onProgress = source.OnProgress is null
            ? null
            : new Action<int, int>((sentInRun, _) =>
            {
                var sent = _passProgressBase + sentInRun;
                if (sent > _jobSidesSent) _jobSidesSent = sent;
                source.OnProgress(_jobSidesSent, plan.TotalSides);
            });
        return new PrintChunkHooks(
            allowChunkCallbacks ? source.OnChunkStart : null,
            allowChunkCallbacks ? source.ChunkGate : null,
            onProgress);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_currentJob is not null && _currentWorker is { IsManualDuplex: true } && _currentPhase == PrintJobPhase.AwaitingOperator)
        {
            try
            {
                _currentWorker.Skip();
                _lastRemedyId = _currentRemedySink?.LastRecordId ?? _lastRemedyId;
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException)
            {
            }
        }

        ReleaseActive();
    }

    private sealed class PrintFlowException : Exception
    {
        public PrintFlowException(string message) : base(message) { }
    }

    private sealed class DeviceFrameRenderer : IDisposable
    {
        private readonly WinGdiPrintBackend _backend;
        private readonly string _pdfPath;
        private readonly string _colorMode;
        private readonly string _scaleMode;
        private readonly double _scalePercent;
        private readonly int _renderDpi;
        private RasterFrameSource? _frames;

        public DeviceFrameRenderer(WinGdiPrintBackend backend, string pdfPath, string colorMode, string? scaleMode = null, double scalePercent = 100, int renderDpi = 0)
        {
            _backend = backend;
            _pdfPath = pdfPath;
            _colorMode = ColorModes.Normalize(colorMode);
            _scaleMode = scaleMode is "fit" or "actual" or "percent" ? scaleMode : "fit";
            _scalePercent = double.IsFinite(scalePercent) ? Math.Clamp(scalePercent, 10, 400) : 100;
            _renderDpi = Math.Max(0, renderDpi);
        }

        public RenderedPrintFrame? GetFrame(PrintSide side)
        {
            if (side.BlankPlaceholder) return null;
            if (_frames is null)
            {
                var metrics = _backend.DeviceMetrics ?? throw new PrintBackendException(PrintErrorCodes.RenderFailed, "设备度量在 BeginJob 之后仍不可用");
                if (metrics.DpiX != metrics.DpiY) throw new PrintBackendException(PrintErrorCodes.RenderFailed, $"设备 X/Y DPI 不一致（{metrics.DpiX}/{metrics.DpiY}），当前渲染器只支持等比 DPI");
                _frames = new RasterFrameSource(_pdfPath, new PrintRasterSettings
                {
                    Dpi = metrics.DpiX,
                    PrintableWidth = metrics.PrintableWidth,
                    PrintableHeight = metrics.PrintableHeight,
                    MonochromeDevice = _colorMode != ColorModes.Color,
                    ColorMode = _colorMode,
                    ScaleMode = _scaleMode,
                    ScalePercent = _scalePercent,
                    DpiCap = _renderDpi,
                });
            }

            return _frames.Render(side);
        }

        public void Dispose() => _frames?.Dispose();
    }
}
