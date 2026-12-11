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

    private readonly EngineClient _client;

    public EngineGateway(EngineClient client, string? repositoryRoot)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        RepositoryRoot = repositoryRoot;
    }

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

    /// <summary>从 <paramref name="startDirectory"/>（默认 AppContext.BaseDirectory）逐级上找仓库根。</summary>
    public static string? FindRepositoryRoot(string? startDirectory = null)
    {
        foreach (var start in new[] { startDirectory ?? AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var directory = string.IsNullOrWhiteSpace(start) ? null : new DirectoryInfo(start);
            while (directory is not null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "local_print_tool", "engine_cli.py")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }
        }

        return null;
    }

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

    /// <summary><c>pdf.inspect</c> 只读检视一批 PDF 的页数与横向页（逐文件独立成败）。</summary>
    public async Task<PdfInspectResult> InspectPdfAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return await _client.InspectPdfAsync(paths, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => _client.Dispose();
}
