using Hn.Core.Interaction;
using Hn.Persistence;
using Hn.Printing;
using Hn.Printing.ManualDuplex;

namespace Hn.Desktop.ViewModels;

public enum PrintWorkerPhase
{
    Idle,
    Running,
    AwaitingOperator,
    ReadyForPass2,
    Completed,
    Skipped,
    Failed,
}

/// <summary>给界面/自检读的一帧纯数据快照（无 WPF 控件依赖）。</summary>
public sealed record PrintWorkerSnapshot(
    PrintWorkerPhase Phase,
    bool IsManualDuplex,
    DuplexSessionMode SessionMode,
    bool ContinueEnabled,
    bool Continued,
    bool Skipped,
    string? LastError,
    PrintJobRunResult? LastResult);

/// <summary>
/// 无 WPF 的打印 worker 控制器（P1-02d 接线层，暂不开启真机默认路径）：
///   · 手动双面：Run 只发第 1 趟并进入「等待操作员」，Continue 仅由显式点击调用且成功才会进入 ReadyForPass2，
///     RunPass2 只在 Continue 成功后发送；Skip 交补救台账，不进 Pass2；异常原样上抛并记 Failed；
///   · 单趟：Run 调用 ChunkedPrintOrchestrator，一次执行；
///   · LoadQueueResume 只读 PrintQueueStore.BuildResumeView（补救未结/resume=false/缺路径整批阻断），绝不自动续打；
///   · 不做真实打印机选择、不读写 %APPDATA%、不启用出纸。
/// </summary>
public sealed class PrintWorker : IDisposable
{
    private readonly IPrintBackend _backend;
    private readonly ManualDuplexPrintController? _manual;
    private readonly PrintJobSpec? _singleJob;
    private readonly IReadOnlyList<PrintSide>? _singleSides;
    private readonly Func<PrintSide, RenderedPrintFrame?>? _frameProvider;
    private readonly PrintChunkHooks? _hooks;
    private bool _singleRan;
    private bool _disposed;
    private PrintWorkerPhase _phase = PrintWorkerPhase.Idle;
    private PrintJobRunResult? _lastResult;
    private string? _lastError;

    private PrintWorker(
        IPrintBackend backend,
        ManualDuplexPrintController? manual,
        PrintJobSpec? singleJob,
        IReadOnlyList<PrintSide>? singleSides,
        Func<PrintSide, RenderedPrintFrame?>? frameProvider,
        PrintChunkHooks? hooks = null)
    {
        _backend = backend;
        _manual = manual;
        _singleJob = singleJob;
        _singleSides = singleSides;
        _frameProvider = frameProvider;
        _hooks = hooks;
    }

    public static PrintWorker ForManualDuplex(
        IPrintBackend backend,
        ManualDuplexSession session,
        ManualDuplexJobPlan plan,
        IManualDuplexOutcomeSink? outcomeSink = null,
        Func<PrintSide, RenderedPrintFrame?>? frameProvider = null,
        PrintChunkHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        var controller = new ManualDuplexPrintController(backend, session, plan, outcomeSink, frameProvider, hooks);
        return new PrintWorker(backend, controller, null, null, frameProvider, hooks);
    }

    public static PrintWorker ForSinglePass(
        IPrintBackend backend,
        PrintJobSpec job,
        IReadOnlyList<PrintSide> sides,
        Func<PrintSide, RenderedPrintFrame?>? frameProvider = null,
        PrintChunkHooks? hooks = null)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(sides);
        return new PrintWorker(backend, null, job, sides, frameProvider, hooks);
    }

    public bool IsManualDuplex => _manual is not null;

    public PrintWorkerSnapshot Snapshot
    {
        get
        {
            var sessionMode = _manual?.Session.Mode ?? DuplexSessionMode.Idle;
            return new PrintWorkerSnapshot(
                _phase,
                IsManualDuplex,
                sessionMode,
                _manual is not null && _manual.Session.ContinueEnabled && !_manual.Continued && !_manual.Skipped,
                _manual?.Continued ?? false,
                _manual?.Skipped ?? false,
                _lastError,
                _lastResult);
        }
    }

    /// <summary>手动模式只执行第 1 趟并停在等待操作员；单趟模式执行唯一的一趟。</summary>
    public PrintJobRunResult Run(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_manual is null)
        {
            if (_singleRan)
            {
                throw new InvalidOperationException("单趟 PrintWorker 已运行，不能重复发送");
            }

            _singleRan = true;
            _phase = PrintWorkerPhase.Running;
            try
            {
                var result = ChunkedPrintOrchestrator.Execute(_backend, _singleJob!, _singleSides!, _frameProvider, cancellationToken, _hooks);
                _lastResult = result;
                _phase = PrintWorkerPhase.Completed;
                return result;
            }
            catch (Exception exception)
            {
                _lastError = exception.Message;
                _phase = PrintWorkerPhase.Failed;
                throw;
            }
        }

        _phase = PrintWorkerPhase.Running;
        try
        {
            var result = _manual.RunPass1(cancellationToken);
            _lastResult = result;
            _phase = PrintWorkerPhase.AwaitingOperator;
            return result;
        }
        catch (Exception exception)
        {
            _lastError = exception.Message;
            _phase = PrintWorkerPhase.Failed;
            throw;
        }
    }

    /// <summary>操作员显式点击「继续第 2 趟」；不发第 2 趟，仅通过闸门并切到 ReadyForPass2。</summary>
    public bool Continue()
    {
        ThrowIfDisposed();
        if (_manual is null || !_manual.Continue())
        {
            return false;
        }

        _phase = PrintWorkerPhase.ReadyForPass2;
        return true;
    }

    public PrintJobRunResult RunPass2(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_manual is null)
        {
            throw new InvalidOperationException("单趟 PrintWorker 没有第 2 趟");
        }

        if (!_manual.Continued)
        {
            throw new InvalidOperationException("第 2 趟只能在操作员点击 Continue 成功后发送");
        }

        _phase = PrintWorkerPhase.Running;
        try
        {
            var result = _manual.RunPass2(cancellationToken);
            _lastResult = result;
            _phase = PrintWorkerPhase.Completed;
            return result;
        }
        catch (Exception exception)
        {
            _lastError = exception.Message;
            _phase = PrintWorkerPhase.Failed;
            throw;
        }
    }

    public void Skip()
    {
        ThrowIfDisposed();
        if (_manual is null)
        {
            return;
        }

        _manual.Skip();
        _phase = PrintWorkerPhase.Skipped;
    }

    /// <summary>只读查询队列续打视图；不自动发作业、不改文件。</summary>
    public static IReadOnlyList<PrintQueueBatchResumeState> LoadQueueResume(string configPath) =>
        PrintQueueStore.BuildResumeView(PrintQueueStore.Read(configPath));

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(PrintWorker));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _manual?.Dispose();
        _backend.Dispose();
    }
}
