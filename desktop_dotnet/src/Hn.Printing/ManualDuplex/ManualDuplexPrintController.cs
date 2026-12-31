using Hn.Core.Interaction;

namespace Hn.Printing.ManualDuplex;

/// <summary>一趟的打印作业与逐面序列（由调用方的页序计划/渲染器生成）。</summary>
public sealed record ManualDuplexPassJob(PrintJobSpec Job, IReadOnlyList<PrintSide> Sides);

/// <summary>手动双面两趟参数（EstimateSeconds=0 表示没有预估：按口径当刻可点，不设闸门）。</summary>
public sealed record ManualDuplexJobPlan(
    ManualDuplexPassJob Pass1,
    ManualDuplexPassJob Pass2,
    double EstimateSeconds = 0.0,
    double? GateRatio = null,
    double GateExtra = 0.0,
    int Sheets = 0,
    int FlipTimeoutSeconds = FlipGate.DefaultFlipTimeoutSeconds);

public sealed record ManualDuplexRunOutcome(
    PrintJobRunResult Pass1,
    PrintJobRunResult? Pass2,
    bool Continued,
    bool Skipped,
    bool Pass1OutputWaitInterrupted);

/// <summary>
/// 手动双面「Worker 侧」控制器（P1-02d）：把 <see cref="ManualDuplexSession"/>/<see cref="FlipGate"/>
/// 的交互语义接到 <see cref="ChunkedPrintOrchestrator"/> 与 <see cref="IPrintBackend"/>，不碰 WPF/Qt：
///   · <see cref="RunPass1"/> 先 Announce（Core 内先归零时钟再算闸门）→ 打第 1 趟 → SetFlippable（只起倒计时，不解锁）；
///   · 随后在后台启动「等第 1 趟真的出完纸」的 <see cref="IPrintBackend.WaitChunkDrained"/>；该等待可被操作员点击取消；
///   · 到点只把 <see cref="ManualDuplexSession.ContinueEnabled"/> 变 true，**绝不会自动发第 2 趟**；
///   · <see cref="Continue"/> 只在操作员点击且闸门放行时成功：那一刻 = 第 1 趟结束（冻结计时）并打断等待；
///   · 第 2 趟必须由调用方在点击成功后显式 <see cref="RunPass2"/>；跳过（<see cref="Skip"/>）只标记 Skipped，不计失败；
///   · 任一趟的 <see cref="PrintBackendException"/>（含硬红线/部分出纸）原样上抛，不重试、不降级、不继续第 2 趟。
/// </summary>
public sealed class ManualDuplexPrintController : IDisposable
{
    private readonly IPrintBackend _backend;
    private readonly ManualDuplexSession _session;
    private readonly ManualDuplexJobPlan _plan;
    private readonly IManualDuplexOutcomeSink? _outcomeSink;
    private readonly Func<PrintSide, RenderedPrintFrame?>? _frameProvider;
    private readonly PrintChunkHooks? _hooks;
    private CancellationTokenSource? _outputWaitCts;
    private Task<DrainResult?>? _outputWaitTask;
    private PrintJobRunResult? _pass1Result;
    private bool _pass1Started;
    private bool _continued;
    private bool _skipped;
    private bool _pass1OutputWaitInterrupted;
    private bool _disposed;

    public ManualDuplexPrintController(
        IPrintBackend backend,
        ManualDuplexSession session,
        ManualDuplexJobPlan plan,
        IManualDuplexOutcomeSink? outcomeSink = null,
        Func<PrintSide, RenderedPrintFrame?>? frameProvider = null,
        PrintChunkHooks? hooks = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _plan = plan ?? throw new ArgumentNullException(nameof(plan));
        if (plan.Pass1 is null || plan.Pass2 is null)
        {
            throw new ArgumentException("两趟作业都必须提供", nameof(plan));
        }

        _outcomeSink = outcomeSink;
        _frameProvider = frameProvider;
        _hooks = hooks;
    }

    public ManualDuplexSession Session => _session;

    public bool Continued => _continued;

    public bool Skipped => _skipped;

    /// <summary>点击 Continue 时第 1 趟输出等待任务是否仍在进行（true = 被点击打断）。</summary>
    public bool Pass1OutputWaitInterrupted => _pass1OutputWaitInterrupted;

    /// <summary>后台等待第 1 趟输出的任务（RecordOnly 立即完成；真实后端可能阻塞到排空或被点击取消）。</summary>
    public Task<DrainResult?> Pass1OutputWaitTask => _outputWaitTask ?? Task.FromResult<DrainResult?>(null);

    /// <summary>开始并同步执行第 1 趟；成功返回后自动进入 Flip 态并启动可打断的输出等待。</summary>
    public PrintJobRunResult RunPass1(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_pass1Started)
        {
            throw new InvalidOperationException("第 1 趟已经运行过，不能重复提交");
        }

        _pass1Started = true;
        _session.Announce(_plan.EstimateSeconds, _plan.GateRatio, _plan.GateExtra, _plan.Sheets);
        try
        {
            _pass1Result = ChunkedPrintOrchestrator.Execute(_backend, _plan.Pass1.Job, _plan.Pass1.Sides, _frameProvider, cancellationToken, _hooks);
        }
        catch (Exception exception)
        {
            _session.Finish();
            NotifyOutcome(ManualDuplexOutcomeKind.Pass1Failed, null, exception);
            throw;
        }

        _session.SetFlippable(_plan.FlipTimeoutSeconds);
        StartPass1OutputWait();
        return _pass1Result;
    }

    /// <summary>操作员点击「▶ 继续打第 2 趟」：被闸门/双击保护/状态挡住返回 false；成功则冻结第 1 趟并打断输出等待。</summary>
    public bool Continue()
    {
        ThrowIfDisposed();
        if (_skipped || !_pass1Started)
        {
            return false;
        }

        if (!_session.TryContinue())
        {
            return false;
        }

        _continued = true;
        _pass1OutputWaitInterrupted = _outputWaitTask is { IsCompleted: false };
        CancelOutputWait();
        return true;
    }

    /// <summary>在第 2 趟尚未发送时可跳过/关闭：半成品交给补救台账，不计失败，也不发第 2 趟。</summary>
    public void Skip()
    {
        if (_skipped || _continued)
        {
            return;
        }

        _skipped = true;
        CancelOutputWait();
        _session.Skip();
        NotifyOutcome(ManualDuplexOutcomeKind.Skipped, null, null);
    }

    /// <summary>操作员点击并立即执行第 2 趟的便捷入口；Continue 失败时返回 null（不发第 2 趟）。</summary>
    public PrintJobRunResult? ContinueAndRunPass2(CancellationToken cancellationToken = default)
    {
        return Continue() ? RunPass2(cancellationToken) : null;
    }

    /// <summary>显式执行第 2 趟（只有 Continue 成功后才允许）；结束调用 session.Finish。</summary>
    public PrintJobRunResult RunPass2(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (!_continued)
        {
            throw new InvalidOperationException("第 2 趟只能在操作员点击 Continue 成功后发送");
        }

        if (_session.Mode != DuplexSessionMode.Pass2)
        {
            throw new InvalidOperationException($"会话不在 Pass2 态（当前 {_session.Mode}）");
        }

        try
        {
            var result = ChunkedPrintOrchestrator.Execute(_backend, _plan.Pass2.Job, _plan.Pass2.Sides, _frameProvider, cancellationToken, _hooks);
            _session.Finish();
            NotifyOutcome(ManualDuplexOutcomeKind.Completed, result, null);
            return result;
        }
        catch (Exception exception)
        {
            _session.Finish();
            NotifyOutcome(ManualDuplexOutcomeKind.Pass2Failed, null, exception);
            throw;
        }
    }

    private void NotifyOutcome(ManualDuplexOutcomeKind kind, PrintJobRunResult? pass2Result, Exception? exception)
    {
        if (_outcomeSink is null)
        {
            return;
        }

        try
        {
            _outcomeSink.OnOutcome(new ManualDuplexOutcomeEvent(kind, _plan, _pass1Result, pass2Result, exception));
        }
        catch (Exception)
        {
            // 观察者（台账/日志）失败不得中断已发生的打印流程或覆盖原始打印异常。
        }
    }

    /// <summary>等待第 1 趟输出排空任务（不阻塞操作员点击；测试/日志可观察）。</summary>
    public async Task<DrainResult?> WaitPass1OutputAsync()
    {
        var task = _outputWaitTask;
        if (task is null)
        {
            return null;
        }

        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private void StartPass1OutputWait()
    {
        var pass1Result = _pass1Result!;
        if (pass1Result.Chunks.Count == 0)
        {
            return;
        }

        var lastChunk = pass1Result.Chunks[^1];
        _outputWaitCts = new CancellationTokenSource();
        var token = _outputWaitCts.Token;
        var job = _plan.Pass1.Job;
        // RecordOnly 不发纸、无 spool：作业已经 EndJob，不能再调后端 WaitChunkDrained（RecordOnlyBackend 只允许块间调用）。
        // 直接返回已排空；真实后端才需要后台轮询，避免无谓线程。
        if (_backend.RecordOnly)
        {
            _outputWaitTask = Task.FromResult<DrainResult?>(DrainResult.DrainedNow());
            return;
        }

        _outputWaitTask = Task.Run(() =>
        {
            try
            {
                return _backend.WaitChunkDrained(lastChunk, job, token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        });
    }

    private void CancelOutputWait()
    {
        var cts = _outputWaitCts;
        if (cts is null || cts.IsCancellationRequested)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放：视为已经打断
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(ManualDuplexPrintController));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelOutputWait();
        _outputWaitCts?.Dispose();
        _outputWaitCts = null;
    }
}
