using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Hn.Engine.Client;

/// <summary>
/// 引擎子进程的 stdio 行式 JSON-RPC 客户端（契约 v1，见 desktop_dotnet/contract/engine-api.v1.md）。
///
/// 设计要点：
///   · 一次一个请求（<see cref="SemaphoreSlim"/> 串行化）—— v1 没有多路复用；
///   · 超时 ⇒ <c>Kill(entireProcessTree: true)</c> 后报 <see cref="EngineErrorCode.Timeout"/>，绝不挂死调用方；
///   · 进程在应答前退出 / stdout 关闭 ⇒ <see cref="EngineErrorCode.EngineDied"/>（附 stderr 尾部与退出码）；
///   · 引擎回 ok:false ⇒ 原样透出它的 code（v1 恒为 BAD_REQUEST）与 message；
///   · <see cref="Dispose"/> 杀整棵进程树，不留孤儿 python。
/// </summary>
public sealed class EngineClient : IDisposable, IAsyncDisposable
{
    private const int MaxStderrChars = 8192;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly EngineClientOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<string> _stderrLines = new();
    private readonly object _stderrLock = new();

    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private bool _disposed;

    public EngineClient(EngineClientOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(options.FileName))
        {
            throw new ArgumentException("FileName must not be empty", nameof(options));
        }

        if (options.RequestTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "RequestTimeout must be positive");
        }
    }

    /// <summary>引擎进程是否已退出（从未启动过也算 true）。</summary>
    public bool HasExited
    {
        get
        {
            var process = _process;
            if (process is null)
            {
                return true;
            }

            try
            {
                return process.HasExited;
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }
    }

    /// <summary>引擎进程号（未启动/已退出时为 null）。</summary>
    public int? ProcessId
    {
        get
        {
            var process = _process;
            if (process is null)
            {
                return null;
            }

            try
            {
                return process.HasExited ? null : process.Id;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    // ============================================================
    // 公共调用面
    // ============================================================

    /// <summary>发一条请求并返回 result 的 JSON 元素（失败抛 <see cref="EngineException"/>）。</summary>
    public async Task<JsonElement> CallAsync(
        string op,
        object? args = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(op))
        {
            throw new ArgumentException("op must not be empty", nameof(op));
        }

        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureStarted();

            var requestId = Guid.NewGuid().ToString("D");
            var frame = JsonSerializer.Serialize(
                new Dictionary<string, object?>
                {
                    ["v"] = 1,
                    ["id"] = requestId,
                    ["op"] = op,
                    ["args"] = args ?? new Dictionary<string, object?>(),
                },
                SerializerOptions);

            await WriteFrameAsync(frame, cancellationToken).ConfigureAwait(false);

            var responseLine = await ReadFrameAsync(op, cancellationToken).ConfigureAwait(false);
            if (responseLine is null)
            {
                throw CreateDiedException($"engine exited or closed stdout before answering '{op}'");
            }

            return ParseResponse(op, requestId, responseLine);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary><c>ping</c>：握手 + 能力表。</summary>
    public async Task<EnginePingResult> PingAsync(CancellationToken cancellationToken = default)
    {
        var result = await CallAsync("ping", null, cancellationToken).ConfigureAwait(false);
        return Deserialize<EnginePingResult>(result);
    }

    /// <summary><c>plan.duplex</c>：两趟页序规划。</summary>
    public async Task<PlanDuplexResult> PlanDuplexAsync(
        PlanDuplexRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await CallAsync("plan.duplex", request, cancellationToken).ConfigureAwait(false);
        return Deserialize<PlanDuplexResult>(result);
    }

    /// <summary><c>sheets.count</c>：张数与计费单元。</summary>
    public async Task<SheetsCountResult> CountSheetsAsync(
        SheetsCountRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await CallAsync("sheets.count", request, cancellationToken).ConfigureAwait(false);
        return Deserialize<SheetsCountResult>(result);
    }

    /// <summary><c>price.calc</c>：金额与计算式。</summary>
    public async Task<PriceResult> CalcPriceAsync(
        PriceRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await CallAsync("price.calc", request, cancellationToken).ConfigureAwait(false);
        return Deserialize<PriceResult>(result);
    }

    /// <summary><c>pdf.inspect</c>：只读检视一批 PDF 的页数与横向页号（逐文件独立成败）。</summary>
    public Task<PdfInspectResult> InspectPdfAsync(
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return InspectPdfAsync(
            new PdfInspectRequest { Paths = paths.ToList() },
            cancellationToken);
    }

    /// <summary><c>pdf.inspect</c>：带预算覆盖的完整入参。</summary>
    public async Task<PdfInspectResult> InspectPdfAsync(
        PdfInspectRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var result = await CallAsync("pdf.inspect", request, cancellationToken).ConfigureAwait(false);
        return Deserialize<PdfInspectResult>(result);
    }

    /// <summary>
    /// <c>stack.inspect</c>：只读查看攒批纸叠账本（还欠第 2 趟的那一叠）。
    /// 只读 op：不打印、不落盘；<see cref="StackInspectRequest.StoreRoot"/> 为空时引擎用
    /// %APPDATA% 下的正式目录（且不创建目录）。
    /// </summary>
    public async Task<StackInspectResult> InspectStackAsync(
        StackInspectRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var result = await CallAsync("stack.inspect", request, cancellationToken).ConfigureAwait(false);
        return Deserialize<StackInspectResult>(result);
    }

    /// <summary>
    /// <c>queue.inspect</c>：只读查看本机打印队列（`print_config.json` 的 `print_queue` 快照）。
    /// 只读 op：不打印、不写配置、不构造 PrinterConfig。
    /// </summary>
    public async Task<QueueInspectResult> InspectQueueAsync(
        QueueInspectRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        var result = await CallAsync("queue.inspect", request, cancellationToken).ConfigureAwait(false);
        return Deserialize<QueueInspectResult>(result);
    }

    // ============================================================
    // 进程生命周期
    // ============================================================

    private void EnsureStarted()
    {
        if (_process is { HasExited: false } && _stdin is not null && _stdout is not null)
        {
            return;
        }

        DisposeProcess();

        // 调用方已经知道引擎不可用（例：发布目录旁边没有仓库根）⇒ 不 spawn，报可操作的 NOT_FOUND。
        if (!string.IsNullOrWhiteSpace(_options.UnavailableReason))
        {
            throw new EngineException(
                EngineErrorCode.EngineNotFound,
                _options.UnavailableReason!);
        }

        var startInfo = BuildStartInfo();
        var process = new Process { StartInfo = startInfo };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                AppendStderr(eventArgs.Data);
            }
        };

        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException)
        {
            process.Dispose();
            throw new EngineException(
                EngineErrorCode.EngineNotFound,
                $"failed to start engine '{startInfo.FileName}': {ex.Message}",
                innerException: ex);
        }

        process.BeginErrorReadLine();
        _process = process;
        _stdin = process.StandardInput;
        _stdout = process.StandardOutput;
    }

    private ProcessStartInfo BuildStartInfo()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _options.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        if (!string.IsNullOrWhiteSpace(_options.WorkingDirectory))
        {
            startInfo.WorkingDirectory = _options.WorkingDirectory;
        }

        foreach (var argument in _options.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (_options.EnvironmentVariables is not null)
        {
            foreach (var pair in _options.EnvironmentVariables)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        return startInfo;
    }

    private void DisposeProcess()
    {
        var process = _process;
        var stdin = _stdin;
        var stdout = _stdout;
        _process = null;
        _stdin = null;
        _stdout = null;

        try
        {
            stdin?.Dispose();
        }
        catch (Exception)
        {
            // 关流失败不影响收尸
        }

        try
        {
            stdout?.Dispose();
        }
        catch (Exception)
        {
            // 同上
        }

        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // 已经退出/无权杀：下面仍然尝试回收句柄
        }

        try
        {
            process.WaitForExit(2000);
        }
        catch (Exception)
        {
            // WaitForExit 在进程已释放时可能抛；不影响 Dispose 语义
        }

        try
        {
            process.Dispose();
        }
        catch (Exception)
        {
            // ignore
        }
    }

    private void KillProcessTree()
    {
        var process = _process;
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // 已经被别人杀了
        }

        try
        {
            process.WaitForExit(2000);
        }
        catch (Exception)
        {
            // ignore
        }
    }

    // ============================================================
    // 行读写
    // ============================================================

    private async Task WriteFrameAsync(string frame, CancellationToken cancellationToken)
    {
        var stdin = _stdin ?? throw CreateDiedException("engine stdin is not available");
        try
        {
            await stdin.WriteLineAsync(frame.AsMemory(), cancellationToken).ConfigureAwait(false);
            await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw CreateDiedException("engine closed stdin before the request could be written", ex);
        }
    }

    /// <summary>读一帧，带 <see cref="EngineClientOptions.RequestTimeout"/>；超时杀树并抛 TIMEOUT。</summary>
    private async Task<string?> ReadFrameAsync(string op, CancellationToken cancellationToken)
    {
        var stdout = _stdout ?? throw CreateDiedException("engine stdout is not available");
        var readTask = stdout.ReadLineAsync();
        var timeout = _options.RequestTimeout;
        var completed = await Task.WhenAny(readTask, Task.Delay(timeout, cancellationToken))
            .ConfigureAwait(false);

        if (!ReferenceEquals(completed, readTask))
        {
            KillProcessTree();

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            // 让挂起的读任务收尾，避免线程池里留一个永不完成的 await
            try
            {
                await readTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 进程已被杀，读任务以 null/异常结束都正常
            }

            throw new EngineException(
                EngineErrorCode.Timeout,
                $"engine did not answer '{op}' within {timeout.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)} ms; process tree killed",
                StderrTail(),
                TryGetExitCode());
        }

        try
        {
            return await readTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw CreateDiedException($"failed to read response for '{op}'", ex);
        }
    }

    // ============================================================
    // 帧解析
    // ============================================================

    private JsonElement ParseResponse(string op, string requestId, string line)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            KillProcessTree();
            throw new EngineException(
                EngineErrorCode.EngineDied,
                $"engine returned a non-JSON frame for '{op}': {Truncate(line, 200)}",
                StderrTail(),
                TryGetExitCode(),
                ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                KillProcessTree();
                throw new EngineException(
                    EngineErrorCode.EngineDied,
                    $"engine returned a non-object frame for '{op}'",
                    StderrTail(),
                    TryGetExitCode());
            }

            if (!root.TryGetProperty("v", out var version)
                || version.ValueKind != JsonValueKind.Number
                || version.GetInt32() != 1)
            {
                KillProcessTree();
                throw new EngineException(
                    EngineErrorCode.EngineDied,
                    $"engine response for '{op}' has an unsupported protocol version",
                    StderrTail(),
                    TryGetExitCode());
            }

            if (!root.TryGetProperty("id", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || !string.Equals(idElement.GetString(), requestId, StringComparison.Ordinal))
            {
                // 帧错位 = 流已不可信：杀进程，下一次请求重新拉起
                KillProcessTree();
                throw new EngineException(
                    EngineErrorCode.EngineDied,
                    $"engine response id mismatch for '{op}' (expected {requestId})",
                    StderrTail(),
                    TryGetExitCode());
            }

            if (!root.TryGetProperty("ok", out var okElement)
                || okElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                KillProcessTree();
                throw new EngineException(
                    EngineErrorCode.EngineDied,
                    $"engine response for '{op}' has no boolean 'ok'",
                    StderrTail(),
                    TryGetExitCode());
            }

            if (okElement.ValueKind == JsonValueKind.False)
            {
                var code = EngineErrorCode.BadRequest;
                var message = $"engine rejected '{op}'";
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    if (error.TryGetProperty("code", out var codeElement)
                        && codeElement.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(codeElement.GetString()))
                    {
                        code = codeElement.GetString()!;
                    }

                    if (error.TryGetProperty("message", out var messageElement)
                        && messageElement.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(messageElement.GetString()))
                    {
                        message = messageElement.GetString()!;
                    }
                }

                throw new EngineException(code, message, StderrTail(), TryGetExitCode());
            }

            if (!root.TryGetProperty("result", out var result)
                || result.ValueKind != JsonValueKind.Object)
            {
                KillProcessTree();
                throw new EngineException(
                    EngineErrorCode.EngineDied,
                    $"engine response for '{op}' has no result object",
                    StderrTail(),
                    TryGetExitCode());
            }

            return result.Clone();
        }
    }

    private static T Deserialize<T>(JsonElement result)
    {
        try
        {
            return result.Deserialize<T>(SerializerOptions)
                ?? throw new EngineException(
                    EngineErrorCode.EngineDied,
                    $"engine returned an empty {typeof(T).Name} result");
        }
        catch (JsonException ex)
        {
            throw new EngineException(
                EngineErrorCode.EngineDied,
                $"failed to deserialize {typeof(T).Name}: {ex.Message}",
                innerException: ex);
        }
    }

    // ============================================================
    // stderr 尾部 / 错误构造
    // ============================================================

    private void AppendStderr(string line)
    {
        lock (_stderrLock)
        {
            _stderrLines.Enqueue(line);
            var total = 0;
            foreach (var item in _stderrLines)
            {
                total += item.Length + 1;
            }

            while (_stderrLines.Count > 1 && total > MaxStderrChars)
            {
                total -= _stderrLines.Dequeue().Length + 1;
            }
        }
    }

    /// <summary>引擎 stderr 最后若干字符（无输出时 null）。</summary>
    public string? StderrTail(int maxChars = 4000)
    {
        lock (_stderrLock)
        {
            if (_stderrLines.Count == 0)
            {
                return null;
            }

            var text = string.Join(Environment.NewLine, _stderrLines);
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            return text.Length <= maxChars ? text : text[^maxChars..];
        }
    }

    private EngineException CreateDiedException(string message, Exception? innerException = null)
    {
        var exitCode = TryGetExitCode();
        var stderr = StderrTail();
        var exitText = exitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown";

        // cwd 里没有引擎仓库时，Python 报的是 ModuleNotFoundError：这不是「引擎崩了」，
        // 而是「引擎根本没找到」。按 NOT_FOUND 报并给可操作提示，别让人去查 Python 依赖。
        if (stderr is not null
            && stderr.Contains("No module named 'local_print_tool'", StringComparison.Ordinal))
        {
            return new EngineException(
                EngineErrorCode.EngineNotFound,
                $"{message} (exit code: {exitText})：引擎工作目录里没有 local_print_tool/engine_cli.py。"
                + "把发布目录放在仓库根旁边，或设置 HN_REPO_ROOT 指向仓库根。",
                stderr,
                exitCode,
                innerException);
        }

        return new EngineException(
            EngineErrorCode.EngineDied,
            $"{message} (exit code: {exitText})",
            stderr,
            exitCode,
            innerException);
    }

    private int? TryGetExitCode()
    {
        var process = _process;
        if (process is null)
        {
            return null;
        }

        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static string Truncate(string value, int maxChars) =>
        value.Length <= maxChars ? value : value[..maxChars] + "…";

    // ============================================================
    // 释放
    // ============================================================

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DisposeProcess();
        _gate.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
