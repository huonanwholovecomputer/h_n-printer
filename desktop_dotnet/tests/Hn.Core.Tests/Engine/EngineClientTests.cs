using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Hn.Engine.Client;

namespace Hn.Core.Tests.Engine;

/// <summary>
/// 引擎客户端验收：真引擎（python -m local_print_tool.engine_cli）跑通四个只读 op，
/// 假引擎（cmd.exe）覆盖 ENGINE_NOT_FOUND / ENGINE_DIED / TIMEOUT 三条失败路径。
///
/// 每个用例都有 10s 上限（<see cref="TestCap"/> + Fact.Timeout 兜底），CI 不会挂死。
/// </summary>
public sealed class EngineClientTests
{
    private static readonly TimeSpan TestCap = TimeSpan.FromSeconds(10);

    private static string RepositoryRoot { get; } = FindRepositoryRoot();

    private static EngineClient CreateRealEngine(TimeSpan? requestTimeout = null)
    {
        var options = EngineClientOptions.ForPythonEngine(RepositoryRoot);
        if (requestTimeout is not null)
        {
            options.RequestTimeout = requestTimeout.Value;
        }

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

    // ------------------------------------------------------------
    // 真引擎：四个只读 op
    // ------------------------------------------------------------

    [Fact(Timeout = 20000)]
    public async Task Ping_reports_identity_ops_and_pid()
    {
        using var client = CreateRealEngine();
        var ping = await client.PingAsync().WaitAsync(TestCap);

        Assert.Equal("python", ping.Engine);
        Assert.Equal("1", ping.Version);
        Assert.Equal(4, ping.ApiVersion);
        Assert.Equal(
            new[] { "ping", "plan.duplex", "sheets.count", "price.calc", "pdf.inspect", "stack.inspect", "queue.inspect" },
            ping.Ops.ToArray());
        Assert.True(ping.Pid > 0);
        // 注意：Windows 上 python.exe 可能是启动器桩（会再起一个真解释器子进程），
        // 所以 ping.pid 只保证「引擎进程号 > 0」，不强求等于 Process.Start 拿到的 launcher pid。
        Assert.False(client.HasExited);
    }

    [Fact(Timeout = 20000)]
    public async Task PlanDuplex_twelve_pages_matches_python_ordering()
    {
        using var client = CreateRealEngine();
        var request = new PlanDuplexRequest
        {
            Files = new List<PlanFileSpec>
            {
                new PlanFileSpec { Label = "doc.pdf", Pages = Enumerable.Range(1, 12).ToList() },
            },
        };

        var plan = await client.PlanDuplexAsync(request).WaitAsync(TestCap);

        Assert.Equal(6, plan.SheetCount);
        Assert.Equal(1, plan.Copies);
        Assert.Equal("odd", plan.First);
        Assert.True(plan.ReverseSecond);
        Assert.Equal(0, plan.BlankSlotsFirst);
        Assert.Equal(0, plan.BlankSlotsSecond);
        Assert.Empty(plan.Notes);
        Assert.Null(plan.FilePlans);

        Assert.Equal(new[] { 1, 3, 5, 7, 9, 11 }, plan.Sheets.Select(sheet => sheet.A!.Value).ToArray());
        Assert.Equal(new[] { 2, 4, 6, 8, 10, 12 }, plan.Sheets.Select(sheet => sheet.B!.Value).ToArray());
        Assert.All(plan.Sheets, sheet => Assert.True(sheet.Rot));

        Assert.Equal(new[] { 1, 3, 5, 7, 9, 11 }, plan.FirstPass.Select(slot => slot.Page!.Value).ToArray());
        Assert.Equal(new[] { 12, 10, 8, 6, 4, 2 }, plan.SecondPass.Select(slot => slot.Page!.Value).ToArray());
        Assert.Equal(new[] { 5, 4, 3, 2, 1, 0 }, plan.SecondPass.Select(slot => slot.Sheet).ToArray());
        Assert.All(plan.FirstPass, slot => Assert.False(slot.Rot));
    }

    [Fact(Timeout = 20000)]
    public async Task PlanDuplex_from_pages_splits_cover_as_simplex()
    {
        using var client = CreateRealEngine();
        var request = new PlanDuplexRequest
        {
            FromPages = new FromPagesSpec
            {
                Label = "cover.pdf",
                Pages = Enumerable.Range(1, 8).ToList(),
                SimplexPages = { 1 },
            },
        };

        var plan = await client.PlanDuplexAsync(request).WaitAsync(TestCap);

        Assert.Equal(5, plan.SheetCount);
        Assert.NotNull(plan.FilePlans);
        Assert.Equal(2, plan.FilePlans!.Count);
        Assert.False(plan.FilePlans[0].Duplex);
        Assert.Equal(new[] { 1 }, plan.FilePlans[0].Pages.ToArray());
        Assert.True(plan.FilePlans[1].Duplex);
        Assert.Equal(Enumerable.Range(2, 7).ToArray(), plan.FilePlans[1].Pages.ToArray());
        Assert.Null(plan.FilePlans[0].SecondRotate);

        Assert.Equal(1, plan.Sheets[0].A!.Value);
        Assert.Null(plan.Sheets[0].B);
        Assert.Equal(new[] { 1, 2, 4, 6, 8 }, plan.FirstPass.Select(slot => slot.Page!.Value).ToArray());
        Assert.Equal(new int?[] { null, 7, 5, 3, null }, plan.SecondPass.Select(slot => slot.Page).ToArray());
        Assert.Equal(2, plan.BlankSlotsSecond);
    }

    [Fact(Timeout = 20000)]
    public async Task CountSheets_separates_duplex_and_single_units()
    {
        using var client = CreateRealEngine();
        var result = await client.CountSheetsAsync(new SheetsCountRequest
        {
            Pages = Enumerable.Range(1, 10).ToList(),
            SimplexPages = { 1, 2 },
        }).WaitAsync(TestCap);

        Assert.Equal(6, result.SheetCount);
        Assert.Equal(4, result.DuplexSheets);
        Assert.Equal(2, result.SingleSheets);
        Assert.Equal(result.SheetCount, result.DuplexSheets + result.SingleSheets);
    }

    [Fact(Timeout = 20000)]
    public async Task CalcPrice_matches_python_pricing()
    {
        using var client = CreateRealEngine();

        var duplex = await client.CalcPriceAsync(new PriceRequest
        {
            PageCount = 12,
            Duplex = "on",
            SimplexPrice = 0.2,
            DuplexPrice = 0.3,
        }).WaitAsync(TestCap);
        Assert.Equal(1.8, duplex.Cost, 6);
        Assert.Equal("6张×0.30", duplex.Formula);

        var mixed = await client.CalcPriceAsync(new PriceRequest
        {
            PageCount = 8,
            Duplex = "on",
            SimplexPages = { 1 },
        }).WaitAsync(TestCap);
        Assert.Equal(1.3, mixed.Cost, 6);
        Assert.Equal("3张×0.30+2张×0.20", mixed.Formula);

        var copied = await client.CalcPriceAsync(new PriceRequest
        {
            PageCount = 5,
            Copies = 2,
            Duplex = "off",
        }).WaitAsync(TestCap);
        Assert.Equal(2.0, copied.Cost, 6);
        Assert.Equal("(5张×0.20)×2份", copied.Formula);
    }

    [Fact(Timeout = 20000)]
    public async Task Bad_request_is_passed_through_and_engine_stays_usable()
    {
        using var client = CreateRealEngine();

        var exception = await Assert.ThrowsAsync<EngineException>(
            () => client.CallAsync("printer.print", new { file = "x" }).WaitAsync(TestCap));

        Assert.Equal(EngineErrorCode.BadRequest, exception.Code);
        Assert.Contains("printer.print", exception.Message);

        // 坏请求之后引擎仍可服务（契约要求：坏行不崩、不退出）
        var ping = await client.PingAsync().WaitAsync(TestCap);
        Assert.Equal("python", ping.Engine);
        Assert.False(client.HasExited);
    }

    [Fact(Timeout = 20000)]
    public async Task Parallel_calls_are_serialized_by_the_client_lock()
    {
        using var client = CreateRealEngine();

        var pings = Enumerable.Range(0, 8).Select(_ => client.PingAsync()).ToArray();
        var results = await Task.WhenAll(pings).WaitAsync(TestCap);

        Assert.Equal(8, results.Length);
        Assert.All(results, ping => Assert.Equal("python", ping.Engine));
        Assert.Single(results.Select(ping => ping.Pid).Distinct());
    }

    // ------------------------------------------------------------
    // 假引擎：三条失败路径（不依赖真 python）
    // ------------------------------------------------------------

    [Fact(Timeout = 20000)]
    public async Task Engine_not_found_when_executable_is_missing()
    {
        var options = new EngineClientOptions
        {
            FileName = Path.Combine(RepositoryRoot, "no-such-engine-executable.exe"),
            WorkingDirectory = RepositoryRoot,
            RequestTimeout = TimeSpan.FromSeconds(2),
        };
        using var client = new EngineClient(options);

        var stopwatch = Stopwatch.StartNew();
        var exception = await Assert.ThrowsAsync<EngineException>(
            () => client.PingAsync().WaitAsync(TestCap));
        stopwatch.Stop();

        Assert.Equal(EngineErrorCode.EngineNotFound, exception.Code);
        Assert.Contains("no-such-engine-executable", exception.Message);
        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0, 5);
        Assert.True(client.HasExited);
    }

    [Fact(Timeout = 20000)]
    public async Task Unavailable_reason_reports_not_found_without_spawning()
    {
        var options = new EngineClientOptions
        {
            FileName = Path.Combine(RepositoryRoot, "no-such-engine-executable.exe"),
            WorkingDirectory = RepositoryRoot,
            RequestTimeout = TimeSpan.FromSeconds(2),
            // 调用方（EngineGateway）已探测失败时传这个：不该再 spawn，秒回可操作提示。
            UnavailableReason = "找不到引擎仓库根（HINT-HN_REPO_ROOT）",
        };
        using var client = new EngineClient(options);

        var stopwatch = Stopwatch.StartNew();
        var exception = await Assert.ThrowsAsync<EngineException>(
            () => client.PingAsync().WaitAsync(TestCap));
        stopwatch.Stop();

        Assert.Equal(EngineErrorCode.EngineNotFound, exception.Code);
        Assert.Contains("HINT-HN_REPO_ROOT", exception.Message);
        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0, 1);
        Assert.True(client.HasExited);
    }

    [Fact(Timeout = 30000)]
    public async Task Missing_repo_next_to_cwd_reports_not_found_not_died()
    {
        // 发布目录场景：cwd 里没有 local_print_tool/engine_cli.py ⇒ Python 报 ModuleNotFoundError。
        // 这必须映射成 ENGINE_NOT_FOUND + 仓库根提示，而不是 ENGINE_DIED（后者会把人引向「依赖缺失」）。
        using var temp = new TempDirectory();
        var options = EngineClientOptions.ForPythonEngine(temp.Path);
        options.RequestTimeout = TimeSpan.FromSeconds(5);
        options.EnvironmentVariables = new Dictionary<string, string> { ["PYTHONPATH"] = string.Empty };
        using var client = new EngineClient(options);

        var exception = await Assert.ThrowsAsync<EngineException>(
            () => client.PingAsync().WaitAsync(TimeSpan.FromSeconds(15)));

        Assert.Equal(EngineErrorCode.EngineNotFound, exception.Code);
        Assert.Contains("local_print_tool/engine_cli.py", exception.Message);
        Assert.Contains("HN_REPO_ROOT", exception.Message);
        Assert.NotNull(exception.StderrTail);
        Assert.Contains("ModuleNotFoundError", exception.StderrTail!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 20000)]
    public async Task Engine_died_when_process_exits_before_answering()
    {
        var options = new EngineClientOptions
        {
            FileName = "cmd.exe",
            WorkingDirectory = RepositoryRoot,
            RequestTimeout = TimeSpan.FromSeconds(2),
        };
        options.Arguments.Add("/c");
        options.Arguments.Add("exit 3");
        using var client = new EngineClient(options);

        var exception = await Assert.ThrowsAsync<EngineException>(
            () => client.PingAsync().WaitAsync(TestCap));

        Assert.Equal(EngineErrorCode.EngineDied, exception.Code);
        Assert.Equal(3, exception.ExitCode);
        Assert.True(client.HasExited);
    }

    [Fact(Timeout = 20000)]
    public async Task Timeout_kills_the_process_tree_instead_of_hanging()
    {
        var options = new EngineClientOptions
        {
            FileName = "cmd.exe",
            WorkingDirectory = RepositoryRoot,
            RequestTimeout = TimeSpan.FromMilliseconds(500),
        };
        options.Arguments.Add("/c");
        options.Arguments.Add("ping -n 61 127.0.0.1 > nul");
        using var client = new EngineClient(options);

        var stopwatch = Stopwatch.StartNew();
        var exception = await Assert.ThrowsAsync<EngineException>(
            () => client.PingAsync().WaitAsync(TestCap));
        stopwatch.Stop();

        Assert.Equal(EngineErrorCode.Timeout, exception.Code);
        Assert.InRange(stopwatch.ElapsedMilliseconds, 300, 5000);
        Assert.True(
            await WaitUntilAsync(() => client.HasExited, TimeSpan.FromSeconds(5)),
            "TIMEOUT 之后必须把引擎进程杀掉，不能留孤儿");
    }

    [Fact(Timeout = 20000)]
    public async Task Dispose_kills_the_engine_process()
    {
        var client = CreateRealEngine();
        var ping = await client.PingAsync().WaitAsync(TestCap);
        var pid = ping.Pid;
        Assert.True(IsProcessRunning(pid), $"引擎进程 {pid} 应该在跑");

        client.Dispose();

        Assert.True(
            await WaitUntilAsync(() => !IsProcessRunning(pid), TimeSpan.FromSeconds(5)),
            $"Dispose 之后进程 {pid} 必须已退出（不留孤儿 python）");
    }

    // ------------------------------------------------------------
    // 契约文件与引擎能力表一致
    // ------------------------------------------------------------

    [Fact(Timeout = 20000)]
    public async Task Contract_json_ops_match_ping_and_expose_no_print_op()
    {
        var contractPath = Path.Combine(
            RepositoryRoot, "desktop_dotnet", "contract", "engine-api.v1.json");
        Assert.True(File.Exists(contractPath), $"契约文件不存在：{contractPath}");

        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(contractPath));
        var contractOps = document.RootElement
            .GetProperty("ops")
            .EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(0, document.RootElement.GetProperty("printOps").GetArrayLength());
        Assert.DoesNotContain(
            contractOps,
            op => op.Contains("print", StringComparison.OrdinalIgnoreCase));

        using var client = CreateRealEngine();
        var ping = await client.PingAsync().WaitAsync(TestCap);
        Assert.Equal(contractOps, ping.Ops.OrderBy(name => name, StringComparer.Ordinal).ToArray());
    }

    // ------------------------------------------------------------
    // pdf.inspect：样本用 PyMuPDF 现场生成（不手写 PDF 字节）
    // ------------------------------------------------------------

    [Fact(Timeout = 30000)]
    public async Task InspectPdf_reports_pages_and_landscape_pages()
    {
        using var temp = new TempDirectory();
        var threePages = CreatePdf(temp.Path, "three.pdf", 3);
        var landscape = CreatePdf(temp.Path, "landscape.pdf", 4, landscapePages: 2);
        using var client = CreateRealEngine();

        var result = await client
            .InspectPdfAsync(new[] { threePages, landscape })
            .WaitAsync(TestCap);

        Assert.Equal(2, result.Items.Count);

        Assert.Equal(threePages, result.Items[0].Path);
        Assert.Equal(3, result.Items[0].Pages);
        Assert.Empty(result.Items[0].LandscapePages);
        Assert.False(result.Items[0].Encrypted);
        Assert.Null(result.Items[0].Error);
        Assert.True(result.Items[0].ElapsedMs >= 0);

        Assert.Equal(landscape, result.Items[1].Path);
        Assert.Equal(4, result.Items[1].Pages);
        Assert.Equal(new[] { 1, 2 }, result.Items[1].LandscapePages);
        Assert.Null(result.Items[1].Error);
    }

    [Fact(Timeout = 30000)]
    public async Task InspectPdf_keeps_items_when_a_path_is_bad()
    {
        using var temp = new TempDirectory();
        var good = CreatePdf(temp.Path, "good.pdf", 1);
        var missing = System.IO.Path.Combine(temp.Path, "missing.pdf");
        using var client = CreateRealEngine();

        var result = await client
            .InspectPdfAsync(new[] { good, missing })
            .WaitAsync(TestCap);

        Assert.Equal(2, result.Items.Count);
        Assert.Null(result.Items[0].Error);
        Assert.Equal(1, result.Items[0].Pages);

        Assert.Equal(missing, result.Items[1].Path);
        Assert.NotNull(result.Items[1].Error);
        Assert.Equal("NOT_FOUND", result.Items[1].Error!.Code);
        Assert.Null(result.Items[1].Pages);
    }

    [Fact(Timeout = 30000)]
    public async Task InspectPdf_flags_encrypted_and_corrupt_items()
    {
        using var temp = new TempDirectory();
        var encrypted = CreatePdf(temp.Path, "encrypted.pdf", 1, encrypt: true);
        var corrupt = System.IO.Path.Combine(temp.Path, "corrupt.pdf");
        File.WriteAllBytes(corrupt, new byte[200]);
        using var client = CreateRealEngine();

        var result = await client
            .InspectPdfAsync(new[] { encrypted, corrupt })
            .WaitAsync(TestCap);

        Assert.Equal(2, result.Items.Count);
        Assert.Equal("ENCRYPTED", result.Items[0].Error!.Code);
        Assert.True(result.Items[0].Encrypted);
        Assert.Null(result.Items[0].Pages);

        Assert.Equal("CORRUPT", result.Items[1].Error!.Code);
        Assert.Null(result.Items[1].Pages);
    }

    // ------------------------------------------------------------
    // 小工具
    // ------------------------------------------------------------

    /// <summary>用 PyMuPDF 现场生成样本 PDF（真字节，不手写）。</summary>
    private static string CreatePdf(
        string directory,
        string fileName,
        int pageCount,
        int landscapePages = 0,
        bool encrypt = false)
    {
        var path = System.IO.Path.Combine(directory, fileName);
        const string script =
            "import sys, pymupdf\n" +
            "out, pages, landscape, encrypt = sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4])\n" +
            "doc = pymupdf.open()\n" +
            "for index in range(pages):\n" +
            "    if index < landscape:\n" +
            "        doc.new_page(width=842, height=595)\n" +
            "    else:\n" +
            "        doc.new_page(width=595, height=842)\n" +
            "if encrypt:\n" +
            "    doc.save(out, encryption=pymupdf.PDF_ENCRYPT_AES_256, owner_pw='owner', user_pw='user')\n" +
            "else:\n" +
            "    doc.save(out)\n" +
            "doc.close()\n";

        var startInfo = new ProcessStartInfo
        {
            FileName = EngineClientOptions.ResolvePythonExecutable(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(script);
        startInfo.ArgumentList.Add(path);
        startInfo.ArgumentList.Add(pageCount.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(landscapePages.ToString(CultureInfo.InvariantCulture));
        startInfo.ArgumentList.Add(encrypt ? "1" : "0");

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("python failed to start for PDF sample generation");
        if (!process.WaitForExit(20000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
                // 已经退出/无权杀：下面按超时失败处理
            }

            throw new InvalidOperationException($"PDF sample generation timed out: {path}");
        }

        var stderr = process.StandardError.ReadToEnd();
        var stdout = process.StandardOutput.ReadToEnd();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"PDF sample generation failed (exit {process.ExitCode}): {stderr} {stdout}");
        }

        Assert.True(File.Exists(path), $"PDF 样本未生成：{path}");
        return path;
    }

    /// <summary>测试用的临时目录（Dispose 时尽力删除）。</summary>
    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "hn-engine-tests-" + Guid.NewGuid().ToString("N"));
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

    private static bool IsProcessRunning(int pid)
    {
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
}
