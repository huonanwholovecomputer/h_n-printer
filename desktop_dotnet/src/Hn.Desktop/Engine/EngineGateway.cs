using Hn.Engine.Client;
using Hn.Raster;

namespace Hn.Desktop.Engine;

/// <summary>
/// 界面侧唯一引擎入口（P1-01b 起完全进程内）：7 个只读 op 全部由 C# 实现，不再 spawn Python。
///
///   · ping / plan.duplex / sheets.count / price.calc / stack.inspect / queue.inspect → <see cref="InProcessEngine"/>；
///   · pdf.inspect → <see cref="PdfInspectService"/>（原生 pdfium.dll）；
///   · <see cref="CreateForMissingEngineForTest"/> 保留为"后端不可用"故障注入（自检 #12），不代表真实依赖。
///
/// 本类不写盘、不打印、不重试；解耦后仍沿用 Engine.Client 契约 DTO（P1-05 再迁 Hn.Contracts 并移出发布依赖）。
/// </summary>
public sealed class EngineGateway : IDisposable
{
    private readonly PdfInspectService _inspectService = new();
    private readonly string? _faultCode;
    private readonly string? _faultMessage;

    private EngineGateway(string? faultCode = null, string? faultMessage = null)
    {
        _faultCode = faultCode;
        _faultMessage = faultMessage;
    }

    /// <summary>累计缓存命中（≤ 请求条数；界面日志/自检用）。</summary>
    public int InspectCacheHits => _inspectService.CacheHits;

    /// <summary>累计缓存未命中。</summary>
    public int InspectCacheMisses => _inspectService.CacheMisses;

    /// <summary>当前缓存条目数。</summary>
    public int InspectCacheCount => _inspectService.CacheCount;

    /// <summary>清空页数缓存（文件批量替换/诊断用）。</summary>
    public void ClearInspectCache() => _inspectService.ClearCache();

    /// <summary>进程内引擎（C#）工厂。保留签名以免调用方改动；不再解析 Python/仓库根。</summary>
    public static EngineGateway CreateDefault() => new();

    /// <summary>故障注入：模拟"引擎后端不可用"（自检 #12 验证 UI 人话错误不崩不挂死）。</summary>
    public static EngineGateway CreateForMissingEngineForTest() =>
        new(EngineErrorCode.EngineNotFound, "模拟：进程内引擎后端不可用（自检 #12）");

    private void ThrowIfFault()
    {
        if (_faultCode is not null)
        {
            throw new EngineException(_faultCode, _faultMessage ?? _faultCode);
        }
    }

    private Task<T> RunSync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        try
        {
            ThrowIfFault();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(action());
        }
        catch (OperationCanceledException)
        {
            return Task.FromCanceled<T>(cancellationToken);
        }
        catch (Exception exception)
        {
            return Task.FromException<T>(exception);
        }
    }

    /// <summary><c>ping</c> 握手（进程内能力自述）。</summary>
    public Task<EnginePingResult> PingAsync(CancellationToken cancellationToken = default) =>
        RunSync(InProcessEngine.Ping, cancellationToken);

    /// <summary><c>plan.duplex</c> 两趟页序规划（只读；页序唯一来源 Hn.Core.ManualDuplexPlanner）。</summary>
    public Task<PlanDuplexResult> PlanAsync(PlanDuplexRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunSync(() => InProcessEngine.PlanDuplex(request), cancellationToken);
    }

    /// <summary><c>sheets.count</c> 纸张/计费单元计数（Hn.Core.ManualDuplexPlanner.ChargeUnits）。</summary>
    public Task<SheetsCountResult> CountSheetsAsync(SheetsCountRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunSync(() => InProcessEngine.CountSheets(request), cancellationToken);
    }

    /// <summary><c>price.calc</c> 计价（Hn.Core.Pricing.PrintPriceCalculator 唯一真相）。</summary>
    public Task<PriceResult> CalcPriceAsync(PriceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return RunSync(() => InProcessEngine.CalcPrice(request), cancellationToken);
    }

    /// <summary>
    /// <c>stack.inspect</c> 只读攒批账本（<c>stack.json</c> 快照）。
    /// <paramref name="storeRoot"/> 为空用默认 %APPDATA%\HN打印工具\duplex_stack；自检/测试可喂临时根。
    /// </summary>
    public Task<StackInspectResult> InspectStackAsync(string? storeRoot = null, CancellationToken cancellationToken = default)
    {
        var effectiveRoot = string.IsNullOrWhiteSpace(storeRoot) ? null : storeRoot;
        return RunSync(() => InProcessEngine.InspectStack(effectiveRoot), cancellationToken);
    }

    /// <summary>
    /// <c>queue.inspect</c> 只读本机打印队列（print_config.json 的 print_queue 快照）。
    /// <paramref name="configPath"/> 为空用默认 %APPDATA%\HN打印工具\print_config.json；自检/测试可喂临时文件。
    /// </summary>
    public Task<QueueInspectResult> InspectQueueAsync(string? configPath = null, CancellationToken cancellationToken = default)
    {
        var effectivePath = string.IsNullOrWhiteSpace(configPath) ? null : configPath;
        return RunSync(() => InProcessEngine.InspectQueue(effectivePath), cancellationToken);
    }

    /// <summary>
    /// <c>pdf.inspect</c> 只读检视一批 PDF 的页数与横向页（逐文件独立成败；原生 pdfium.dll 进程内）。
    /// 返回顺序与入参严格一致；缓存/LRU/超时/错误码在 PdfInspectService 内。
    /// </summary>
    public async Task<PdfInspectResult> InspectPdfAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ThrowIfFault();
        if (paths.Count == 0)
        {
            return new PdfInspectResult();
        }

        PdfInspectBatchResult batch;
        try
        {
            batch = await _inspectService.InspectAsync(paths, null, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException exception)
        {
            throw new EngineException(EngineErrorCode.BadRequest, exception.Message, null, null, exception);
        }

        return new PdfInspectResult
        {
            Items = batch.Items.Select(item => new PdfInspectItem
            {
                Path = item.Path,
                Pages = item.Pages,
                LandscapePages = item.LandscapePages is null ? new List<int>() : new List<int>(item.LandscapePages),
                Encrypted = item.Encrypted,
                ElapsedMs = item.ElapsedMs,
                Error = item.Error is null
                    ? null
                    : new PdfInspectItemError { Code = item.Error.Code, Message = item.Error.Message },
            }).ToList(),
        };
    }

    public void Dispose()
    {
        // 进程内引擎无子进程/非托管句柄需要释放；保留 IDisposable 以兼容 using 调用方。
    }
}
