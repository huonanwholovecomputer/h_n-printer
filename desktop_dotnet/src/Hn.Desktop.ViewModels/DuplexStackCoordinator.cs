using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Core.Duplex;
using Hn.Persistence;
using Hn.Printing;
using Hn.Raster;

namespace Hn.Desktop.ViewModels;

public enum StackRunPhase
{
    Empty,
    AwaitingFlip,
    Running,
    AwaitingPickup,
    Completed,
    Failed,
    Tainted,
    Busy,
}

public sealed record DuplexStackSnapshot(
    StackRunPhase Phase,
    string BatchId,
    int EntryCount,
    int TotalSheets,
    int PresentSheets,
    int TakenSheets,
    int Capacity,
    bool Pass2Inflight,
    bool SecondPassCompleted,
    bool LockHeld,
    string? Error,
    string? Message,
    int LastPass1Sides = 0,
    int LastPass2Sides = 0);

/// <summary>
/// 主窗口/StackWindow 可操作攒批编排（硬规矩 3；无 WPF）——复用 DuplexStack 状态机与落盘清单：
///   · 出纸槽独占：StartBatch/Resume 获取 stack-active.lock 并一直持有到「确认取走」Clear，第二实例/第二批次 Busy；
///   · 容量准入：新单逐单 stack.Admit（容量来自队列档案 StackCapacity，无档案 default 90；超 capacity 拒绝）；
///   · 第 1 趟不算完成：只 MarkPass1Done+保存清单+发 AwaitingFlip；SecondPassCompleted=false，ISprintSink 不收到 Printed/成功；
///   · 第 2 趟只由操作员显式 ContinuePass2Async 触发，无任何定时器/超时自动跳过（WarnAfterSec 只存档案，不跳过）；
///   · 整叠第 2 趟 sides = DuplexStack.BuildPlan().SecondPass（逐张/逐面，单面单背面空白占位也走第 2 趟）；
///     成功后 MarkPass2Done；中途失败 MarkPass2Partial（不能整叠重打）；启动前 MarkPass2Inflight（崩溃痕迹阻止自动续打）；
///   · 续打：ResumeAsync 只恢复清单并返回 AwaitingFlip/AwaitingPickup；pass2_inflight 或 tainted/pass1_failed 只回 Tainted/Failed，不自动打印；
///   · 取走对账：CollectAndReconcileAsync 只允许 SecondPassCompleted 后显式调用 → Reconcile() 数字、Clear 清单、释放锁，
///     这时才对每个绑定云端任务发一次 Printed（不提前 print_success）；无云端任务也发事件用于日志/测试。
/// </summary>
public sealed class DuplexStackCoordinator : IDisposable
{
    private readonly string _dataDirectory;
    private readonly string _stateDir;
    private readonly string _manifestPath;
    private readonly string _metaPath;
    private readonly IPrintSprintSink _sink;
    private readonly Func<PrintSprintJob, IPrintBackend>? _backendFactory;
    private readonly Func<PrintSprintJob, byte[]?>? _thumbnailFactory;

    private FileStream? _lock;
    private DuplexStack? _stack;
    private readonly Dictionary<int, PrintSprintJob> _meta = new();
    private bool _pass2DonePersisted;
    private bool _disposed;

    public DuplexStackCoordinator(
        string dataDirectory,
        IPrintSprintSink sink,
        string? stateDirectory = null,
        Func<PrintSprintJob, IPrintBackend>? backendFactory = null,
        Func<PrintSprintJob, byte[]?>? thumbnailFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _stateDir = Path.GetFullPath(string.IsNullOrWhiteSpace(stateDirectory) ? Path.Combine(_dataDirectory, "stack_state") : stateDirectory);
        _manifestPath = DuplexStackStore.ManifestPath(_stateDir);
        _metaPath = Path.Combine(_stateDir, "stack_jobs.json");
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _backendFactory = backendFactory;
        _thumbnailFactory = thumbnailFactory;
    }

    public string StateDirectory => _stateDir;
    public string ManifestPath => _manifestPath;
    public DuplexStack? Stack => _stack;
    public StackRunPhase Phase { get; private set; } = StackRunPhase.Empty;

    public DuplexStackSnapshot CurrentSnapshot => BuildSnapshot();

    private DuplexStackSnapshot BuildSnapshot(string? error = null) => new(
        Phase,
        _stack?.BatchId ?? "",
        _stack?.Count ?? 0,
        _stack?.TotalSheets ?? 0,
        _stack?.PresentSheetCount ?? 0,
        _stack?.TakenSheetCount ?? 0,
        _stack?.Capacity ?? 0,
        _stack?.Pass2InflightActive() ?? false,
        (_stack?.SecondPassCompleted ?? false) || _pass2DonePersisted,
        _lock is not null,
        error,
        null);

    public async Task<DuplexStackSnapshot> StartBatchAsync(IReadOnlyList<PrintSprintJob> jobs, PrintSafetyGate gate, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(jobs);
        if (jobs.Count == 0) return Fail(StackRunPhase.Failed, "没有可攒批的文件");
        if (_lock is not null || _stack is not null) return Fail(StackRunPhase.Busy, "当前已有活动纸叠，不能同时开启第二叠");
        if (File.Exists(_manifestPath))
        {
            var existing = DuplexStackStore.LoadManifestFile(_manifestPath);
            if (existing is not null && (existing.Count > 0 || existing.Pass2InflightActive())) return Fail(StackRunPhase.Busy, "存在未完成/未取走的纸叠，请先继续或由 StackWindow 处理；不自动覆盖。");
        }

        if (!TryAcquireLock()) return Fail(StackRunPhase.Busy, "另一打印流程/攒批正在占用出纸槽（stack-active.lock）");
        try
        {
            var printerName = gate.IsPhysical ? gate.PrinterName.Trim() : (string.IsNullOrWhiteSpace(jobs[0].PrinterName) ? "record-only" : jobs[0].PrinterName);
            if (gate.IsPhysical && !gate.PhysicalAllowed) throw new InvalidOperationException("真实出纸被安全闸门拒绝：必须显式确认并填写队列名");
            var profile = ReadProfile(gate.IsPhysical ? printerName : (string.IsNullOrWhiteSpace(jobs[0].PrinterName) ? "record-only" : jobs[0].PrinterName));
            var stack = new DuplexStack(
                DuplexStack.ClampCapacity(profile?.StackCapacity ?? DuplexStack.DefaultCapacity),
                DuplexStack.ClampWarnAfter(profile?.StackWarnAfterSec ?? DuplexStack.DefaultWarnAfterSec),
                printerName);
            stack.NewBatch();
            _pass2DonePersisted = false;
            foreach (var job in jobs)
            {
                if (job.Pages is null || job.Pages.Count == 0) return FailWithLock(StackRunPhase.Failed, $"任务没有页：{job.DisplayName}");
                var plans = BuildJobPlans(job);
                var sheets = DuplexStackPlans.SheetCountOfPlans(plans);
                var admission = stack.Admit(sheets);
                if (!admission.Ok)
                {
                    return FailWithLock(StackRunPhase.Failed, $"出纸槽容量准入拒绝：{job.DisplayName}（{sheets} 张；{admission.Message(stack)}；容量 {stack.Capacity} 已占 {stack.TotalSheets}，余 {stack.Remaining}）");
                }

                var entry = stack.AddEntry(
                    plans,
                    title: job.DisplayName,
                    pageCount: job.Pages.Max(),
                    pdf: job.StagedPath,
                    tabKey: job.CloudTaskId is null ? "local" : "cloud",
                    orderNumber: job.OrderNumber ?? "",
                    note: "");
                _meta[entry.Seq] = job;
            }

            _stack = stack;
            SaveAll();
            var pass1 = await RunPassAsync(stack, gate, pass: 1, cancellationToken).ConfigureAwait(false);
            foreach (var entry in stack.Entries.ToList()) stack.MarkPass1Done(entry.Seq);
            SaveAll();
            Phase = StackRunPhase.AwaitingFlip;
            var snapshot = BuildSnapshot();
            return snapshot with { LastPass1Sides = pass1.SidesSent };
        }
        catch (Exception exception) when (exception is PrintBackendException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or PdfRasterException)
        {
            return FailWithLock(StackRunPhase.Failed, "第 1 趟失败：" + exception.Message);
        }
    }

    /// <summary>向正在等待翻纸（AwaitingFlip）的活动纸叠追加新订单：先验容量，仅打印新增条目的第 1 趟，落盘后仍保持 AwaitingFlip。</summary>
    public async Task<DuplexStackSnapshot> AppendBatchAsync(IReadOnlyList<PrintSprintJob> jobs, PrintSafetyGate gate, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(jobs);
        if (jobs.Count == 0) return BuildSnapshot("没有可追加攒批的文件");
        if (_stack is null || _lock is null || Phase != StackRunPhase.AwaitingFlip)
        {
            return Fail(StackRunPhase.Busy, "当前纸叠不在可追加状态（必须处于等待翻纸状态才能追加新单）");
        }

        if (gate.IsPhysical && !gate.PhysicalAllowed)
        {
            return BuildSnapshot("真实出纸被安全闸门拒绝：必须显式确认并填写队列名");
        }

        var stack = _stack;
        var prepared = new List<(PrintSprintJob Job, List<DuplexStackFilePlan> Plans, int Sheets)>();
        var additionalSheets = 0;
        foreach (var job in jobs)
        {
            if (job.Pages is null || job.Pages.Count == 0) return BuildSnapshot($"追加任务没有页：{job.DisplayName}");
            var plans = BuildJobPlans(job);
            var sheets = DuplexStackPlans.SheetCountOfPlans(plans);
            additionalSheets += sheets;
            prepared.Add((job, plans, sheets));
        }

        var admission = stack.Admit(additionalSheets);
        if (!admission.Ok)
        {
            return BuildSnapshot($"出纸槽容量不足，无法追加（本次 {additionalSheets} 张；{admission.Message(stack)}；容量 {stack.Capacity} 已占 {stack.TotalSheets}，余 {stack.Remaining}）");
        }

        var addedSeqs = new HashSet<int>();
        foreach (var (job, plans, _) in prepared)
        {
            var entry = stack.AddEntry(
                plans,
                title: job.DisplayName,
                pageCount: job.Pages.Max(),
                pdf: job.StagedPath,
                tabKey: job.CloudTaskId is null ? "local" : "cloud",
                orderNumber: job.OrderNumber ?? "",
                note: "");
            _meta[entry.Seq] = job;
            addedSeqs.Add(entry.Seq);
        }

        SaveAll();
        try
        {
            var pass1 = await RunPassAsync(stack, gate, pass: 1, cancellationToken, onlyEntrySeqs: addedSeqs).ConfigureAwait(false);
            foreach (var seq in addedSeqs) stack.MarkPass1Done(seq);
            SaveAll();
            Phase = StackRunPhase.AwaitingFlip;
            return BuildSnapshot() with { LastPass1Sides = pass1.SidesSent, Message = $"已追加 {addedSeqs.Count} 单（+{additionalSheets} 张）至当前纸叠，等待整叠翻纸。" };
        }
        catch (Exception exception) when (exception is PrintBackendException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or PdfRasterException)
        {
            foreach (var seq in addedSeqs) stack.MarkPass1Failed(seq, exception.Message);
            stack.Taint("追加单第 1 趟失败：" + exception.Message);
            SaveAll();
            Phase = StackRunPhase.Tainted;
            return BuildSnapshot("追加单第 1 趟失败：" + exception.Message);
        }
    }

    /// <summary>操作员显式放弃整叠：清空清单、清 inflight、释放出纸槽锁，并对未完成的云端任务回报失败。</summary>
    public async Task<DuplexStackSnapshot> AbandonStackAsync(string reason = "操作员放弃整叠", CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var stack = _stack;
        var jobs = _meta.Values.ToList();
        if (stack is not null)
        {
            stack.Abandon();
            SaveAll(forceEmpty: true);
        }
        else if (File.Exists(_manifestPath))
        {
            try { File.Delete(_manifestPath); } catch (IOException) { }
        }

        ReleaseLock();
        _stack = null;
        _meta.Clear();
        _pass2DonePersisted = false;
        Phase = StackRunPhase.Empty;
        try { if (File.Exists(_metaPath)) File.Delete(_metaPath); } catch (IOException) { }

        foreach (var job in jobs)
        {
            var snapshot = new PrintSprintSnapshot(PrintJobPhase.Failed, job.Id, job.DisplayName, true, false, false, reason, null, 0, 0, null, null);
            await NotifyAsync(new PrintSprintEvent(PrintSprintEventKind.Failed, job, snapshot, Error: reason), cancellationToken).ConfigureAwait(false);
        }

        return BuildSnapshot() with { Message = $"整叠已放弃并清空（{jobs.Count} 单）：{reason}" };
    }

    private static List<DuplexStackFilePlan> BuildJobPlans(PrintSprintJob job)
    {
        var copies = Math.Max(1, job.Copies);
        var duplex = job.Mode != PrintSequenceMode.Simplex && job.Pages.Count > 1;
        var plans = new List<DuplexStackFilePlan>(copies);
        for (var i = 0; i < copies; i++)
        {
            plans.Add(new DuplexStackFilePlan
            {
                Label = copies > 1 ? $"{job.DisplayName} (第{i + 1}份)" : job.DisplayName,
                Pages = job.Pages.ToList(),
                Duplex = duplex,
                SecondRotate = null,
                FilePages = job.Pages.ToList(),
            });
        }

        return plans;
    }

    /// <summary>崩溃/重启续打：只加载清单+拿回出纸槽锁并返回等待操作员状态；绝不在本方法内发第 2 趟。</summary>
    public DuplexStackSnapshot Resume()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lock is not null) return BuildSnapshot();
        if (!File.Exists(_manifestPath)) return Fail(StackRunPhase.Empty, "没有可续打的攒批清单");
        var stack = DuplexStackStore.LoadManifestFile(_manifestPath);
        if (stack is null || stack.Count == 0) return Fail(StackRunPhase.Empty, "攒批清单为空或已损坏");
        _stack = stack;
        _meta.Clear();
        LoadMeta();
        if (stack.Pass2InflightActive())
        {
            Phase = StackRunPhase.Tainted;
            return BuildSnapshot("上次第 2 趟可能只打了一半（pass2_inflight）：绝不可自动续打/整叠重打；纸叠保留待人工处理。");
        }

        if (stack.SecondPassCompleted || _pass2DonePersisted)
        {
            Phase = StackRunPhase.AwaitingPickup;
            if (!TryAcquireLock()) { _stack = null; return Fail(StackRunPhase.Busy, "出纸槽锁被其他流程占用"); }
            return BuildSnapshot();
        }

        if (stack.Tainted || stack.Entries.Any(entry => entry.State == DuplexStack.StateFailed || entry.State == DuplexStack.StatePrinting))
        {
            Phase = StackRunPhase.Tainted;
            return BuildSnapshot("纸叠存疑/第 1 趟未正常完成：" + (string.IsNullOrWhiteSpace(stack.TaintReason) ? "第 1 趟状态未知" : stack.TaintReason) + "；不自动续打。");
        }

        if (!TryAcquireLock()) { _stack = null; return Fail(StackRunPhase.Busy, "出纸槽锁被其他流程占用"); }
        Phase = StackRunPhase.AwaitingFlip;
        return BuildSnapshot();
    }

    /// <summary>仅操作员显式点击：整叠第 2 趟；无定时器、无超时自动跳过；成功只 MarkPass2Done（仍需显式取走对账）。</summary>
    public async Task<DuplexStackSnapshot> ContinuePass2Async(PrintSafetyGate gate, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_stack is not null && Phase == StackRunPhase.Tainted) return BuildSnapshot("纸叠存疑/第 2 趟只打了一半：不自动续打；等待人工处理。");
        if (_stack is null || _lock is null) return Fail(StackRunPhase.Failed, "当前没有活动的已入叠纸叠");
        if (Phase != StackRunPhase.AwaitingFlip) return BuildSnapshot();
        if (gate.IsPhysical && !gate.PhysicalAllowed) return Fail(StackRunPhase.Failed, "真实出纸被安全闸门拒绝：必须显式确认并填写队列名");
        var stack = _stack;
        Phase = StackRunPhase.Running;
        stack.MarkPass2Inflight();
        SaveAll();
        try
        {
            var pass2 = await RunPassAsync(stack, gate, pass: 2, cancellationToken).ConfigureAwait(false);
            stack.MarkPass2Done();
            _pass2DonePersisted = true;
            SaveAll();
            Phase = StackRunPhase.AwaitingPickup;
            return BuildSnapshot() with { LastPass2Sides = pass2.SidesSent };
        }
        catch (Exception exception) when (exception is PrintBackendException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or PdfRasterException)
        {
            stack.MarkPass2Partial("整叠第 2 趟失败：" + exception.Message);
            _pass2DonePersisted = false;
            SaveAll();
            Phase = StackRunPhase.Tainted;
            return BuildSnapshot("整叠第 2 趟失败/可能已出部分纸：已标 partial，不可整叠重打；等待人工处理。");
        }
    }

    /// <summary>仅操作员确认取走整叠后：Reconcile 数字 → Clear 清单 → 释放出纸槽锁 → 这时才向绑定云端任务通知完成（不提前 print_success）。</summary>
    public async Task<DuplexStackSnapshot> CollectAndReconcileAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_stack is null || Phase != StackRunPhase.AwaitingPickup || !(_stack.SecondPassCompleted || _pass2DonePersisted) || _lock is null)
        {
            return Fail(StackRunPhase.Failed, "尚未完成整叠第 2 趟或当前没有活动纸叠，不能确认取走");
        }

        var stack = _stack;
        var reconcile = stack.Reconcile();
        var jobs = _meta.Values.ToList();
        stack.Clear();
        SaveAll(forceEmpty: true);
        ReleaseLock();
        _stack = null;
        _meta.Clear();
        Phase = StackRunPhase.Completed;
        try { if (File.Exists(_metaPath)) File.Delete(_metaPath); } catch (IOException) { }
        foreach (var job in jobs)
        {
            byte[]? thumbnail = null;
            try { thumbnail = _thumbnailFactory?.Invoke(job); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or PdfRasterException) { }
            var snapshot = new PrintSprintSnapshot(PrintJobPhase.Completed, job.Id, job.DisplayName, true, false, false, null, null, job.Pages.Count, 0, null, null);
            var duplexOn = job.Mode != PrintSequenceMode.Simplex && job.Pages.Count > 1;
            var plan = new PrintSequencePlan
            {
                Mode = duplexOn ? "manual" : "simplex",
                SingleJob = new PrintJobSpec { PrinterName = job.PrinterName, Duplex = duplexOn ? "on" : "off", Copies = job.Copies },
            };
            await NotifyAsync(new PrintSprintEvent(PrintSprintEventKind.Printed, job, snapshot, Plan: plan, ThumbnailPng: thumbnail), cancellationToken).ConfigureAwait(false);
        }

        return BuildSnapshot() with { Message = $"取走对账完成：{reconcile.EntryCount} 单，原始 {reconcile.OriginalSheets} 张，已取走 {reconcile.TakenSheets} 张，在叠 {reconcile.PresentSheets} 张；清单已清空。" };
    }

    private sealed record PassRun(int SidesSent);

    private async Task<PassRun> RunPassAsync(
        DuplexStack stack,
        PrintSafetyGate gate,
        int pass,
        CancellationToken cancellationToken,
        IReadOnlySet<int>? onlyEntrySeqs = null)
    {
        var printerName = gate.IsPhysical ? gate.PrinterName.Trim() : (string.IsNullOrWhiteSpace(stack.PrinterName) ? "record-only" : stack.PrinterName);
        PrintPlan plan;
        if (onlyEntrySeqs is { Count: > 0 } && pass == 1)
        {
            var subsetPlans = new List<FilePlan>();
            var offset = 0;
            foreach (var entry in stack.Entries)
            {
                if (onlyEntrySeqs.Contains(entry.Seq) && !string.Equals(entry.State, DuplexStack.StateFailed, StringComparison.Ordinal))
                {
                    foreach (var fp in entry.ActivePlans())
                    {
                        var pages = (fp.Pages ?? new List<int>()).Select(p => offset + p).ToList();
                        if (pages.Count > 0)
                        {
                            subsetPlans.Add(new FilePlan(fp.Label ?? string.Empty, pages, fp.Duplex, fp.SecondRotate));
                        }
                    }
                }

                offset += Math.Max(0, entry.PageCount);
            }

            plan = ManualDuplexPlanner.PlanPasses(
                subsetPlans,
                copies: 1,
                first: DuplexStack.NormalizeFirst(stack.First),
                reverseSecond: stack.ReverseSecond,
                secondRotate180: stack.Rotate is null || stack.Rotate.Value);
        }
        else
        {
            plan = stack.BuildPlan();
        }

        var slots = pass == 1 ? plan.FirstPass : plan.SecondPass;
        var sides = slots.Select(slot => MakeSide(slot, pass)).ToList();
        var spec = new PrintJobSpec
        {
            JobName = $"HN|stack batch {stack.BatchId} pass {pass}",
            PrinterName = printerName,
            Duplex = "off",
            Copies = 1,
            Monochrome = true,
            SplitAllowed = false,
            ChunkPauseMs = 400,
            DrainTimeoutSeconds = 180,
        };
        IPrintBackend backend = gate.IsPhysical
            ? WinGdiPrintBackend.CreateReal()
            : (_backendFactory?.Invoke(_meta.Values.FirstOrDefault() ?? new PrintSprintJob()) ?? new RecordOnlyBackend());
        if (backend is WinGdiPrintBackend && !gate.PhysicalAllowed)
        {
            backend.Dispose();
            throw new InvalidOperationException("WinGdi 后端被安全闸门拒绝");
        }

        StackFrameRenderer? renderer = null;
        if (backend is WinGdiPrintBackend real)
        {
            renderer = new StackFrameRenderer(real, BuildPageRanges(stack));
        }

        try
        {
            Func<PrintSide, RenderedPrintFrame?>? frameProvider = renderer is null ? null : side => renderer.GetFrame(side);
            using var worker = PrintWorker.ForSinglePass(backend, spec, sides, frameProvider);
            var result = await Task.Run(() => worker.Run(cancellationToken), cancellationToken).ConfigureAwait(false);
            if (gate.IsPhysical)
            {
                var drain = backend.WaitChunkDrained(new PrintChunkPlan(0, 1, 0, sides.Count), spec, CancellationToken.None);
                if (!drain.Drained && !drain.Timeout && !drain.Unknown) throw new PrintBackendException(PrintErrorCodes.PrinterUnhealthyMarker, "整叠排空停止：" + drain.Stopped);
            }

            return new PassRun(result.PagesSent);
        }
        finally
        {
            renderer?.Dispose();
            backend.Dispose();
        }
    }

    private List<StackEntryPageRange> BuildPageRanges(DuplexStack stack)
    {
        var ranges = new List<StackEntryPageRange>(stack.Entries.Count);
        var offset = 0;
        foreach (var entry in stack.Entries)
        {
            var count = Math.Max(0, entry.PageCount);
            var pdfPath = _meta.TryGetValue(entry.Seq, out var job) && !string.IsNullOrWhiteSpace(job.StagedPath)
                ? job.StagedPath
                : entry.Pdf;
            ranges.Add(new StackEntryPageRange(entry.Seq, offset, count, pdfPath ?? ""));
            offset += count;
        }

        return ranges;
    }

    private sealed record StackEntryPageRange(int Seq, int Offset, int PageCount, string PdfPath);

    private static PrintSide MakeSide(PassSlot slot, int pass) => new()
    {
        PageNumber = slot.Page,
        SheetIndex = slot.SheetIndex,
        Pass = pass,
        Rotation = pass == 2 && slot.Rotate ? PrintRotation.Rotate180 : PrintRotation.None,
        Label = slot.Label,
        Monochrome = true,
    };

    private PrinterProfile? ReadProfile(string printerName)
    {
        var read = PrinterProfileStore.ReadFile(PrinterProfileStore.ProfilesPathFor(Path.Combine(_dataDirectory, "print_config.json")));
        return read.Healthy && read.Profiles.TryGetValue(printerName, out var profile) ? profile : null;
    }

    private bool TryAcquireLock()
    {
        if (_lock is not null) return true;
        try
        {
            Directory.CreateDirectory(_stateDir);
            _lock = new FileStream(Path.Combine(_stateDir, "stack-active.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private void ReleaseLock()
    {
        try { _lock?.Dispose(); } catch (IOException) { }
        _lock = null;
    }

    private void SaveAll(bool forceEmpty = false)
    {
        if (_stack is null) return;
        Directory.CreateDirectory(_stateDir);
        DuplexStackStore.SaveManifestFile(_manifestPath, _stack);
        var meta = new JsonObject();
        if (!forceEmpty)
        {
            foreach (var (seq, job) in _meta) meta[seq.ToString(System.Globalization.CultureInfo.InvariantCulture)] = JsonSerializer.SerializeToNode(job);
            meta["__state"] = new JsonObject { ["pass2_completed"] = _pass2DonePersisted };
        }

        var tmp = _metaPath + ".tmp";
        File.WriteAllText(tmp, meta.ToJsonString(), new System.Text.UTF8Encoding(false));
        File.Move(tmp, _metaPath, overwrite: true);
    }

    private void LoadMeta()
    {
        _meta.Clear();
        _pass2DonePersisted = false;
        if (!File.Exists(_metaPath)) return;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(_metaPath)) is JsonObject root)
            {
                foreach (var pair in root)
                {
                    if (pair.Key == "__state" && pair.Value is JsonObject state
                        && state["pass2_completed"] is JsonValue completed && completed.TryGetValue<bool>(out var done))
                    {
                        _pass2DonePersisted = done;
                        continue;
                    }

                    if (int.TryParse(pair.Key, out var seq) && pair.Value is JsonNode node && JsonSerializer.Deserialize<PrintSprintJob>(node.ToJsonString()) is { } job)
                    {
                        _meta[seq] = job;
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException) { }
    }

    private DuplexStackSnapshot Fail(StackRunPhase phase, string error)
    {
        Phase = phase;
        return BuildSnapshot(error);
    }

    private DuplexStackSnapshot FailWithLock(StackRunPhase phase, string error)
    {
        Phase = phase;
        ReleaseLock();
        return BuildSnapshot(error);
    }

    private async Task NotifyAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken)
    {
        try { await _sink.HandleAsync(printEvent, cancellationToken).ConfigureAwait(false); } catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Phase == StackRunPhase.Running)
        {
            try { _stack?.MarkPass2Partial("进程退出时第 2 趟未完成"); SaveAll(); } catch (Exception exception) when (exception is IOException or InvalidOperationException) { }
        }

        ReleaseLock();
    }

    private sealed class StackFrameRenderer : IDisposable
    {
        private readonly WinGdiPrintBackend _backend;
        private readonly List<StackEntryPageRange> _ranges;
        private readonly Dictionary<int, RasterFrameSource> _frames = new();
        private int _dpi;

        public StackFrameRenderer(WinGdiPrintBackend backend, List<StackEntryPageRange> ranges)
        {
            _backend = backend;
            _ranges = ranges;
        }

        public RenderedPrintFrame? GetFrame(PrintSide side)
        {
            if (side.BlankPlaceholder || side.PageNumber is not int globalPage) return null;
            if (_dpi <= 0)
            {
                var metrics = _backend.DeviceMetrics ?? throw new PrintBackendException(PrintErrorCodes.RenderFailed, "设备度量在 BeginJob 之后仍不可用");
                if (metrics.DpiX != metrics.DpiY) throw new PrintBackendException(PrintErrorCodes.RenderFailed, "设备 X/Y DPI 不一致");
                _dpi = metrics.DpiX;
            }

            var match = _ranges.FirstOrDefault(r => globalPage > r.Offset && globalPage <= r.Offset + r.PageCount);
            if (match is null || string.IsNullOrWhiteSpace(match.PdfPath))
            {
                throw new PrintBackendException(PrintErrorCodes.RenderFailed, $"攒批缺少文件 PDF（label={side.Label}, globalPage={globalPage}）");
            }

            if (!_frames.TryGetValue(match.Seq, out var frames))
            {
                var metrics = _backend.DeviceMetrics!;
                frames = new RasterFrameSource(match.PdfPath, new PrintRasterSettings { Dpi = _dpi, PrintableWidth = metrics.PrintableWidth, PrintableHeight = metrics.PrintableHeight, MonochromeDevice = true });
                _frames[match.Seq] = frames;
            }

            var localSide = side with { PageNumber = globalPage - match.Offset };
            return frames.Render(localSide);
        }

        public void Dispose()
        {
            foreach (var frame in _frames.Values) frame.Dispose();
            _frames.Clear();
        }
    }
}
