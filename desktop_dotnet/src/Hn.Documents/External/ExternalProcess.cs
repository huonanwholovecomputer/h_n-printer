using System.ComponentModel;
using System.Diagnostics;

namespace Hn.Documents.External;

/// <summary>外部转换工具调用参数（直接可执行文件 + 参数列表，不经过 shell）。</summary>
public sealed record ExternalProcessSpec(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    int TimeoutMs = 90_000,
    IReadOnlyDictionary<string, string>? Environment = null);

public sealed record ExternalProcessResult(
    bool Started,
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut,
    bool Cancelled,
    bool KilledTree,
    string? StartError = null);

/// <summary>外部进程执行抽象：测试注入假运行器，生产使用 <see cref="SystemExternalProcessRunner"/>。</summary>
public interface IExternalProcessRunner
{
    Task<ExternalProcessResult> RunAsync(ExternalProcessSpec spec, CancellationToken cancellationToken = default);
}

/// <summary>
/// 真实外部进程运行器（P1-03，仅此目录允许 ProcessStartInfo，架构守卫白名单）：
///   · UseShellExecute=false + ArgumentList（不经 shell 拼接，路径含空格/&/引号不注入命令）；
///   · 重定向 stdout/stderr 并异步读取避免管道写满死锁；
///   · 超时/取消 Kill(entireProcessTree: true) 并等待退出，绝不挂死/残留子进程树；
///   · 启动失败（不存在/无权限）返回 Started=false 而非抛异常，供上层给可读错误。
/// </summary>
public sealed class SystemExternalProcessRunner : IExternalProcessRunner
{
    public async Task<ExternalProcessResult> RunAsync(ExternalProcessSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(spec.FileName))
        {
            throw new ArgumentException("FileName 不能为空", nameof(spec));
        }

        if (spec.TimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(spec), "TimeoutMs 必须为正");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = spec.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in spec.Arguments ?? Array.Empty<string>())
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (!string.IsNullOrWhiteSpace(spec.WorkingDirectory))
        {
            startInfo.WorkingDirectory = spec.WorkingDirectory;
        }

        if (spec.Environment is not null)
        {
            foreach (var pair in spec.Environment)
            {
                startInfo.Environment[pair.Key] = pair.Value;
            }
        }

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception exception) when (exception is Win32Exception or FileNotFoundException or InvalidOperationException or IOException)
        {
            return new ExternalProcessResult(false, -1, string.Empty, string.Empty, false, false, false, exception.Message);
        }

        if (process is null)
        {
            return new ExternalProcessResult(false, -1, string.Empty, string.Empty, false, false, false, "进程未启动");
        }

        using (process)
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            using var timeoutCts = new CancellationTokenSource(spec.TimeoutMs);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            var timedOut = false;
            var cancelled = false;
            var killed = false;
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
                cancelled = cancellationToken.IsCancellationRequested;
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        killed = true;
                    }
                }
                catch (Exception exception) when (exception is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // 已退出/无权杀：继续等待退出与管道关闭
                }

                try
                {
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // 极端情况下不强求回收；结果仍按超时返回，绝不挂死调用方
                }
            }

            var stdout = await SafeReadAsync(stdoutTask).ConfigureAwait(false);
            var stderr = await SafeReadAsync(stderrTask).ConfigureAwait(false);
            if (timedOut || cancelled)
            {
                return new ExternalProcessResult(true, -1, stdout, stderr, timedOut, cancelled, killed);
            }

            return new ExternalProcessResult(true, process.ExitCode, stdout, stderr, false, false, false);
        }
    }

    private static async Task<string> SafeReadAsync(Task<string> task)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }
}

public sealed record ExternalConversionResult(
    bool Ok,
    string? Error,
    string OutputPath,
    string? Code = null,
    Exception? Failure = null,
    long ElapsedMs = 0,
    int RemovedRemoteRefs = 0,
    string? Engine = null);
