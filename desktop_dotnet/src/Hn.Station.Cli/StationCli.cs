using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Station.Cli;

/// <summary>
/// 无头站点 CLI（严格对标 Python <c>local_print_tool/station/__main__.py</c>）：
/// --init-config / --check / --once / 常驻轮询、--dry-run 与 --log-level 覆盖、单实例锁。
/// 所有输出写入调用方传入的 TextWriter；stdout 只放结果（JSON / 提示），日志与错误走 stderr。
/// </summary>
public static class StationCli
{
    private const string Usage = """
        HN 常驻站点 CLI（方案 S 单面自动 + dry-run）

        用法：
          Hn.Station.Cli [选项]

        选项：
          --config <path>      站点配置 JSON 路径（默认 <可执行文件目录>/station_config.json）
          --dry-run            强制 dry_run=true
          --once               只跑一轮（拉单/出 PDF/回报）后退出
          --check              只校验配置/依赖/打印队列后退出（不联网、不领单、不打印）
          --init-config        生成默认配置后退出（已存在时需配 --force）
          --force              配合 --init-config 覆盖已有配置
          --station-id <v>     --init-config 时的站点 ID
          --token <v>          --init-config 时的设备 token
          --api-url <v>        --init-config 时的服务端地址
          --data-dir <v>       --init-config 时的数据目录
          --log-level <v>      覆盖配置里的日志级别（DEBUG/INFO/WARNING/ERROR/CRITICAL）
          -h, --help           显示帮助并退出
        """;

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private sealed class CliOptions
    {
        public string Config { get; set; } = "";
        public bool DryRun { get; set; }
        public bool Once { get; set; }
        public bool Check { get; set; }
        public bool InitConfig { get; set; }
        public bool Force { get; set; }
        public string StationId { get; set; } = "";
        public string Token { get; set; } = "";
        public string ApiUrl { get; set; } = "";
        public string DataDir { get; set; } = "";
        public string LogLevel { get; set; } = "";
    }

    private sealed record ParseResult(CliOptions? Options, bool ShowHelp, string? Error);

    public static int Run(string[] args, TextWriter? stdout = null, TextWriter? stderr = null, CancellationToken ct = default)
        => RunAsync(args, stdout, stderr, ct).GetAwaiter().GetResult();

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        CancellationToken ct = default)
    {
        var output = stdout ?? Console.Out;
        var error = stderr ?? Console.Error;

        var parsed = ParseArgs(args);
        if (parsed.ShowHelp)
        {
            output.WriteLine(Usage);
            Flush(output);
            return 0;
        }
        if (parsed.Error is not null)
        {
            error.WriteLine(parsed.Error);
            Flush(error);
            return 2;
        }
        var opts = parsed.Options!;

        var rawConfig = opts.Config ?? "";
        var path = string.IsNullOrEmpty(rawConfig)
            ? StationConfig.DefaultConfigPath()
            : rawConfig;

        if (opts.InitConfig)
        {
            return RunInitConfig(opts, path, output, error);
        }

        if (!File.Exists(path))
        {
            error.WriteLine($"配置文件不存在：{path}");
            error.WriteLine("先运行：Hn.Station.Cli --init-config");
            Flush(error);
            return 2;
        }

        StationConfig config;
        try
        {
            config = StationConfig.Load(path);
        }
        catch (Exception ex)
        {
            error.WriteLine($"配置加载失败：{ex.Message}");
            Flush(error);
            return 2;
        }

        if (opts.DryRun)
        {
            config.DryRun = true;
        }
        if (!string.IsNullOrEmpty(opts.LogLevel))
        {
            config.LogLevel = opts.LogLevel.Trim().ToUpperInvariant();
        }

        try
        {
            config.EnsureDirs();
        }
        catch (Exception ex)
        {
            error.WriteLine($"数据目录不可用：{ex.Message}");
            Flush(error);
            return 2;
        }

        if (opts.Check)
        {
            return RunCheck(config, output, error);
        }

        return await RunStationAsync(config, opts, output, error, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ 参数解析

    private static ParseResult ParseArgs(string[] args)
    {
        var options = new CliOptions();
        var list = args ?? Array.Empty<string>();
        for (var i = 0; i < list.Length; i++)
        {
            var arg = list[i] ?? "";
            if (arg is "-h" or "--help")
            {
                return new ParseResult(null, true, null);
            }
            if (arg == "--")
            {
                if (i + 1 < list.Length)
                {
                    return Error($"参数错误：无法识别的参数：{list[i + 1]}");
                }
                continue;
            }
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                return Error($"参数错误：无法识别的参数：{arg}");
            }

            string name;
            string? inlineValue = null;
            var eq = arg.IndexOf('=');
            if (eq >= 0)
            {
                name = arg[..eq];
                inlineValue = arg[(eq + 1)..];
            }
            else
            {
                name = arg;
            }

            switch (name)
            {
                case "--dry-run":
                case "--once":
                case "--check":
                case "--init-config":
                case "--force":
                    if (inlineValue is not null)
                    {
                        return Error($"参数错误：{name} 不接受值");
                    }
                    switch (name)
                    {
                        case "--dry-run": options.DryRun = true; break;
                        case "--once": options.Once = true; break;
                        case "--check": options.Check = true; break;
                        case "--init-config": options.InitConfig = true; break;
                        case "--force": options.Force = true; break;
                    }
                    break;

                case "--config":
                case "--station-id":
                case "--token":
                case "--api-url":
                case "--data-dir":
                case "--log-level":
                    string value;
                    if (inlineValue is not null)
                    {
                        value = inlineValue;
                    }
                    else
                    {
                        if (i + 1 >= list.Length)
                        {
                            return Error($"参数错误：参数 {name} 缺少值");
                        }
                        var next = list[i + 1] ?? "";
                        if (LooksLikeOption(next))
                        {
                            return Error($"参数错误：参数 {name} 缺少值");
                        }
                        value = next;
                        i++;
                    }
                    switch (name)
                    {
                        case "--config": options.Config = value; break;
                        case "--station-id": options.StationId = value; break;
                        case "--token": options.Token = value; break;
                        case "--api-url": options.ApiUrl = value; break;
                        case "--data-dir": options.DataDir = value; break;
                        case "--log-level": options.LogLevel = value; break;
                    }
                    break;

                default:
                    return Error($"参数错误：未知参数：{name}");
            }
        }
        return new ParseResult(options, false, null);
    }

    private static bool LooksLikeOption(string token) =>
        token.Length > 1 && token.StartsWith('-');

    private static ParseResult Error(string message) => new(null, false, message);

    // ------------------------------------------------------------------ --init-config

    private static int RunInitConfig(CliOptions opts, string path, TextWriter output, TextWriter error)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && !opts.Force)
        {
            error.WriteLine($"配置文件已存在：{path}（覆盖请加 --force）");
            Flush(error);
            return 2;
        }

        var config = new StationConfig
        {
            StationId = string.IsNullOrEmpty(opts.StationId) ? StationConfig.DefaultStationId : opts.StationId,
            StationName = "T3 dry-run station",
            ApiUrl = string.IsNullOrEmpty(opts.ApiUrl) ? StationConfig.DefaultApiUrl : opts.ApiUrl,
            Token = string.IsNullOrEmpty(opts.Token) ? StationConfig.DefaultToken : opts.Token,
            DryRun = true,
            DataDir = string.IsNullOrEmpty(opts.DataDir) ? "data" : opts.DataDir,
        };

        string saved;
        try
        {
            saved = config.Save(path);
        }
        catch (Exception ex)
        {
            error.WriteLine($"生成配置失败：{ex.Message}");
            Flush(error);
            return 2;
        }

        output.WriteLine($"已写入配置：{saved}");
        Flush(output);
        return 0;
    }

    // ------------------------------------------------------------------ --check

    private static int RunCheck(StationConfig config, TextWriter output, TextWriter error)
    {
        var result = new JsonObject
        {
            ["ok"] = true,
            ["dry_run"] = config.DryRun,
            ["printer_name"] = config.PrinterName,
            ["paper"] = config.Paper,
            ["data_dir"] = config.DataDirPath,
        };

        var ok = true;
        if (!config.DryRun)
        {
            string detail;
            try
            {
                using var printer = new RealStationPrinter(config.PrinterName, config.Paper);
                var checkedReady = printer.CheckReady();
                ok = checkedReady.Ok;
                detail = checkedReady.Detail ?? "";
            }
            catch (Exception ex)
            {
                ok = false;
                detail = $"{ex.GetType().Name}: {ex.Message}";
            }
            result["ok"] = ok;
            result["detail"] = detail;
        }

        output.WriteLine(result.ToJsonString(CompactJsonOptions));
        Flush(output);
        return ok ? 0 : 1;
    }

    // ------------------------------------------------------------------ 正常运行

    private static async Task<int> RunStationAsync(
        StationConfig config,
        CliOptions opts,
        TextWriter output,
        TextWriter error,
        CancellationToken ct)
    {
        using var logger = new DailyRollingStationLog(config.LogsDir, config.LogLevel, error);
        var lockPath = Path.Combine(config.DataDirPath, "station.lock");
        using var instanceLock = new SingleInstanceLock(lockPath);
        if (!instanceLock.TryAcquire(out _))
        {
            error.WriteLine($"已有站点实例在运行：{lockPath}");
            Flush(error);
            return 1;
        }

        logger.Info(
            $"站点启动：station_id={config.StationId} dry_run={(config.DryRun ? "true" : "false")} " +
            $"mode={(opts.Once ? "once" : "forever")}");

        StationLedger? ledger = null;
        CloudLink? cloud = null;
        try
        {
            ledger = new StationLedger(config.LedgerPath, config.StationId);
            cloud = new CloudLink(config, ledger);
            var runner = new StationRunner(config, ledger, cloud, log: logger);

            if (opts.Once)
            {
                try
                {
                    var summary = await runner.RunOnceAsync(flushForce: true, ct: ct).ConfigureAwait(false);
                    output.WriteLine(summary.ToJsonString());
                    Flush(output);
                    return 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    WriteStopped(error);
                    return 0;
                }
            }

            var cancelled = false;
            try
            {
                await runner.RunForeverAsync(ct).ConfigureAwait(false);
                cancelled = ct.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled = true;
            }

            if (cancelled)
            {
                WriteStopped(error);
            }
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            WriteStopped(error);
            return 0;
        }
        catch (Exception ex)
        {
            try
            {
                logger.Error($"站点运行失败：{ex}");
            }
            catch
            {
                // 日志失败不覆盖退出码
            }
            return 1;
        }
        finally
        {
            try
            {
                cloud?.Close();
            }
            catch
            {
                // 关闭异常不影响退出码
            }
            try
            {
                ledger?.Dispose();
            }
            catch
            {
                // 同上
            }
        }
    }

    private static void WriteStopped(TextWriter error)
    {
        try
        {
            error.WriteLine("已停止（KeyboardInterrupt）");
            Flush(error);
        }
        catch
        {
            // 忽略
        }
    }

    private static void Flush(TextWriter writer)
    {
        try
        {
            writer.Flush();
        }
        catch
        {
            // 忽略 flush 失败
        }
    }

    // ------------------------------------------------------------------ 单实例锁

    /// <summary>
    /// 进程级单实例锁：独占打开 &lt;data_dir&gt;/station.lock（FileShare.None）。
    /// 进程崩溃时由系统释放，不删除锁文件；退出时仅关闭句柄。
    /// </summary>
    private sealed class SingleInstanceLock : IDisposable
    {
        private readonly string _path;
        private FileStream? _stream;

        public SingleInstanceLock(string path)
        {
            _path = path;
        }

        public bool TryAcquire(out Exception? error)
        {
            error = null;
            if (_stream is not null)
            {
                return true;
            }
            FileStream? stream = null;
            try
            {
                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }
                stream = new FileStream(
                    _path,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None);
                if (stream.Length == 0)
                {
                    stream.WriteByte((byte)'1');
                    stream.Flush();
                }
                stream.Position = 0;
                _stream = stream;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex;
                try
                {
                    stream?.Dispose();
                }
                catch
                {
                    // 忽略
                }
                return false;
            }
        }

        public void Dispose()
        {
            var stream = Interlocked.Exchange(ref _stream, null);
            if (stream is null)
            {
                return;
            }
            try
            {
                stream.Dispose();
            }
            catch
            {
                // 忽略
            }
        }
    }
}
