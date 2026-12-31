using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Station.Cli;

namespace Hn.Station.Tests;

public class M5CliTests
{
    // ------------------------------------------------------------------ 测试辅助

    private static async Task<(int Code, string Out, string Err)> RunCliAsync(
        string[] args,
        CancellationToken ct = default)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await StationCli.RunAsync(args, stdout, stderr, ct);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static string WriteConfig(
        TempDir temp,
        Action<StationConfig>? configure = null,
        string name = "station_config.json")
    {
        var path = Path.Combine(temp.Path, name);
        var config = new StationConfig
        {
            StationId = "STATION-CLI-TEST-01",
            StationName = "CLI test",
            ApiUrl = "http://127.0.0.1:1",
            Token = "test-token-cli",
            DryRun = true,
            DataDir = Path.Combine(temp.Path, "data"),
            PollIntervalSeconds = 0.05,
            HttpTimeoutSeconds = 1.0,
        };
        configure?.Invoke(config);
        config.Save(path);
        return path;
    }

    private static JsonObject ParseObject(string text) =>
        Assert.IsType<JsonObject>(JsonNode.Parse(text.Trim()));

    private static byte[] ReadNoBom(string path) => File.ReadAllBytes(path);

    private static void AssertUtf8NoBom(byte[] bytes) =>
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);

    // ------------------------------------------------------------------ 最小本地 HTTP mock（只绑定回环）

    private sealed class MiniRequest
    {
        public string Method { get; init; } = "";
        public string Target { get; init; } = "";
        public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        public byte[] Body { get; init; } = Array.Empty<byte>();
    }

    private sealed class MiniResponse
    {
        public int Status { get; init; } = 200;
        public string Body { get; init; } = "{\"success\":true}";
    }

    private sealed class MiniHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly Func<MiniRequest, MiniResponse> _handler;
        private readonly object _gate = new();
        private readonly List<MiniRequest> _requests = new();

        public MiniHttpServer(Func<MiniRequest, MiniResponse> handler)
        {
            _handler = handler;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public int Port { get; }

        public string BaseUrl => $"http://127.0.0.1:{Port}";

        public IReadOnlyList<MiniRequest> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToList();
                }
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await HandleClientAsync(client).ConfigureAwait(false);
                    }
                    catch
                    {
                        // 客户端断开/测试关闭服务器
                    }
                    finally
                    {
                        client.Dispose();
                    }
                });
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            var stream = client.GetStream();
            var headerBytes = new List<byte>(1024);
            var one = new byte[1];
            while (true)
            {
                var read = await stream.ReadAsync(one.AsMemory(0, 1), _cts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    return;
                }
                headerBytes.Add(one[0]);
                var n = headerBytes.Count;
                if (n >= 4 && headerBytes[n - 4] == (byte)'\r' && headerBytes[n - 3] == (byte)'\n'
                    && headerBytes[n - 2] == (byte)'\r' && headerBytes[n - 1] == (byte)'\n')
                {
                    break;
                }
                if (headerBytes.Count > 64 * 1024)
                {
                    return;
                }
            }

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
            {
                return;
            }
            var requestLine = lines[0].Split(' ');
            if (requestLine.Length < 2)
            {
                return;
            }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 1; i < lines.Length; i++)
            {
                var index = lines[i].IndexOf(':');
                if (index > 0)
                {
                    headers[lines[i][..index].Trim()] = lines[i][(index + 1)..].Trim();
                }
            }

            var body = Array.Empty<byte>();
            if (headers.TryGetValue("Content-Length", out var lengthText)
                && int.TryParse(lengthText, out var length) && length > 0)
            {
                body = new byte[length];
                var offset = 0;
                while (offset < length)
                {
                    var read = await stream.ReadAsync(body.AsMemory(offset, length - offset), _cts.Token)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }
                    offset += read;
                }
                if (offset < length)
                {
                    body = body[..offset];
                }
            }

            var request = new MiniRequest
            {
                Method = requestLine[0],
                Target = requestLine[1],
                Headers = headers,
                Body = body,
            };
            lock (_gate)
            {
                _requests.Add(request);
            }

            var response = _handler(request);
            var bodyBytes = Encoding.UTF8.GetBytes(response.Body);
            var builder = new StringBuilder();
            builder.Append($"HTTP/1.1 {response.Status} {ReasonPhrase(response.Status)}\r\n");
            builder.Append("Content-Type: application/json; charset=utf-8\r\n");
            builder.Append($"Content-Length: {bodyBytes.Length}\r\n");
            builder.Append("Connection: close\r\n\r\n");
            var head = Encoding.ASCII.GetBytes(builder.ToString());
            await stream.WriteAsync(head, _cts.Token).ConfigureAwait(false);
            if (bodyBytes.Length > 0)
            {
                await stream.WriteAsync(bodyBytes, _cts.Token).ConfigureAwait(false);
            }
            await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
        }

        private static string ReasonPhrase(int status) => status switch
        {
            200 => "OK",
            404 => "Not Found",
            500 => "Internal Server Error",
            _ => "Status",
        };

        public void Dispose()
        {
            _cts.Cancel();
            try
            {
                _listener.Stop();
            }
            catch
            {
                // 清理失败不影响断言
            }
            try
            {
                _acceptLoop.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // 忽略
            }
            _cts.Dispose();
        }
    }

    private static MiniHttpServer NewStationMockServer() => new(request =>
    {
        var path = request.Target.Split('?')[0];
        if (request.Method == "GET" && path == "/api/pull_queued_orders")
        {
            return new MiniResponse
            {
                Body = "{\"success\":true,\"orders\":[],\"count\":0,\"take_orders\":true}",
            };
        }
        if (request.Method == "GET" && path == "/api/station/commands")
        {
            return new MiniResponse { Body = "{\"success\":true,\"commands\":[]}" };
        }
        return new MiniResponse { Body = "{\"success\":true}" };
    });

    // ------------------------------------------------------------------ 1. --init-config / 参数解析

    [Fact]
    public async Task InitConfig_Default_CreatesExpectedJson_NoDataDir_NoBom()
    {
        using var temp = new TempDir();
        var cfgPath = Path.Combine(temp.Path, "nested", "station_config.json");

        var (code, stdout, stderr) = await RunCliAsync(new[] { "--init-config", "--config", cfgPath });

        Assert.Equal(0, code);
        Assert.Contains("已写入配置：", stdout);
        Assert.Equal("", stderr);
        Assert.True(File.Exists(cfgPath));

        var bytes = ReadNoBom(cfgPath);
        AssertUtf8NoBom(bytes);
        var json = Assert.IsType<JsonObject>(JsonNode.Parse(Encoding.UTF8.GetString(bytes)));
        Assert.True(json["dry_run"]!.GetValue<bool>());
        Assert.Equal("T3 dry-run station", json["station_name"]!.GetValue<string>());
        Assert.Equal(StationConfig.DefaultStationId, json["station_id"]!.GetValue<string>());
        Assert.Equal(StationConfig.DefaultApiUrl, json["api_url"]!.GetValue<string>());
        Assert.Equal(StationConfig.DefaultToken, json["token"]!.GetValue<string>());
        Assert.Equal("data", json["data_dir"]!.GetValue<string>());
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(cfgPath)!, "data")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(cfgPath)!, "station.lock")));
    }

    [Fact]
    public async Task InitConfig_ExistingWithoutForce_Returns2_ContentUnchanged_ForceOverwrites()
    {
        using var temp = new TempDir();
        var cfgPath = Path.Combine(temp.Path, "station_config.json");

        var first = await RunCliAsync(new[] { "--init-config", "--config", cfgPath });
        Assert.Equal(0, first.Code);
        var original = File.ReadAllText(cfgPath, Encoding.UTF8);

        var second = await RunCliAsync(new[]
        {
            "--init-config", "--config", cfgPath, "--station-id", "STATION-NEW-1",
        });
        Assert.Equal(2, second.Code);
        Assert.Equal("", second.Out);
        Assert.Contains($"配置文件已存在：{cfgPath}", second.Err);
        Assert.Contains("覆盖请加 --force", second.Err);
        Assert.Equal(original, File.ReadAllText(cfgPath, Encoding.UTF8));

        var forced = await RunCliAsync(new[]
        {
            "--init-config", "--config", cfgPath, "--force",
            "--station-id", "STATION-NEW-1",
            "--token", "tok-custom",
            "--api-url", "http://localhost:5000",
            "--data-dir", "customdata",
        });
        Assert.Equal(0, forced.Code);
        Assert.Contains("已写入配置：", forced.Out);
        Assert.Equal("", forced.Err);

        var json = ParseObject(File.ReadAllText(cfgPath, Encoding.UTF8));
        Assert.Equal("STATION-NEW-1", json["station_id"]!.GetValue<string>());
        Assert.Equal("tok-custom", json["token"]!.GetValue<string>());
        Assert.Equal("http://localhost:5000", json["api_url"]!.GetValue<string>());
        Assert.Equal("customdata", json["data_dir"]!.GetValue<string>());
        Assert.Equal("T3 dry-run station", json["station_name"]!.GetValue<string>());
        Assert.True(json["dry_run"]!.GetValue<bool>());
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "customdata")));
    }

    [Fact]
    public async Task InitConfig_InvalidInput_Returns2_NoFileWritten()
    {
        using var temp = new TempDir();

        var badId = Path.Combine(temp.Path, "bad-id.json");
        var r1 = await RunCliAsync(new[]
        {
            "--init-config", "--config", badId, "--station-id", "bad id!",
        });
        Assert.Equal(2, r1.Code);
        Assert.Equal("", r1.Out);
        Assert.Contains("生成配置失败：", r1.Err);
        Assert.False(File.Exists(badId));

        var remote = Path.Combine(temp.Path, "remote.json");
        var r2 = await RunCliAsync(new[]
        {
            "--init-config", "--config", remote, "--api-url", "http://192.0.2.10:5000",
        });
        Assert.Equal(2, r2.Code);
        Assert.Equal("", r2.Out);
        Assert.Contains("生成配置失败：", r2.Err);
        Assert.False(File.Exists(remote));

        // 覆盖已有配置失败时不破坏原文件
        var existing = Path.Combine(temp.Path, "existing.json");
        Assert.Equal(0, (await RunCliAsync(new[] { "--init-config", "--config", existing })).Code);
        var before = File.ReadAllText(existing, Encoding.UTF8);
        var r3 = await RunCliAsync(new[]
        {
            "--init-config", "--config", existing, "--force", "--station-id", "bad id!",
        });
        Assert.Equal(2, r3.Code);
        Assert.Contains("生成配置失败：", r3.Err);
        Assert.Equal(before, File.ReadAllText(existing, Encoding.UTF8));
    }

    [Fact]
    public async Task Arguments_MissingValue_Unknown_Help_ReturnExpectedCodes()
    {
        var missing = await RunCliAsync(new[] { "--config" });
        Assert.Equal(2, missing.Code);
        Assert.Equal("", missing.Out);
        Assert.Contains("缺少值", missing.Err);

        var missingNextIsOption = await RunCliAsync(new[] { "--config", "--check" });
        Assert.Equal(2, missingNextIsOption.Code);
        Assert.Contains("缺少值", missingNextIsOption.Err);

        var unknown = await RunCliAsync(new[] { "--bogus" });
        Assert.Equal(2, unknown.Code);
        Assert.Equal("", unknown.Out);
        Assert.Contains("未知参数：--bogus", unknown.Err);

        var positional = await RunCliAsync(new[] { "positional" });
        Assert.Equal(2, positional.Code);
        Assert.Contains("无法识别的参数", positional.Err);

        var boolWithValue = await RunCliAsync(new[] { "--once=true" });
        Assert.Equal(2, boolWithValue.Code);
        Assert.Contains("不接受值", boolWithValue.Err);

        var help = await RunCliAsync(new[] { "--help" });
        Assert.Equal(0, help.Code);
        Assert.Contains("--init-config", help.Out);
        Assert.Contains("--log-level", help.Out);
        Assert.Equal("", help.Err);

        var helpShort = await RunCliAsync(new[] { "-h" });
        Assert.Equal(0, helpShort.Code);
        Assert.Contains("用法", helpShort.Out);

        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        Assert.Equal(0, StationCli.Run(new[] { "--help" }, outWriter, errWriter));
        Assert.Contains("用法", outWriter.ToString());
        Assert.Equal("", errWriter.ToString());

        var equalsForm = await RunCliAsync(new[] { "--help", "--config=whatever" });
        Assert.Equal(0, equalsForm.Code);
    }

    // ------------------------------------------------------------------ 2. 配置错误

    [Fact]
    public async Task ConfigErrors_Missing_BadJson_TypeError_NoPrinter_Return2()
    {
        using var temp = new TempDir();

        var missingPath = Path.Combine(temp.Path, "nope.json");
        var r1 = await RunCliAsync(new[] { "--config", missingPath, "--check" });
        Assert.Equal(2, r1.Code);
        Assert.Equal("", r1.Out);
        Assert.Contains($"配置文件不存在：{missingPath}", r1.Err);

        var badJsonPath = Path.Combine(temp.Path, "bad.json");
        File.WriteAllText(badJsonPath, "{not json", new UTF8Encoding(false));
        var r2 = await RunCliAsync(new[] { "--config", badJsonPath, "--check" });
        Assert.Equal(2, r2.Code);
        Assert.Equal("", r2.Out);
        Assert.Contains("配置加载失败：", r2.Err);

        var badTypePath = Path.Combine(temp.Path, "bad-type.json");
        File.WriteAllText(
            badTypePath,
            "{\"station_id\":\"STATION-X-1\",\"token\":\"t\",\"api_url\":\"http://127.0.0.1:5000\",\"dry_run\":\"yes\"}",
            new UTF8Encoding(false));
        var r3 = await RunCliAsync(new[] { "--config", badTypePath, "--check" });
        Assert.Equal(2, r3.Code);
        Assert.Equal("", r3.Out);
        Assert.Contains("配置加载失败：", r3.Err);

        var noPrinterPath = Path.Combine(temp.Path, "no-printer.json");
        File.WriteAllText(
            noPrinterPath,
            "{\"station_id\":\"STATION-X-1\",\"token\":\"t\",\"api_url\":\"http://127.0.0.1:5000\",\"dry_run\":false,\"printer_name\":\"\"}",
            new UTF8Encoding(false));
        var r4 = await RunCliAsync(new[] { "--config", noPrinterPath, "--check" });
        Assert.Equal(2, r4.Code);
        Assert.Equal("", r4.Out);
        Assert.Contains("配置加载失败：", r4.Err);

        var arrayPath = Path.Combine(temp.Path, "array.json");
        File.WriteAllText(arrayPath, "[]", new UTF8Encoding(false));
        var r5 = await RunCliAsync(new[] { "--config", arrayPath, "--check" });
        Assert.Equal(2, r5.Code);
        Assert.Equal("", r5.Out);
        Assert.Contains("配置加载失败：", r5.Err);
    }

    // ------------------------------------------------------------------ 3. --check

    [Fact]
    public async Task Check_DryRun_CompactSingleLineJson_NoLockNoLedger()
    {
        using var temp = new TempDir();
        var dataDir = Path.Combine(temp.Path, "数据");
        var cfg = WriteConfig(temp, c =>
        {
            c.ApiUrl = "http://127.0.0.1:1";
            c.DryRun = true;
            c.PrinterName = "";
            c.Paper = "A4";
            c.DataDir = dataDir;
        });

        var (code, stdout, stderr) = await RunCliAsync(new[] { "--config", cfg, "--check" });

        Assert.Equal(0, code);
        Assert.Equal("", stderr);
        var trimmed = stdout.TrimEnd('\r', '\n');
        Assert.DoesNotContain("\n", trimmed);
        Assert.DoesNotContain("\r", trimmed);
        Assert.Contains("数据", trimmed); // UTF-8 中文不转义
        Assert.Contains("\"ok\":true", trimmed);

        var obj = Assert.IsType<JsonObject>(JsonNode.Parse(trimmed));
        Assert.True(obj["ok"]!.GetValue<bool>());
        Assert.True(obj["dry_run"]!.GetValue<bool>());
        Assert.Equal("", obj["printer_name"]!.GetValue<string>());
        Assert.Equal("A4", obj["paper"]!.GetValue<string>());
        Assert.Equal(Path.GetFullPath(dataDir), obj["data_dir"]!.GetValue<string>());
        Assert.False(obj.ContainsKey("detail"));

        Assert.False(File.Exists(Path.Combine(dataDir, "station_ledger.sqlite3")));
        Assert.False(File.Exists(Path.Combine(dataDir, "station.lock")));
        Assert.False(File.Exists(Path.Combine(dataDir, "logs", "station.log")));
    }

    [Fact]
    public async Task Check_RealMode_MissingQueue_Returns1WithNonEmptyDetail()
    {
        using var temp = new TempDir();
        var dataDir = Path.Combine(temp.Path, "data");
        var queueName = "HN-NO-SUCH-QUEUE-" + Guid.NewGuid().ToString("N");
        var cfg = WriteConfig(temp, c =>
        {
            c.DryRun = false;
            c.PrinterName = queueName;
            c.Paper = "A4";
            c.DataDir = dataDir;
        });

        var (code, stdout, stderr) = await RunCliAsync(new[] { "--config", cfg, "--check" });

        Assert.Equal(1, code);
        Assert.Equal("", stderr);
        var trimmed = stdout.TrimEnd('\r', '\n');
        Assert.DoesNotContain("\n", trimmed);
        var obj = Assert.IsType<JsonObject>(JsonNode.Parse(trimmed));
        Assert.False(obj["ok"]!.GetValue<bool>());
        Assert.False(obj["dry_run"]!.GetValue<bool>());
        Assert.Equal(queueName, obj["printer_name"]!.GetValue<string>());
        Assert.Equal("A4", obj["paper"]!.GetValue<string>());
        Assert.Equal(Path.GetFullPath(dataDir), obj["data_dir"]!.GetValue<string>());
        var detail = obj["detail"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(detail));

        Assert.False(File.Exists(Path.Combine(dataDir, "station.lock")));
        Assert.False(File.Exists(Path.Combine(dataDir, "station_ledger.sqlite3")));
    }

    [Fact]
    public async Task Check_DryRunFlag_OverridesConfigDryRunFalse()
    {
        using var temp = new TempDir();
        var queueName = "HN-NO-SUCH-QUEUE-" + Guid.NewGuid().ToString("N");
        var cfg = WriteConfig(temp, c =>
        {
            c.DryRun = false;
            c.PrinterName = queueName;
            c.DataDir = Path.Combine(temp.Path, "data");
        });

        var (code, stdout, stderr) = await RunCliAsync(new[] { "--config", cfg, "--check", "--dry-run" });

        Assert.Equal(0, code);
        Assert.Equal("", stderr);
        var obj = ParseObject(stdout);
        Assert.True(obj["ok"]!.GetValue<bool>());
        Assert.True(obj["dry_run"]!.GetValue<bool>());
        Assert.False(obj.ContainsKey("detail"));
    }

    // ------------------------------------------------------------------ 4. --once 网络不可达

    [Fact]
    public async Task Once_NetworkUnreachable_Returns0WithSummaryJson_Logs_Ledger_LockReleased()
    {
        using var temp = new TempDir();
        var dataDir = Path.Combine(temp.Path, "data");
        var cfg = WriteConfig(temp, c =>
        {
            c.ApiUrl = "http://127.0.0.1:1";
            c.DryRun = true;
            c.DataDir = dataDir;
            c.PollIntervalSeconds = 0.05;
            c.HttpTimeoutSeconds = 1.0;
            c.LogLevel = "INFO";
        });

        var (code, stdout, stderr) = await RunCliAsync(new[] { "--config", cfg, "--once" });

        Assert.Equal(0, code);
        var json = Assert.IsType<JsonObject>(JsonNode.Parse(stdout.Trim()));
        foreach (var key in new[]
                 {
                     "polled", "printed", "skipped", "repaired", "failed",
                     "reports_sent", "reports_pending", "pull_error", "outcomes",
                 })
        {
            Assert.True(json.ContainsKey(key), $"summary 缺少键：{key}");
        }
        Assert.False(string.IsNullOrWhiteSpace(json["pull_error"]!.GetValue<string>()));
        Assert.Equal(0, json["polled"]!.GetValue<int>());
        Assert.Equal(0, json["printed"]!.GetValue<int>());
        Assert.IsType<JsonArray>(json["outcomes"]);

        Assert.True(File.Exists(Path.Combine(dataDir, "station_ledger.sqlite3")));
        var logPath = Path.Combine(dataDir, "logs", "station.log");
        Assert.True(File.Exists(logPath));
        var logText = File.ReadAllText(logPath, Encoding.UTF8);
        Assert.Matches(
            @"(?m)^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} (DEBUG|INFO|WARNING|ERROR|CRITICAL) ",
            logText);
        Assert.Contains("\"pull_error\"", stdout); // summary 使用下划线字段
        Assert.Contains("\"reports_sent\"", stdout);
        Assert.Contains("\"outcomes\"", stdout);
        Assert.DoesNotContain(" INFO ", stdout);
        Assert.DoesNotContain("\"polled\"", stderr);

        var lockPath = Path.Combine(dataDir, "station.lock");
        Assert.True(File.Exists(lockPath));
        using (var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.True(probe.Length > 0);
        }
    }

    // ------------------------------------------------------------------ 5. --once 锁占用

    [Fact]
    public async Task Once_LockOccupied_Returns1_ThenRunsAfterRelease()
    {
        using var temp = new TempDir();
        var dataDir = Path.Combine(temp.Path, "data");
        Directory.CreateDirectory(dataDir);
        var cfg = WriteConfig(temp, c =>
        {
            c.ApiUrl = "http://127.0.0.1:1";
            c.DataDir = dataDir;
            c.PollIntervalSeconds = 0.05;
            c.HttpTimeoutSeconds = 1.0;
        });
        var lockPath = Path.Combine(dataDir, "station.lock");

        using (var holder = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var blocked = await RunCliAsync(new[] { "--config", cfg, "--once" });
            Assert.Equal(1, blocked.Code);
            Assert.Equal("", blocked.Out);
            Assert.Contains("已有站点实例在运行：", blocked.Err);
            Assert.Contains(lockPath, blocked.Err);
            Assert.False(File.Exists(Path.Combine(dataDir, "station_ledger.sqlite3")));
        }

        var second = await RunCliAsync(new[] { "--config", cfg, "--once" });
        Assert.Equal(0, second.Code);
        Assert.True(File.Exists(Path.Combine(dataDir, "station_ledger.sqlite3")));
        Assert.IsType<JsonObject>(JsonNode.Parse(second.Out.Trim()));

        using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(probe.Length > 0);
    }

    // ------------------------------------------------------------------ 6. DailyRollingStationLog

    [Fact]
    public void StationLog_LazyCreate_FormatsLevels_MirrorsStderr_FiltersDebug()
    {
        using var temp = new TempDir();
        var logsDir = Path.Combine(temp.Path, "logs");
        var stderr = new StringWriter();
        using (var log = new DailyRollingStationLog(logsDir, "INFO", stderr))
        {
            // 构造器不立即创建文件/目录
            Assert.False(Directory.Exists(logsDir));
            log.Debug("debug-hidden");
            Assert.False(Directory.Exists(logsDir));

            log.Info("info-line-中文");
            log.Warning("warn-line");
            log.Error("error-line");
        }

        var logPath = Path.Combine(logsDir, "station.log");
        Assert.True(File.Exists(logPath));
        var bytes = File.ReadAllBytes(logPath);
        AssertUtf8NoBom(bytes);
        var lines = File.ReadAllLines(logPath, Encoding.UTF8);
        Assert.Equal(3, lines.Length);
        Assert.Matches(
            @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} INFO info-line-中文$",
            lines[0]);
        Assert.Matches(
            @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} WARNING warn-line$",
            lines[1]);
        Assert.Matches(
            @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} ERROR error-line$",
            lines[2]);

        var mirrored = stderr.ToString();
        Assert.Contains(" INFO info-line-中文", mirrored);
        Assert.Contains(" WARNING warn-line", mirrored);
        Assert.Contains(" ERROR error-line", mirrored);
        Assert.DoesNotContain("debug-hidden", mirrored);
        Assert.DoesNotContain("debug-hidden", File.ReadAllText(logPath, Encoding.UTF8));

        var debugDir = Path.Combine(temp.Path, "logs-debug");
        var debugStderr = new StringWriter();
        using (var log2 = new DailyRollingStationLog(debugDir, "DEBUG", debugStderr))
        {
            log2.Debug("debug-visible");
        }
        Assert.Contains(" DEBUG debug-visible", File.ReadAllText(Path.Combine(debugDir, "station.log"), Encoding.UTF8));
        Assert.Contains(" DEBUG debug-visible", debugStderr.ToString());
    }

    [Fact]
    public void StationLog_RollsYesterdayToDatedArchive_AppendsIfArchiveExists()
    {
        using var temp = new TempDir();
        var yesterday = DateTime.Now.AddDays(-1);
        var dateTag = yesterday.ToString("yyyy-MM-dd");

        // 场景 A：归档目标不存在 → File.Move 成 station.<昨天>.log，新 station.log 只含新行
        var logsDir = Path.Combine(temp.Path, "logs");
        Directory.CreateDirectory(logsDir);
        var logPath = Path.Combine(logsDir, "station.log");
        File.WriteAllText(logPath, "old-line\n", new UTF8Encoding(false));
        File.SetLastWriteTime(logPath, yesterday);

        var stderr = new StringWriter();
        using (var log = new DailyRollingStationLog(logsDir, "INFO", stderr))
        {
            log.Info("new-line");
        }

        var archive = Path.Combine(logsDir, $"station.{dateTag}.log");
        Assert.True(File.Exists(archive));
        Assert.Equal("old-line\n", File.ReadAllText(archive, Encoding.UTF8));
        var newLines = File.ReadAllLines(logPath, Encoding.UTF8);
        Assert.Single(newLines);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} INFO new-line$", newLines[0]);

        // 场景 B：归档目标已存在 → 追加旧内容，不覆盖
        var logsDir2 = Path.Combine(temp.Path, "logs2");
        Directory.CreateDirectory(logsDir2);
        var logPath2 = Path.Combine(logsDir2, "station.log");
        var archive2 = Path.Combine(logsDir2, $"station.{dateTag}.log");
        File.WriteAllText(archive2, "even-older\n", new UTF8Encoding(false));
        File.WriteAllText(logPath2, "old-line-2\n", new UTF8Encoding(false));
        File.SetLastWriteTime(logPath2, yesterday);

        using (var log = new DailyRollingStationLog(logsDir2, "INFO", new StringWriter()))
        {
            log.Info("new-line-2");
        }

        Assert.Equal("even-older\nold-line-2\n", File.ReadAllText(archive2, Encoding.UTF8));
        var newLines2 = File.ReadAllLines(logPath2, Encoding.UTF8);
        Assert.Single(newLines2);
        Assert.Contains(" INFO new-line-2", newLines2[0]);
    }

    [Fact]
    public void StationLog_PrunesArchives_KeepsSevenNewest()
    {
        using var temp = new TempDir();
        var logsDir = Path.Combine(temp.Path, "prune");
        Directory.CreateDirectory(logsDir);
        for (var i = 1; i <= 8; i++)
        {
            File.WriteAllText(
                Path.Combine(logsDir, $"station.2020-01-0{i}.log"),
                $"archive-{i}",
                new UTF8Encoding(false));
        }

        using (var log = new DailyRollingStationLog(logsDir, "INFO", new StringWriter()))
        {
            log.Info("trigger-prune");
        }

        var remaining = Directory.GetFiles(logsDir, "station.????-??-??.log")
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(7, remaining.Length);
        Assert.DoesNotContain("station.2020-01-01.log", remaining);
        Assert.Contains("station.2020-01-02.log", remaining);
        Assert.Contains("station.2020-01-08.log", remaining);
        Assert.True(File.Exists(Path.Combine(logsDir, "station.log")));
    }

    [Fact]
    public async Task StationLog_ConcurrentWrites_AllLinesPresent_NoInterleaving()
    {
        using var temp = new TempDir();
        var logsDir = Path.Combine(temp.Path, "logs");
        var stderr = new StringWriter();
        using (var log = new DailyRollingStationLog(logsDir, "DEBUG", stderr))
        {
            var tasks = Enumerable.Range(0, 10).Select(thread => Task.Run(() =>
            {
                for (var i = 0; i < 20; i++)
                {
                    log.Info($"t{thread:D2}-i{i:D2}");
                }
            })).ToArray();
            await Task.WhenAll(tasks);
        }

        var lines = File.ReadAllLines(Path.Combine(logsDir, "station.log"), Encoding.UTF8);
        Assert.Equal(200, lines.Length);
        var markers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in lines)
        {
            Assert.Matches(
                @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} INFO t\d{2}-i\d{2}$",
                line);
            markers.Add(line[^7..]);
        }
        Assert.Equal(200, markers.Count);

        var mirroredLines = stderr.ToString()
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(200, mirroredLines.Length);
    }

    [Fact]
    public void StationLog_DisposeIdempotent_CriticalFilters_InvalidLevelFallsBackToInfo_FileFailureSafe()
    {
        using var temp = new TempDir();

        var criticalDir = Path.Combine(temp.Path, "critical");
        var critical = new DailyRollingStationLog(criticalDir, "CRITICAL", new StringWriter());
        critical.Info("hidden");
        critical.Warning("hidden");
        critical.Error("hidden");
        Assert.False(Directory.Exists(criticalDir));
        critical.Dispose();
        critical.Dispose();

        var invalidDir = Path.Combine(temp.Path, "invalid-level");
        using (var log = new DailyRollingStationLog(invalidDir, "NOPE", new StringWriter()))
        {
            log.Debug("hidden-debug");
            log.Info("shown-info");
        }
        var lines = File.ReadAllLines(Path.Combine(invalidDir, "station.log"), Encoding.UTF8);
        Assert.Single(lines);
        Assert.Contains(" INFO shown-info", lines[0]);

        // logsDir 实际是文件 → 写入不得抛出，stderr 仍镜像且只提示一次
        var blocker = Path.Combine(temp.Path, "blocker");
        File.WriteAllText(blocker, "x", new UTF8Encoding(false));
        var stderr = new StringWriter();
        using (var log = new DailyRollingStationLog(blocker, "INFO", stderr))
        {
            var ex = Record.Exception(() =>
            {
                log.Info("still-logged");
                log.Warning("second-warning");
            });
            Assert.Null(ex);
        }
        var errorText = stderr.ToString();
        Assert.Contains(" INFO still-logged", errorText);
        Assert.Contains(" WARNING second-warning", errorText);
        Assert.Contains("站点文件日志不可用", errorText);
        Assert.Equal(1, CountOccurrences(errorText, "站点文件日志不可用"));
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    // ------------------------------------------------------------------ 7. 常驻模式取消 / 本地 mock

    [Fact]
    public async Task RunForever_CancelledViaToken_Returns0Promptly_ReleasesLock_LogsWritten()
    {
        using var temp = new TempDir();
        using var server = NewStationMockServer();
        var dataDir = Path.Combine(temp.Path, "data");
        var cfg = WriteConfig(temp, c =>
        {
            c.ApiUrl = server.BaseUrl;
            c.DryRun = true;
            c.DataDir = dataDir;
            c.PollIntervalSeconds = 0.05;
            c.HttpTimeoutSeconds = 1.0;
            c.LogLevel = "INFO";
        });

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var stopwatch = Stopwatch.StartNew();
        var runTask = StationCli.RunAsync(
            new[] { "--config", cfg, "--dry-run" },
            stdout,
            stderr,
            cts.Token);
        var code = await runTask.WaitAsync(TimeSpan.FromSeconds(8));
        stopwatch.Stop();

        Assert.Equal(0, code);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"常驻取消退出过慢：{stopwatch.Elapsed}");
        Assert.Contains("已停止（KeyboardInterrupt）", stderr.ToString());
        Assert.True(server.Requests.Count > 0, "常驻模式未向本地 mock 发出请求");
        Assert.Contains(
            server.Requests,
            r => r.Method == "GET" && r.Target.StartsWith("/api/pull_queued_orders", StringComparison.Ordinal));

        using (var probe = new FileStream(
                   Path.Combine(dataDir, "station.lock"),
                   FileMode.Open,
                   FileAccess.ReadWrite,
                   FileShare.None))
        {
            Assert.True(probe.Length > 0);
        }
        Assert.True(File.Exists(Path.Combine(dataDir, "logs", "station.log")));
    }

    [Fact]
    public async Task Once_LocalMockServer_ReturnsEmptySummary_WithZeroCounts()
    {
        using var temp = new TempDir();
        using var server = NewStationMockServer();
        var dataDir = Path.Combine(temp.Path, "data");
        var cfg = WriteConfig(temp, c =>
        {
            c.ApiUrl = server.BaseUrl;
            c.DryRun = true;
            c.DataDir = dataDir;
            c.PollIntervalSeconds = 0.05;
            c.HttpTimeoutSeconds = 1.0;
        });

        var (code, stdout, stderr) = await RunCliAsync(new[] { "--config", cfg, "--once" });

        Assert.Equal(0, code);
        var json = Assert.IsType<JsonObject>(JsonNode.Parse(stdout.Trim()));
        Assert.Equal(0, json["polled"]!.GetValue<int>());
        Assert.Equal(0, json["printed"]!.GetValue<int>());
        Assert.Equal(0, json["skipped"]!.GetValue<int>());
        Assert.Equal(0, json["repaired"]!.GetValue<int>());
        Assert.Equal(0, json["failed"]!.GetValue<int>());
        Assert.Equal(0, json["reports_sent"]!.GetValue<int>());
        Assert.Equal(0, json["reports_pending"]!.GetValue<int>());
        Assert.Equal("", json["pull_error"]!.GetValue<string>());
        Assert.Empty(Assert.IsType<JsonArray>(json["outcomes"]));
        Assert.Contains(
            server.Requests,
            r => r.Method == "GET" && r.Target.StartsWith("/api/pull_queued_orders", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(dataDir, "station_ledger.sqlite3")));
        Assert.True(File.Exists(Path.Combine(dataDir, "logs", "station.log")));
    }

    // ------------------------------------------------------------------ 8. --log-level 覆盖

    [Fact]
    public async Task LogLevelOption_OverridesConfig_AcceptsLowercase_InvalidFallsBackToInfo()
    {
        using var temp = new TempDir();

        // 配置写 ERROR；CLI --log-level debug 覆盖为 DEBUG → 启动 INFO 行必须落盘
        var dataDir1 = Path.Combine(temp.Path, "data-debug");
        var cfg1 = WriteConfig(temp, c =>
        {
            c.ApiUrl = "http://127.0.0.1:1";
            c.DataDir = dataDir1;
            c.PollIntervalSeconds = 0.05;
            c.HttpTimeoutSeconds = 1.0;
            c.LogLevel = "ERROR";
        }, "cfg-debug.json");
        var r1 = await RunCliAsync(new[] { "--config", cfg1, "--once", "--log-level", "debug" });
        Assert.Equal(0, r1.Code);
        var log1 = File.ReadAllText(Path.Combine(dataDir1, "logs", "station.log"), Encoding.UTF8);
        Assert.Matches(
            @"(?m)^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} INFO ",
            log1);

        // 配置写 ERROR；--log-level 非法值不抛，内部回退 INFO → INFO 行仍落盘
        var dataDir2 = Path.Combine(temp.Path, "data-invalid");
        var cfg2 = WriteConfig(temp, c =>
        {
            c.ApiUrl = "http://127.0.0.1:1";
            c.DataDir = dataDir2;
            c.PollIntervalSeconds = 0.05;
            c.HttpTimeoutSeconds = 1.0;
            c.LogLevel = "ERROR";
        }, "cfg-invalid.json");
        var r2 = await RunCliAsync(new[] { "--config", cfg2, "--once", "--log-level", "bogus" });
        Assert.Equal(0, r2.Code);
        var log2 = File.ReadAllText(Path.Combine(dataDir2, "logs", "station.log"), Encoding.UTF8);
        Assert.Matches(
            @"(?m)^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} INFO ",
            log2);

        // --log-level= 内联写法同样生效
        var dataDir3 = Path.Combine(temp.Path, "data-equals");
        var cfg3 = WriteConfig(temp, c =>
        {
            c.ApiUrl = "http://127.0.0.1:1";
            c.DataDir = dataDir3;
            c.PollIntervalSeconds = 0.05;
            c.HttpTimeoutSeconds = 1.0;
            c.LogLevel = "ERROR";
        }, "cfg-equals.json");
        var r3 = await RunCliAsync(new[] { "--config", cfg3, "--once", "--log-level=DEBUG" });
        Assert.Equal(0, r3.Code);
        var log3 = File.ReadAllText(Path.Combine(dataDir3, "logs", "station.log"), Encoding.UTF8);
        Assert.Matches(
            @"(?m)^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} INFO ",
            log3);
    }

    // ------------------------------------------------------------------ 9. 多参数组合与输出分隔

    [Fact]
    public async Task Once_OutputSeparation_And_CheckTakesPriorityOverOnce()
    {
        using var temp = new TempDir();
        var dataDir = Path.Combine(temp.Path, "data");
        var cfg = WriteConfig(temp, c =>
        {
            c.ApiUrl = "http://127.0.0.1:1";
            c.DataDir = dataDir;
            c.PollIntervalSeconds = 0.05;
            c.HttpTimeoutSeconds = 1.0;
            c.LogLevel = "INFO";
        });

        var (code, stdout, stderr) = await RunCliAsync(new[]
        {
            "--once", "--config", cfg, "--dry-run", "--log-level", "INFO", "--force",
        });

        Assert.Equal(0, code);
        // 整段 stdout 必须是合法 JSON，不得混入日志/错误
        var node = JsonNode.Parse(stdout);
        var json = Assert.IsType<JsonObject>(node);
        Assert.True(json.ContainsKey("polled"));
        Assert.True(json.ContainsKey("outcomes"));
        Assert.DoesNotContain(" INFO ", stdout);
        Assert.DoesNotContain("站点启动", stdout);
        Assert.DoesNotContain("pull_error", stderr);
        Assert.Contains(" INFO ", stderr);

        // --check 与 --once 同现：check 优先，不领单、不加锁、不建账本
        var checkData = Path.Combine(temp.Path, "check-data");
        var cfg2 = WriteConfig(temp, c =>
        {
            c.DataDir = checkData;
            c.DryRun = true;
            c.ApiUrl = "http://127.0.0.1:1";
        }, "cfg-check.json");
        var r2 = await RunCliAsync(new[] { "--config", cfg2, "--check", "--once", "--force" });
        Assert.Equal(0, r2.Code);
        var checkObj = ParseObject(r2.Out);
        Assert.True(checkObj["ok"]!.GetValue<bool>());
        Assert.False(checkObj.ContainsKey("polled"));
        Assert.False(File.Exists(Path.Combine(checkData, "station.lock")));
        Assert.False(File.Exists(Path.Combine(checkData, "station_ledger.sqlite3")));

        // 错误只进 stderr，stdout 为空
        var missing = Path.Combine(temp.Path, "missing.json");
        var r3 = await RunCliAsync(new[] { "--once", "--config", missing });
        Assert.Equal(2, r3.Code);
        Assert.Equal("", r3.Out);
        Assert.Contains("配置文件不存在：", r3.Err);
        Assert.DoesNotContain("配置文件不存在", r3.Out);
    }
}
