namespace Hn.Engine.Client;

/// <summary>
/// <see cref="EngineClient"/> 的启动与超时配置。
/// 默认值刻意保守：可执行文件走 PATH 上的 <c>python</c>，请求超时 10s。
/// </summary>
public sealed class EngineClientOptions
{
    /// <summary>可执行文件（也可给绝对路径）。默认 <c>python</c>。</summary>
    public string FileName { get; set; } = "python";

    /// <summary>命令行参数（逐个传入，不经过 shell 拼接）。</summary>
    public IList<string> Arguments { get; } = new List<string>();

    /// <summary>工作目录。引擎按 <c>-m local_print_tool.engine_cli</c> 启动时应指向仓库根。</summary>
    public string? WorkingDirectory { get; set; }

    /// <summary>单次请求超时；超时后杀整棵进程树并报 <see cref="EngineErrorCode.Timeout"/>。</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>可选的环境变量覆盖（与继承来的环境合并）。</summary>
    public IDictionary<string, string>? EnvironmentVariables { get; set; }

    /// <summary>
    /// 启动前的「引擎不可用」判定（非空即不 spawn，直接抛
    /// <see cref="EngineErrorCode.EngineNotFound"/>）。
    /// 用途：调用方先探测仓库根（含 <c>local_print_tool/engine_cli.py</c>），探测失败时给出
    /// 可操作的提示，而不是让 python 报 <c>ModuleNotFoundError</c> 被误判成 <c>ENGINE_DIED</c>。
    /// </summary>
    public string? UnavailableReason { get; set; }

    /// <summary>
    /// 「按 Python 模块启动仓库里的引擎」的常见配置：
    /// <c>python -m local_print_tool.engine_cli</c>，cwd = 仓库根。
    /// 解释器优先取环境变量 <c>HN_PYTHON</c>（desktop_dotnet/tools/env.ps1 会设），否则用 PATH 上的 python。
    /// </summary>
    public static EngineClientOptions ForPythonEngine(string repositoryRoot, string? pythonExecutable = null)
    {
        if (string.IsNullOrWhiteSpace(repositoryRoot))
        {
            throw new ArgumentException("repositoryRoot must not be empty", nameof(repositoryRoot));
        }

        var options = new EngineClientOptions
        {
            FileName = pythonExecutable ?? ResolvePythonExecutable(),
            WorkingDirectory = repositoryRoot,
        };
        options.Arguments.Add("-m");
        options.Arguments.Add("local_print_tool.engine_cli");
        return options;
    }

    /// <summary>解释器路径：HN_PYTHON &gt; PATH 上的 python。</summary>
    public static string ResolvePythonExecutable()
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("HN_PYTHON");
        return string.IsNullOrWhiteSpace(fromEnvironment) ? "python" : fromEnvironment;
    }
}
