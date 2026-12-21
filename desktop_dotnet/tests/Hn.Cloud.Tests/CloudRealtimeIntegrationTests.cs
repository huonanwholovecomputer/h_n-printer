using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudRealtimeIntegrationTests
{
    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, int timeoutMs = 12000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("等待超时：" + what);
            await Task.Delay(30);
        }
    }

    [Fact]
    public async Task Real_websocket_runtime_heals_auth_fail_via_local_server_pulls_pushes_downloads_and_acks()
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Fixtures", "fake_socketio_server.py");
        Assert.True(File.Exists(script), "缺少本地假后端脚本：" + script);
        var dir = Path.Combine(Path.GetTempPath(), "hn-cloud-it-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var psi = new ProcessStartInfo
        {
            FileName = "python",
            Arguments = "\"" + script + "\"",
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.Environment["PYTHONUTF8"] = "1";
        var process = Process.Start(psi) ?? throw new InvalidOperationException("无法启动本地假后端");
        var portTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverLog = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _ = Task.Run(async () =>
        {
            try
            {
                string? line;
                while ((line = await process.StandardOutput.ReadLineAsync()) is not null)
                {
                    if (line.StartsWith("PORT=", StringComparison.Ordinal) && int.TryParse(line.AsSpan(5), out var port))
                    {
                        portTcs.TrySetResult(port);
                    }
                }
            }
            catch (Exception)
            {
            }
        });
        _ = Task.Run(async () =>
        {
            try
            {
                string? errLine;
                while ((errLine = await process.StandardError.ReadLineAsync()) is not null)
                {
                    serverLog.Enqueue(errLine);
                    if (serverLog.Count > 30) serverLog.TryDequeue(out _);
                }
            }
            catch (Exception)
            {
            }
        });

        CloudDesktopRuntime? runtime = null;
        try
        {
            var port = await portTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var apiUrl = $"http://127.0.0.1:{port}";
            using var http = new HttpClient { BaseAddress = new Uri(apiUrl) };
            const string TestLegacyAdmin = "TEST-LEGACY-ADMIN-TOKEN";
            const string TestDeadDevice = "TEST-DEAD-DEVICE-TOKEN";
            const string TestFreshDevice = "TEST-FRESH-DEVICE-TOKEN";
            var options = new CloudClientOptions
            {
                Enabled = true,
                ApiUrl = apiUrl,
                Token = TestLegacyAdmin,
                DeviceToken = TestDeadDevice,
                ClientId = "client-integration",
                DeviceName = "PC-INT",
            };
            CloudClientOptions? persisted = null;
            runtime = new CloudDesktopRuntime(options, dir, httpClient: http,
                sweepInterval: TimeSpan.FromMilliseconds(50),
                onTokenIssued: updated => { persisted = updated; return Task.CompletedTask; });

            runtime.Start();
            try
            {
                await WaitUntilAsync(
                    () => Task.FromResult(runtime.Session.State == RealtimeChannelState.Connected
                        && runtime.Inbox.PendingCount >= 1
                        && runtime.Options.DeviceToken == TestFreshDevice),
                    "真实 WebSocket 握手 → auth_fail 403 → 令牌重签 → 重连 → 推送任务", 6000);
            }
            catch (TimeoutException exception)
            {
                string stateText = "";
                try { stateText = await http.GetStringAsync("/api/test/state"); } catch (Exception stateEx) { stateText = "state error: " + stateEx.Message; }
                throw new InvalidOperationException(
                    $"诊断: state={runtime.Session.State} lastError={runtime.LastError} optionsToken={runtime.Options.DeviceToken} pending={runtime.Inbox.PendingCount} deviceToken={runtime.Session.Credentials.DeviceToken} serverState={stateText} log={string.Join(" | ", serverLog)}",
                    exception);
            }

            Assert.Equal(TestFreshDevice, persisted?.DeviceToken);
            Assert.Equal(TestFreshDevice, runtime.Session.Credentials.DeviceToken);
            Assert.Equal(TestLegacyAdmin, runtime.Session.Credentials.LegacyToken);
            Assert.True(runtime.TryGetPending(501, out var task));
            Assert.Equal("wechat", task!.Source);
            Assert.Equal(2, task.Copies);
            Assert.Equal("off", task.Duplex);
            Assert.Equal("1-2", task.PageRange);

            async Task<JsonObject> StateAsync() => JsonNode.Parse(await http.GetStringAsync("/api/test/state"))!.AsObject();
            await WaitUntilAsync(async () =>
            {
                var state = await StateAsync();
                return state["auth_fail"]!.GetValue<int>() >= 1
                    && state["fresh_token_issued"]!.GetValue<int>() == 1
                    && state["connections"]!.GetValue<int>() >= 1;
            }, "假后端记录 auth_fail 一次、签发一次、重连成功");

            await WaitUntilAsync(() => Task.FromResult(runtime.PricingCache.Load() is not null), "连接后自动同步定价缓存");
            Assert.Equal(0.3, runtime.PricingCache.Load()!["simplex_price"]!.GetValue<double>(), 9);

            var downloaded = await runtime.DownloadTaskAsync(501);
            Assert.True(downloaded.Success, downloaded.Error);
            Assert.Equal("4d4b513e1895fcc0d5a5488c8d692d7c", downloaded.SourceMd5);
            Assert.Equal("TEST-LOCAL-SERVER-FILE-501", await File.ReadAllTextAsync(downloaded.LocalPath!));

            var report = await runtime.CompleteTaskAsync(501, new CloudTaskSuccessData(2, "off", "1-2", 2, "测试值班员", true));
            Assert.NotNull(report);
            Assert.Equal(CloudReportResult.SentPendingAck, report!.Result);
            await WaitUntilAsync(async () =>
            {
                var state = JsonNode.Parse(await http.GetStringAsync("/api/test/state"))!.AsObject();
                return runtime.AckTracker.PendingCount == 0
                    && state["print_success"]!.AsArray().Count >= 1;
            }, "print_success 送达假后端并收到 print_success_ack 清除待确认");

            var finalState = JsonNode.Parse(await http.GetStringAsync("/api/test/state"))!.AsObject();
            var received = finalState["print_success"]!.AsArray().Single()!.AsObject();
            Assert.Equal(501, received["task_id"]!.GetValue<int>());
            Assert.Equal(2, received["copies"]!.GetValue<int>());
            Assert.Equal("off", received["duplex"]!.GetValue<string>());
            Assert.Equal("1-2", received["page_range"]!.GetValue<string>());
            Assert.Equal("测试值班员", received["owner_name"]!.GetValue<string>());
            Assert.False(received.ContainsKey("source"));
            Assert.NotNull(runtime.Inbox.GetTerminal(501));
            Assert.Equal(CloudTaskOutcome.Success, runtime.Inbox.GetTerminal(501)!.Outcome);
            Assert.Equal(0, runtime.Outbox.Count);

            await runtime.StopAsync();
            Assert.False(runtime.IsRunning);
            Assert.Equal(RealtimeChannelState.Disconnected, runtime.Session.State);
        }
        finally
        {
            if (runtime is not null)
            {
                try { await runtime.DisposeAsync(); } catch (Exception) { }
            }

            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }

                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception)
            {
            }

            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
