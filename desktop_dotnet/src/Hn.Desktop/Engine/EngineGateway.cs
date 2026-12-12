using System.Diagnostics;
using System.IO;
using Hn.Engine.Client;

namespace Hn.Desktop.Engine;

/// <summary>
/// 界面侧唯一引擎入口：解析仓库根、按 <c>HN_PYTHON</c>/<c>HN_ENGINE_EXE</c> 组装
/// <see cref="EngineClientOptions"/>，再调 <see cref="EngineClient"/>（只读 op，无打印路径）。
///
/// 引擎缺失/崩溃/超时全部以 <see cref="EngineException"/> 抛出，由 UI 映射成中文人话；
/// 本类不重试、不挂起、不写盘。
/// </summary>
public sealed class EngineGateway : IDisposable
{
    /// <summary>可执行文件覆盖：给「引擎缺失模拟」用，不影响正常启动。</summary>
    public const string EngineExecutableEnv = "HN_ENGINE_EXE";

    /// <summary>仓库根覆盖（发布版 exe 不在仓库里时用；env.ps1 会设）。</summary>
    public const string RepositoryRootEnv = "HN_REPO_ROOT";

    private readonly EngineClient _client;
    private readonly PdfInspectCache _inspectCache = new();

    public EngineGateway(EngineClient client, string? repositoryRoot)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        RepositoryRoot = repositoryRoot;
    }

    /// <summary>累计缓存命中（≤ 请求条数；界面日志/自检用）。</summary>
    public int InspectCacheHits => _inspectCache.Hits;

    /// <summary>累计缓存未命中（真正发往引擎的条数）。</summary>
    public int InspectCacheMisses => _inspectCache.Misses;

    /// <summary>当前缓存条目数。</summary>
    public int InspectCacheCount => _inspectCache.Count;

    /// <summary>清空页数缓存（文件批量替换/诊断用）。</summary>
    public void ClearInspectCache() => _inspectCache.Clear();

    /// <summary>找到的仓库根（含 <c>local_print_tool/engine_cli.py</c>）；找不到为 null。</summary>
    public string? RepositoryRoot { get; }

    /// <summary>实际启动用的可执行文件。</summary>
    public string EngineExecutable => _executableDisplay;

    private string _executableDisplay = string.Empty;

    /// <summary>默认网关：仓库根往上找引擎脚本；解释器 HN_PYTHON（env.ps1 会设），可用 HN_ENGINE_EXE 覆盖。</summary>
    public static EngineGateway CreateDefault()
    {
        var root = FindRepositoryRoot();
        var overrideExecutable = Environment.GetEnvironmentVariable(EngineExecutableEnv);
        var executable = string.IsNullOrWhiteSpace(overrideExecutable)
            ? EngineClientOptions.ResolvePythonExecutable()
            : overrideExecutable.Trim();

        var options = new EngineClientOptions
        {
            FileName = executable,
            WorkingDirectory = root ?? AppContext.BaseDirectory,
            RequestTimeout = TimeSpan.FromSeconds(10),
        };
        options.Arguments.Add("-m");
        options.Arguments.Add("local_print_tool.engine_cli");

        if (root is null)
        {
            // 探测失败 ⇒ 不 spawn python（否则会变成 ModuleNotFoundError → ENGINE_DIED，误导排障）。
            // 报 ENGINE_NOT_FOUND + 可操作提示；界面仍然可用。
            options.UnavailableReason =
                "找不到引擎仓库根（需要包含 local_print_tool/engine_cli.py）："
                + "把本程序放在仓库根旁边，或把环境变量 HN_REPO_ROOT 指向仓库根。";
        }

        return new EngineGateway(new EngineClient(options), root)
        {
            _executableDisplay = executable,
        };
    }

    /// <summary>
    /// 构造参数版「引擎缺失模拟」：可执行文件指向一个不存在的路径（不修改代码/配置）。
    /// 第一次调用会走到 ENGINE_NOT_FOUND，用于验证 UI 的人话错误与不挂死。
    /// </summary>
    public static EngineGateway CreateForMissingEngineForTest()
    {
        var missing = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "hn-selftest-missing-engine-" + Guid.NewGuid().ToString("N") + ".exe");
        var root = FindRepositoryRoot();
        var options = new EngineClientOptions
        {
            FileName = missing,
            WorkingDirectory = root ?? AppContext.BaseDirectory,
            RequestTimeout = TimeSpan.FromSeconds(5),
        };
        options.Arguments.Add("-m");
        options.Arguments.Add("local_print_tool.engine_cli");

        return new EngineGateway(new EngineClient(options), root)
        {
            _executableDisplay = missing,
        };
    }

    /// <summary>
    /// 找仓库根（含 <c>local_print_tool/engine_cli.py</c>）：
    /// 先认 <c>HN_REPO_ROOT</c>（必须真含引擎脚本，否则忽略），再从起点逐级向上。
    /// </summary>
    public static string? FindRepositoryRoot(string? startDirectory = null)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable(RepositoryRootEnv);
        if (!string.IsNullOrWhiteSpace(fromEnvironment) && HasEngineScript(fromEnvironment))
        {
            return Path.GetFullPath(fromEnvironment.Trim());
        }

        foreach (var start in new[] { startDirectory ?? AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var directory = string.IsNullOrWhiteSpace(start) ? null : new DirectoryInfo(start);
            while (directory is not null)
            {
                if (HasEngineScript(directory.FullName))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }
        }

        return null;
    }

    private static bool HasEngineScript(string repositoryRoot) =>
        File.Exists(Path.Combine(repositoryRoot, "local_print_tool", "engine_cli.py"));

    /// <summary><c>ping</c> 握手（只读）。</summary>
    public async Task<EnginePingResult> PingAsync(CancellationToken cancellationToken = default)
    {
        return await _client.PingAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary><c>plan.duplex</c> 两趟页序规划（只读；页序的唯一来源）。</summary>
    public async Task<PlanDuplexResult> PlanAsync(
        PlanDuplexRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await _client.PlanDuplexAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>stack.inspect</c> 只读攒批账本（还欠第 2 趟的那一叠纸）。
    /// <paramref name="storeRoot"/> 为空用引擎默认目录；自检/测试可喂临时根。
    /// </summary>
    public async Task<StackInspectResult> InspectStackAsync(
        string? storeRoot = null,
        CancellationToken cancellationToken = default)
    {
        var request = string.IsNullOrWhiteSpace(storeRoot)
            ? null
            : new StackInspectRequest { StoreRoot = storeRoot };
        return await _client.InspectStackAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>queue.inspect</c> 只读本机打印队列（落盘快照）。
    /// <paramref name="configPath"/> 为空用引擎默认配置路径；自检/测试可喂临时文件。
    /// </summary>
    public async Task<QueueInspectResult> InspectQueueAsync(
        string? configPath = null,
        CancellationToken cancellationToken = default)
    {
        var request = string.IsNullOrWhiteSpace(configPath)
            ? null
            : new QueueInspectRequest { ConfigPath = configPath };
        return await _client.InspectQueueAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>pdf.inspect</c> 只读检视一批 PDF 的页数与横向页（逐文件独立成败）。
    /// 命中缓存的不再发引擎；返回顺序与入参**严格一致**（缓存与未命中按位拼回）。
    /// </summary>
    public async Task<PdfInspectResult> InspectPdfAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count == 0)
        {
            return new PdfInspectResult();
        }

        var results = new PdfInspectItem?[paths.Count];
        var misses = new List<int>();
        for (var i = 0; i < paths.Count; i++)
        {
            if (_inspectCache.TryGet(paths[i], out var cached))
            {
                results[i] = cached;
            }
            else
            {
                misses.Add(i);
            }
        }

        if (misses.Count > 0)
        {
            var missPaths = misses.Select(index => paths[index]).ToList();
            var fresh = await _client.InspectPdfAsync(missPaths, cancellationToken).ConfigureAwait(false);
            for (var k = 0; k < misses.Count; k++)
            {
                var slot = misses[k];
                if (k < fresh.Items.Count)
                {
                    results[slot] = fresh.Items[k];
                    _inspectCache.Put(paths[slot], fresh.Items[k]);
                }
                else
                {
                    // 契约保证同序同数；真出现偏差也不静默丢文件（逐条可见）。
                    results[slot] = new PdfInspectItem
                    {
                        Path = paths[slot],
                        Error = new PdfInspectItemError
                        {
                            Code = "ERROR",
                            Message = "引擎返回条目数与请求不一致（契约 v1 异常）",
                        },
                    };
                }
            }
        }

        return new PdfInspectResult { Items = results.Select(item => item!).ToList() };
    }

    public void Dispose() => _client.Dispose();
}
