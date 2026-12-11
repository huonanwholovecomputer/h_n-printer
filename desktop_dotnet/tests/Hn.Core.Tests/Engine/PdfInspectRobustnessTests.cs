using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Hn.Engine.Client;
using Xunit.Abstractions;

namespace Hn.Core.Tests.Engine;

/// <summary>
/// pdf.inspect 客户端侧稳健矩阵（第二班 D）：并发 8 请求不串号、连跑 50 轮句柄/工作集不增长、
/// 引擎中途被杀 ⇒ ENGINE_DIED（带退出码）⇒ 下一次调用自动重启 ⇒ Dispose 后无残留 python。
///
/// 每条用例都 Fact.Timeout=15s + Task.WaitAsync 双重上限，防挂死；所有样本进程内现场生成
/// （PyMuPDF），不联网、不碰打印机。中途杀引擎用「协议一致但会把 pdf.inspect 的 STALL 路径挂住」
/// 的 python 中转，避免赌 SMB 超时（实测会被系统负缓存成 0ms，不可复现）。
/// </summary>
[CollectionDefinition("pdf-inspect-robustness", DisableParallelization = true)]
public sealed class PdfInspectRobustnessCollection
{
}

/// <summary>上面 Collection 的定义体；DisableParallelization=true 让句柄/内存计量不受并行用例干扰。</summary>
[Collection("pdf-inspect-robustness")]
public sealed class PdfInspectRobustnessTests
{
    private static readonly TimeSpan Cap = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private static string RepositoryRoot { get; } = FindRepositoryRoot();

    private readonly ITestOutputHelper _output;

    public PdfInspectRobustnessTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // ------------------------------------------------------------
    // ① 并发 8 次：同一批请求同时发，8 个响应各归各的批，不串号、不死锁
    // ------------------------------------------------------------
    [Fact(Timeout = 15000)]
    public async Task Concurrent_eight_inspect_requests_keep_their_own_items()
    {
        using var temp = new TempDirectory();
        const int batchCount = 8;
        var specs = new List<PdfSpec>();
        for (var batch = 0; batch < batchCount; batch++)
        {
            specs.Add(new PdfSpec(Path.Combine(temp.Path, $"批次{batch} 甲 a.pdf"), batch + 1, 0));
            specs.Add(new PdfSpec(Path.Combine(temp.Path, $"批次{batch} 乙 b.pdf"), 3, 1));
        }

        CreatePdfs(specs);
        using var client = CreateRealEngine();

        var stopwatch = Stopwatch.StartNew();
        var requests = Enumerable.Range(0, batchCount)
            .Select(batch =>
            {
                var paths = new[]
                {
                    specs[batch * 2].Path,
                    specs[batch * 2 + 1].Path,
                    Path.Combine(temp.Path, $"批次{batch} 缺失.pdf"),
                };
                return client.InspectPdfAsync(paths);
            })
            .ToArray();

        var results = await Task.WhenAll(requests).WaitAsync(Cap);
        stopwatch.Stop();

        Assert.Equal(batchCount, results.Length);
        for (var batch = 0; batch < batchCount; batch++)
        {
            var result = results[batch];
            Assert.Equal(3, result.Items.Count);

            // 不串号：这一批的每条 path 就是自己那批，顺序也一致
            Assert.Equal(specs[batch * 2].Path, result.Items[0].Path);
            Assert.Equal(specs[batch * 2 + 1].Path, result.Items[1].Path);
            Assert.Equal(Path.Combine(temp.Path, $"批次{batch} 缺失.pdf"), result.Items[2].Path);

            Assert.Null(result.Items[0].Error);
            Assert.Equal(batch + 1, result.Items[0].Pages);

            Assert.Null(result.Items[1].Error);
            Assert.Equal(3, result.Items[1].Pages);
            Assert.Equal(new[] { 1 }, result.Items[1].LandscapePages);

            Assert.NotNull(result.Items[2].Error);
            Assert.Equal("NOT_FOUND", result.Items[2].Error!.Code);
            Assert.Null(result.Items[2].Pages);
        }

        Assert.False(client.HasExited);
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(10),
            $"8 个并发请求耗时 {stopwatch.Elapsed.TotalSeconds:0.0}s，疑似死锁/串行化过慢");
        _output.WriteLine(
            $"并发 8 请求（每批 2 好 + 1 缺失）完成：{stopwatch.Elapsed.TotalMilliseconds:0} ms；引擎 pid={client.ProcessId}");
    }

    // ------------------------------------------------------------
    // ② 连跑 50 轮：句柄数 / 工作集第 1 轮 vs 第 50 轮无明显增长
    // ------------------------------------------------------------
    [Fact(Timeout = 15000)]
    public async Task Fifty_sequential_inspects_do_not_grow_handles_or_memory()
    {
        using var temp = new TempDirectory();
        var spec = new PdfSpec(Path.Combine(temp.Path, "五十轮.pdf"), 3, 0);
        CreatePdfs(new[] { spec });

        using var client = CreateRealEngine();
        var ping = await client.PingAsync().WaitAsync(Cap);
        var enginePid = ping.Pid;

        var stopwatch = Stopwatch.StartNew();
        (int Handles, long WorkingSet, long PrivateBytes) selfFirst = default;
        (int Handles, long WorkingSet, long PrivateBytes) engineFirst = default;

        for (var round = 1; round <= 50; round++)
        {
            var result = await client.InspectPdfAsync(new[] { spec.Path }).WaitAsync(Cap);
            Assert.Single(result.Items);
            Assert.Null(result.Items[0].Error);
            Assert.Equal(3, result.Items[0].Pages);

            if (round == 1)
            {
                // 第 1 轮必须在**请求之后**测：PyMuPDF 是 pdf.inspect 里惰性 import 的，
                // 把它算进增长会把一次性加载（~34 MB）误报成泄漏。
                selfFirst = MeasureCurrentProcess();
                engineFirst = MeasureProcess(enginePid);
            }
        }

        stopwatch.Stop();
        var selfLast = MeasureCurrentProcess();
        var engineLast = MeasureProcess(enginePid);
        var (selfHandles1, selfWs1, selfPrivate1) = selfFirst;
        var (engineHandles1, engineWs1, enginePrivate1) = engineFirst;
        var (selfHandles50, selfWs50, selfPrivate50) = selfLast;
        var (engineHandles50, engineWs50, enginePrivate50) = engineLast;

        var selfHandleDelta = selfHandles50 - selfHandles1;
        var engineHandleDelta = engineHandles50 - engineHandles1;
        var selfPrivateDeltaMb = (selfPrivate50 - selfPrivate1) / 1048576.0;
        var enginePrivateDeltaMb = (enginePrivate50 - enginePrivate1) / 1048576.0;
        var selfWsDeltaMb = (selfWs50 - selfWs1) / 1048576.0;
        var engineWsDeltaMb = (engineWs50 - engineWs1) / 1048576.0;

        _output.WriteLine(
            $"50 轮 {stopwatch.Elapsed.TotalSeconds:0.0}s："
            + $"C# 进程句柄 {selfHandles1}→{selfHandles50}（Δ{selfHandleDelta:+0;-0;0}），"
            + $"私有 {selfPrivate1 / 1048576.0:0.0}→{selfPrivate50 / 1048576.0:0.0} MB（Δ{selfPrivateDeltaMb:+0.0;-0.0;0.0}），"
            + $"工作集 {selfWs1 / 1048576.0:0.0}→{selfWs50 / 1048576.0:0.0} MB（Δ{selfWsDeltaMb:+0.0;-0.0;0.0}）；"
            + $"python 引擎句柄 {engineHandles1}→{engineHandles50}（Δ{engineHandleDelta:+0;-0;0}），"
            + $"私有 {enginePrivate1 / 1048576.0:0.0}→{enginePrivate50 / 1048576.0:0.0} MB（Δ{enginePrivateDeltaMb:+0.0;-0.0;0.0}），"
            + $"工作集 {engineWs1 / 1048576.0:0.0}→{engineWs50 / 1048576.0:0.0} MB（Δ{engineWsDeltaMb:+0.0;-0.0;0.0}）");

        // 判红用「句柄 + 私有字节」：工作集会被 OS 随时裁剪（实测第 1 轮可能被裁到 14MB，
        // 第 50 轮又回涨到 42MB），拿它判泄漏必然误报；工作集只作证据打印。
        Assert.True(engineHandleDelta <= 20, $"python 引擎句柄增长 {engineHandleDelta} 超过阈值 20（{engineHandles1}→{engineHandles50}）");
        Assert.True(enginePrivateDeltaMb <= 16.0, $"python 引擎私有内存增长 {enginePrivateDeltaMb:+0.0} MB 超过阈值 16 MB（{enginePrivate1 / 1048576.0:0.0}→{enginePrivate50 / 1048576.0:0.0}）");
        Assert.True(engineWsDeltaMb <= 64.0, $"python 引擎工作集增长 {engineWsDeltaMb:+0.0} MB 超过宽松阈值 64 MB（{engineWs1 / 1048576.0:0.0}→{engineWs50 / 1048576.0:0.0}）");
        Assert.True(selfHandleDelta <= 150, $"C# 进程句柄增长 {selfHandleDelta} 超过阈值 150（{selfHandles1}→{selfHandles50}）");
        Assert.True(selfPrivateDeltaMb <= 64.0, $"C# 进程私有内存增长 {selfPrivateDeltaMb:+0.0} MB 超过阈值 64 MB（{selfPrivate1 / 1048576.0:0.0}→{selfPrivate50 / 1048576.0:0.0}）");
        Assert.True(selfWsDeltaMb <= 128.0, $"C# 进程工作集增长 {selfWsDeltaMb:+0.0} MB 超过宽松阈值 128 MB（{selfWs1 / 1048576.0:0.0}→{selfWs50 / 1048576.0:0.0}）");
        Assert.False(client.HasExited);
    }

    // ------------------------------------------------------------
    // ③ 引擎中途被杀：ENGINE_DIED（带退出码）→ 下一次调用自动重启 → Dispose 无残留
    // ------------------------------------------------------------
    [Fact(Timeout = 15000)]
    public async Task Killed_engine_mid_flight_reports_engine_died_then_restarts_without_orphans()
    {
        using var temp = new TempDirectory();
        var pdf = Path.Combine(temp.Path, "中途杀.pdf");
        CreatePdfs(new[] { new PdfSpec(pdf, 3, 0) });
        var proxyPath = WriteStallProxy(temp.Path);

        // 用「协议与真引擎一致」的 python 中转：ping/inspect 都走 engine_cli，
        // 只有 pdf.inspect 的 STALL 路径不回帧 —— 杀掉它时请求确定在飞。
        var options = EngineClientOptions.ForPythonEngine(RepositoryRoot);
        options.Arguments.Clear();
        options.Arguments.Add(proxyPath);
        options.Arguments.Add(Path.Combine(RepositoryRoot, "local_print_tool"));
        options.RequestTimeout = RequestTimeout;

        var client = new EngineClient(options);
        var firstPid = 0;
        var revivedPid = 0;
        try
        {
            firstPid = (await client.PingAsync().WaitAsync(Cap)).Pid;
            var warm = await client.InspectPdfAsync(new[] { pdf }).WaitAsync(Cap);
            Assert.Equal(3, warm.Items[0].Pages);

            var inflight = client.InspectPdfAsync(new[] { "STALL" });
            await Task.Delay(300);
            Assert.False(client.HasExited, "杀之前引擎应仍在运行");

            using (var engineProcess = Process.GetProcessById(firstPid))
            {
                engineProcess.Kill();
            }

            Assert.True(
                await WaitUntilAsync(() => client.HasExited, TimeSpan.FromSeconds(5)),
                $"引擎 {firstPid} 被杀后客户端应观察到进程退出");

            var exception = await Assert.ThrowsAsync<EngineException>(
                () => inflight.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(EngineErrorCode.EngineDied, exception.Code);
            Assert.NotNull(exception.ExitCode);
            Assert.Contains("exit code", exception.Message, StringComparison.Ordinal);
            _output.WriteLine(
                $"中途杀引擎：ENGINE_DIED rc={exception.ExitCode} stderr={(string.IsNullOrWhiteSpace(exception.StderrTail) ? "<empty>" : exception.StderrTail)}");

            // 下一次请求必须自动重新拉起并成功（契约 §5/§6：被杀掉的引擎不能继续用，后续请求重新拉起）
            var revived = await client.InspectPdfAsync(new[] { pdf }).WaitAsync(Cap);
            Assert.Null(revived.Items[0].Error);
            Assert.Equal(3, revived.Items[0].Pages);
            revivedPid = (await client.PingAsync().WaitAsync(Cap)).Pid;
            Assert.NotEqual(firstPid, revivedPid);
        }
        finally
        {
            client.Dispose();
        }

        Assert.True(
            await WaitUntilAsync(
                () => !IsProcessRunning(firstPid) && !IsProcessRunning(revivedPid),
                TimeSpan.FromSeconds(5)),
            $"Dispose 后引擎进程必须退出（首次 {firstPid} / 重启后 {revivedPid}）");

        // 孤儿检查：按命令行含 engine_cli 过滤进程表（python.exe 才可能是引擎/启动器桩）
        var orphans = EngineCliProcesses();
        _output.WriteLine($"Dispose 后 engine_cli python 进程 {orphans.Count} 个：{string.Join(" | ", orphans.Select(item => item.Pid))}");
        Assert.DoesNotContain(orphans, item => item.Pid == firstPid);
        Assert.DoesNotContain(orphans, item => item.Pid == revivedPid);
    }

    // ------------------------------------------------------------
    // ④ 空闲杀（真引擎）：下一次调用自动拉起，不报错也不挂死
    // ------------------------------------------------------------
    [Fact(Timeout = 15000)]
    public async Task Killed_idle_engine_is_restarted_by_the_next_call()
    {
        using var temp = new TempDirectory();
        var pdf = Path.Combine(temp.Path, "空闲杀.pdf");
        CreatePdfs(new[] { new PdfSpec(pdf, 3, 0) });

        using var client = CreateRealEngine();
        var firstPing = await client.PingAsync().WaitAsync(Cap);

        using (var engineProcess = Process.GetProcessById(firstPing.Pid))
        {
            engineProcess.Kill();
        }

        Assert.True(
            await WaitUntilAsync(() => client.HasExited, TimeSpan.FromSeconds(5)),
            "引擎被杀后客户端应观察到进程退出");

        var result = await client.InspectPdfAsync(new[] { pdf }).WaitAsync(Cap);
        Assert.Null(result.Items[0].Error);
        Assert.Equal(3, result.Items[0].Pages);

        var secondPing = await client.PingAsync().WaitAsync(Cap);
        Assert.NotEqual(firstPing.Pid, secondPing.Pid);
        _output.WriteLine($"空闲杀：{firstPing.Pid} → 自动重启 {secondPing.Pid}，pdf.inspect 正常");
    }

    // ------------------------------------------------------------
    // 现场生成 PDF 样本（不手写 PDF 字节）
    // ------------------------------------------------------------
    private sealed record PdfSpec(string Path, int Pages, int Landscape);

    private static void CreatePdfs(IReadOnlyList<PdfSpec> specs)
    {
        var specPath = Path.Combine(
            Path.GetTempPath(), "hn-pdf-spec-" + Guid.NewGuid().ToString("N") + ".json");
        var payload = specs.Select(spec => new
        {
            path = spec.Path,
            pages = spec.Pages,
            landscape = spec.Landscape,
        });
        File.WriteAllText(
            specPath,
            JsonSerializer.Serialize(payload),
            new UTF8Encoding(false));

        try
        {
            RunPython(PdfGeneratorSource, specPath);
            foreach (var spec in specs)
            {
                Assert.True(File.Exists(spec.Path), $"PDF 样本未生成：{spec.Path}");
            }
        }
        finally
        {
            TryDelete(specPath);
        }
    }

    private static void RunPython(string source, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = EngineClientOptions.ResolvePythonExecutable(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(source);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("python failed to start for PDF sample generation");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(30000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // 已经退出/无权杀
            }

            throw new InvalidOperationException($"PDF sample generation timed out; stdout={stdout} stderr={stderr}");
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"PDF sample generation failed (exit {process.ExitCode}): {stderr} {stdout}");
        }
    }

    private static string WriteStallProxy(string directory)
    {
        var path = Path.Combine(directory, "engine_cli_stall_proxy.py");
        File.WriteAllText(path, StallProxySource, new UTF8Encoding(false));
        return path;
    }

    // ------------------------------------------------------------
    // 进程计量 / 孤儿扫描
    // ------------------------------------------------------------
    private static (int Handles, long WorkingSet, long PrivateBytes) MeasureProcess(int pid)
    {
        using var process = Process.GetProcessById(pid);
        process.Refresh();
        return (process.HandleCount, process.WorkingSet64, process.PrivateMemorySize64);
    }

    private static (int Handles, long WorkingSet, long PrivateBytes) MeasureCurrentProcess()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        return (process.HandleCount, process.WorkingSet64, process.PrivateMemorySize64);
    }

    private static bool IsProcessRunning(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>按命令行含 engine_cli 过滤 python.exe（脚本/启动器桩/真解释器都会命中）。</summary>
    private static IReadOnlyList<(int Pid, string CommandLine)> EngineCliProcesses()
    {
        const string command =
            "Get-CimInstance Win32_Process -Filter \"Name='python.exe'\" | "
            + "Where-Object { $_.CommandLine -like '*engine_cli*' } | "
            + "ForEach-Object { \"$($_.ProcessId)`t$($_.CommandLine)\" }";

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(command);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("failed to start powershell for the orphan scan");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(20000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // ignore
            }

            throw new InvalidOperationException("orphan scan (powershell Get-CimInstance) timed out");
        }

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"orphan scan failed (exit {process.ExitCode}): {stderr}");
        }

        var results = new List<(int Pid, string CommandLine)>();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim('\r', ' ', '\t');
            if (trimmed.Length == 0)
            {
                continue;
            }

            var separator = trimmed.IndexOf('\t');
            var pidText = separator < 0 ? trimmed : trimmed[..separator];
            var commandLine = separator < 0 ? string.Empty : trimmed[(separator + 1)..];
            if (int.TryParse(pidText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
            {
                results.Add((pid, commandLine));
            }
        }

        return results;
    }

    // ------------------------------------------------------------
    // 基础工具
    // ------------------------------------------------------------
    private static EngineClient CreateRealEngine()
    {
        var options = EngineClientOptions.ForPythonEngine(RepositoryRoot);
        options.RequestTimeout = RequestTimeout;
        return new EngineClient(options);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "local_print_tool", "engine_cli.py")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            $"could not find repository root (local_print_tool/engine_cli.py) from {AppContext.BaseDirectory}");
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Delay(50);
        }

        return predicate();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // 留给系统临时目录清理
        }
        catch (UnauthorizedAccessException)
        {
            // 同上
        }
    }

    /// <summary>测试用的临时目录（Dispose 时尽力删除）。</summary>
    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "hn-pdf-robust-cs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
                // 文件仍被占用：留给系统临时目录清理
            }
            catch (UnauthorizedAccessException)
            {
                // 同上
            }
        }
    }

    // ------------------------------------------------------------
    // 现场生成样本 / 停顿中转的 python 源码（raw string：\n 原样写进文件）
    // ------------------------------------------------------------
    private const string PdfGeneratorSource = """
import json
import sys

import pymupdf

with open(sys.argv[1], encoding="utf-8") as handle:
    spec = json.load(handle)
for item in spec:
    doc = pymupdf.open()
    for index in range(int(item["pages"])):
        if index < int(item["landscape"]):
            doc.new_page(width=842, height=595)
        else:
            doc.new_page(width=595, height=842)
    doc.save(item["path"])
    doc.close()
""";

    private const string StallProxySource = """
#!/usr/bin/env python3
# pdf.inspect 稳健用例的停顿中转：协议与真引擎一致，仅「paths 含 STALL」永不回帧。
import json
import sys
import time

sys.path.insert(0, sys.argv[1])
import engine_cli  # noqa: E402

for raw in sys.stdin.buffer:
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError:
        text = ""
    request = None
    try:
        request = json.loads(text)
    except Exception:
        pass
    stalled = (
        isinstance(request, dict)
        and request.get("op") == "pdf.inspect"
        and isinstance((request.get("args") or {}).get("paths"), list)
        and "STALL" in (request.get("args") or {}).get("paths")
    )
    if stalled:
        time.sleep(3600)
        continue
    response = engine_cli.handle_line(text)
    if response is None:
        continue
    sys.stdout.buffer.write(
        (json.dumps(response, ensure_ascii=False, separators=(",", ":")) + "\n").encode("utf-8")
    )
    sys.stdout.buffer.flush()
""";
}


