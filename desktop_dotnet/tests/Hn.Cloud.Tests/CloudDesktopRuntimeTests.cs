using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Hn.Cloud.Tests;

public class CloudDesktopRuntimeTests
{
    private sealed class StubChannel : IRealtimeChannel
    {
        public int ConnectCalls { get; private set; }
        public List<(string Name, JsonNode? Payload)> Sent { get; } = new();
        public string Name => "stub";
        public RealtimeChannelState State { get; private set; } = RealtimeChannelState.Disconnected;
        public event EventHandler<RealtimeChannelStateChanged>? StateChanged;
        public event EventHandler<RealtimeEvent>? EventReceived;

        public Task ConnectAsync(RealtimeConnectRequest request, CancellationToken cancellationToken = default)
        {
            ConnectCalls++;
            State = RealtimeChannelState.Connected;
            StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State));
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            if (State != RealtimeChannelState.Disconnected)
            {
                State = RealtimeChannelState.Disconnected;
                StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State));
            }

            return Task.CompletedTask;
        }

        public Task SendEventAsync(string eventName, JsonNode? payload = null, CancellationToken cancellationToken = default)
        {
            lock (Sent)
            {
                Sent.Add((eventName, payload?.DeepClone()));
            }

            return Task.CompletedTask;
        }

        public void Emit(string name, JsonNode? payload = null) =>
            EventReceived?.Invoke(this, new RealtimeEvent(name, payload));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RoutedHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _route;
        public List<(string Method, string Path, string Body)> Requests { get; } = new();

        public RoutedHandler(Func<HttpRequestMessage, string, HttpResponseMessage> route) => _route = route;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            lock (Requests)
            {
                Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body));
            }

            return _route(request, body);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static CloudClientOptions Options(bool enabled = true) => new()
    {
        Enabled = enabled,
        ApiUrl = "https://cloud.example.test",
        Token = "legacy-token",
        ClientId = "client-1",
        DeviceName = "PC-01",
    };

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("等待超时：" + what);
            await Task.Delay(15);
        }
    }

    private static string Md5Hex(byte[] bytes) => Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();

    [Fact]
    public async Task Start_connects_pulls_dedupes_pushes_pricing_outbox_downloads_reports_and_acks()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 21, 10, 30, 0, TimeSpan.Zero);
            var pullCalls = 0;
            var file102Bytes = Encoding.UTF8.GetBytes("TEST-CLOUD-DOWNLOAD-102");
            var md5 = Md5Hex(file102Bytes);
            var handler = new RoutedHandler((request, body) => request.RequestUri!.AbsolutePath switch
            {
                "/api/pull_queued_orders" => Interlocked.Increment(ref pullCalls) == 1
                    ? Json(HttpStatusCode.OK, """
                      {"success":true,"orders":[{"task_id":101,"order_id":10,"file_name":"TEST-101.pdf","source":"wechat",
                        "options":{"copies":2,"duplex":"off","page_range":"1-2"},"source_md5":"abc123"}]}
                      """)
                    : Json(HttpStatusCode.OK, "{\"success\":true,\"orders\":[]}"),
                "/api/pricing" => Json(HttpStatusCode.OK, "{\"success\":true,\"pricing\":{\"simplex_price\":0.35,\"duplex_price\":0.45,\"cover_page_price\":0.1}}"),
                "/api/accept_order" => Json(HttpStatusCode.OK, "{\"success\":true}"),
                "/file/102" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file102Bytes) },
                _ => Json(HttpStatusCode.NotFound, "{}"),
            });
            var channel = new StubChannel();
            var received = new List<int>();
            var states = new List<RealtimeChannelState>();
            var outbox = new CloudStatusOutbox(CloudStatusOutbox.PathForDataDirectory(dir));
            outbox.Enqueue(5, "accepted");
            await using var runtime = new CloudDesktopRuntime(
                Options(), dir, new HttpClient(handler), () => channel, delay: (_, _) => Task.CompletedTask, clock: () => now,
                sweepInterval: TimeSpan.FromMilliseconds(20));
            runtime.TaskReceived += (_, t) => { lock (received) received.Add(t.TaskId); };
            runtime.ConnectionStateChanged += (_, e) => { lock (states) states.Add(e.State); };

            runtime.Start();
            await WaitUntilAsync(() => runtime.Session.State == RealtimeChannelState.Connected
                && runtime.Inbox.PendingCount == 1
                && runtime.PricingCache.Load() is not null
                && runtime.Outbox.Count == 0, "启动后连接+拉单+定价+outbox重放");
            Assert.True(runtime.IsRunning);
            Assert.Contains(RealtimeChannelState.Connected, states);
            Assert.True(runtime.TryGetPending(101, out var pulled));
            Assert.Equal("wechat", pulled!.Source);
            Assert.Equal(2, pulled.Copies);
            Assert.Equal("off", pulled.Duplex);
            Assert.Contains(101, received);
            var pricing = runtime.PricingCache.Load()!;
            Assert.Equal(0.35, pricing["simplex_price"]!.GetValue<double>(), 9);
            Assert.Equal(0.45, pricing["duplex_price"]!.GetValue<double>(), 9);
            Assert.Equal(2, handler.Requests.Count(r => r.Path == "/api/pull_queued_orders"));
            Assert.Contains(handler.Requests, r => r.Path == "/api/accept_order" && r.Body.Contains("\"order_id\":5"));

            channel.Emit(CloudEventNames.PrintTask, new JsonObject
            {
                ["task_id"] = 102, ["order_id"] = 11, ["file_name"] = "TEST-102.pdf", ["source"] = "app",
                ["download_url"] = "https://cloud.example.test/file/102", ["source_md5"] = md5,
                ["options"] = new JsonObject { ["copies"] = 1, ["duplex"] = "on" },
            });
            await WaitUntilAsync(() => runtime.Inbox.PendingCount == 2, "实时推送入任务箱");
            Assert.Contains(102, received);
            Assert.True(runtime.TryGetPending(102, out var pushed));
            Assert.Equal("app", pushed!.Source);

            var downloaded = await runtime.DownloadTaskAsync(102);
            Assert.True(downloaded.Success, downloaded.Error);
            Assert.False(downloaded.FromCache);
            Assert.Equal(file102Bytes, await File.ReadAllBytesAsync(downloaded.LocalPath!));
            var cachedHit = await runtime.DownloadTaskAsync(102);
            Assert.True(cachedHit.Success, cachedHit.Error);
            Assert.True(cachedHit.FromCache);
            Assert.Equal(1, handler.Requests.Count(r => r.Path == "/file/102"));

            var coverage = new JsonObject { ["run_id"] = "run-1" };
            var report = await runtime.CompleteTaskAsync(101, new CloudTaskSuccessData(2, "off", "1-2", 2, "值班员", true, coverage));
            Assert.NotNull(report);
            Assert.Equal(CloudReportResult.SentPendingAck, report!.Result);
            Assert.Equal(1, runtime.AckTracker.PendingCount);
            Assert.Equal(CloudTaskOutcome.Success, runtime.Inbox.GetTerminal(101)!.Outcome);
            var sent = channel.Sent.Single(s => s.Name == "print_success");
            var sentPayload = sent.Payload!.AsObject();
            Assert.Equal(101, sentPayload["task_id"]!.GetValue<int>());
            Assert.Equal(2, sentPayload["copies"]!.GetValue<int>());
            Assert.Equal("值班员", sentPayload["owner_name"]!.GetValue<string>());
            Assert.Equal("run-1", sentPayload["coverage"]!["run_id"]!.GetValue<string>());
            Assert.False(sentPayload.ContainsKey("source"));

            channel.Emit("print_success_ack", new JsonObject { ["task_id"] = 101 });
            await WaitUntilAsync(() => runtime.AckTracker.PendingCount == 0, "ack 清除待确认");
            Assert.Equal(0, runtime.Outbox.Count);

            Assert.Null(await runtime.CompleteTaskAsync(101, new CloudTaskSuccessData(2, "off", "1-2", 2)));
            Assert.Equal(1, channel.Sent.Count(s => s.Name == "print_success"));

            await runtime.StopAsync();
            Assert.False(runtime.IsRunning);
            Assert.Equal(RealtimeChannelState.Disconnected, runtime.Session.State);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Sweep_loop_moves_timed_out_report_payload_to_outbox_and_records_event()
    {
        var dir = TempDir();
        try
        {
            var now = new DateTimeOffset(2026, 12, 21, 10, 40, 0, TimeSpan.Zero);
            var handler = new RoutedHandler((request, _) => request.RequestUri!.AbsolutePath switch
            {
                "/api/pull_queued_orders" => Json(HttpStatusCode.OK, "{\"success\":true,\"orders\":[]}"),
                "/api/pricing" => Json(HttpStatusCode.OK, "{\"success\":true,\"pricing\":{\"simplex_price\":0.3}}"),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            });
            var channel = new StubChannel();
            var queued = 0;
            await using var runtime = new CloudDesktopRuntime(
                Options(), dir, new HttpClient(handler), () => channel, delay: (_, _) => Task.CompletedTask, clock: () => now,
                sweepInterval: TimeSpan.FromMilliseconds(20));
            runtime.OfflineItemsQueued += (_, n) => { if (n > 0) Interlocked.Add(ref queued, n); };
            runtime.Start();
            await WaitUntilAsync(() => runtime.Session.State == RealtimeChannelState.Connected, "连接成功");
            channel.Emit(CloudEventNames.PrintTask, new JsonObject { ["task_id"] = 201, ["source"] = "local", ["file_name"] = "TEST-201.pdf" });
            await WaitUntilAsync(() => runtime.Inbox.PendingCount == 1, "任务入箱");

            var report = await runtime.CompleteTaskAsync(201, new CloudTaskSuccessData(3, "off", "2-4", 3, "值班员", true));
            Assert.Equal(CloudReportResult.SentPendingAck, report!.Result);
            Assert.Equal(1, runtime.AckTracker.PendingCount);
            Assert.Equal(0, runtime.Outbox.Count);

            now = now.AddSeconds(15);
            // 根因（P4-B 偶发）：SweepLoopAsync 先入 outbox 再触发 OfflineItemsQueued 事件；
            // 旧等待条件只看 Outbox/AckTracker，可能在事件回调把 queued 加一之前就放行 → 下一行断言偶发失败。
            // 等待条件必须同时观察到队列落盘、ACK 清空与事件已送达（不放宽断言）。
            await WaitUntilAsync(() => runtime.Outbox.Count == 1 && runtime.AckTracker.PendingCount == 0 && Volatile.Read(ref queued) >= 1, "15s 超时 Sweep 转 outbox 并通知 OfflineItemsQueued");
            Assert.True(Volatile.Read(ref queued) >= 1);
            var item = runtime.Outbox.ReadAll().Single();
            Assert.Equal(0, item.OrderId);
            Assert.Equal("sent", item.Status);
            Assert.Equal(201, item.TaskId);
            Assert.Equal(3, item.Payload!["copies"]!.GetValue<int>());
            Assert.Equal("off", item.Payload["duplex"]!.GetValue<string>());
            Assert.Equal("2-4", item.Payload["page_range"]!.GetValue<string>());
            Assert.Equal(3, item.Payload["page_count"]!.GetValue<int>());
            Assert.Equal("值班员", item.Payload["owner_name"]!.GetValue<string>());
            Assert.True(item.Payload["is_admin_print"]!.GetValue<bool>());
            Assert.False(item.Payload.ContainsKey("source"));
            Assert.Equal(CloudTaskOutcome.Success, runtime.Inbox.GetTerminal(201)!.Outcome);
            await runtime.StopAsync();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Start_validates_configuration_and_rejects_second_start_and_bad_constructor_arguments()
    {
        var dir = TempDir();
        try
        {
            var channel = new StubChannel();
            await using var disabled = new CloudDesktopRuntime(Options(enabled: false), dir, new HttpClient(new RoutedHandler((_, _) => Json(HttpStatusCode.NotFound, "{}"))), () => channel);
            Assert.False(disabled.IsConfigured);
            Assert.Throws<InvalidOperationException>(() => disabled.Start());
            var noToken = Options() with { Token = "", DeviceToken = "" };
            await using var unconfigured = new CloudDesktopRuntime(noToken, dir, new HttpClient(new RoutedHandler((_, _) => Json(HttpStatusCode.NotFound, "{}"))), () => channel);
            Assert.False(unconfigured.IsConfigured);
            Assert.Throws<InvalidOperationException>(() => unconfigured.Start());

            var handler = new RoutedHandler((request, _) => request.RequestUri!.AbsolutePath switch
            {
                "/api/pull_queued_orders" => Json(HttpStatusCode.OK, "{\"success\":true,\"orders\":[]}"),
                "/api/pricing" => Json(HttpStatusCode.OK, "{\"success\":true,\"pricing\":{\"simplex_price\":0.3}}"),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            });
            await using var runtime = new CloudDesktopRuntime(Options(), dir, new HttpClient(handler), () => channel, delay: (_, _) => Task.CompletedTask);
            runtime.Start();
            await WaitUntilAsync(() => runtime.Session.State == RealtimeChannelState.Connected, "连接成功");
            Assert.Throws<InvalidOperationException>(() => runtime.Start());
            await runtime.StopAsync();

            Assert.Throws<ArgumentException>(() => new CloudDesktopRuntime(Options() with { ApiUrl = "ftp://cloud.example.test" }, dir));
            Assert.Throws<ArgumentException>(() => new CloudDesktopRuntime(Options() with { ClientId = new string('x', 65) }, dir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Take_orders_claims_after_connect_with_device_headers_and_releases_on_stop()
    {
        var dir = TempDir();
        try
        {
            var claimBodies = new List<string>();
            var releaseCount = 0;
            var claimTokenHeaderOk = false;
            var handler = new RoutedHandler((request, body) => request.RequestUri!.AbsolutePath switch
            {
                "/api/printer/claim" => HandleClaim(request, body),
                "/api/printer/release" => HandleRelease(),
                "/api/pull_queued_orders" => Json(HttpStatusCode.OK, "{\"success\":true,\"orders\":[]}"),
                "/api/pricing" => Json(HttpStatusCode.OK, "{\"success\":true,\"pricing\":{\"simplex_price\":0.3}}"),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            });
            HttpResponseMessage HandleClaim(HttpRequestMessage request, string body)
            {
                lock (claimBodies) claimBodies.Add(body);
                claimTokenHeaderOk = request.Headers.TryGetValues("X-Printer-Token", out var values)
                    && values.Any(v => v == "legacy-token");
                return Json(HttpStatusCode.OK, "{\"success\":true,\"message\":\"接单已启用\"}");
            }
            HttpResponseMessage HandleRelease()
            {
                Interlocked.Increment(ref releaseCount);
                return Json(HttpStatusCode.OK, "{\"success\":true,\"message\":\"接单已关闭\"}");
            }

            var channel = new StubChannel();
            var options = Options() with { TakeOrders = true, OwnerName = "测试店主" };
            await using var runtime = new CloudDesktopRuntime(options, dir, new HttpClient(handler), () => channel, delay: (_, _) => Task.CompletedTask);
            var messages = new List<string>();
            runtime.TakeOrdersMessage += (_, m) => { lock (messages) messages.Add(m); };
            runtime.Start();
            await WaitUntilAsync(() => runtime.TakeOrdersActive && runtime.Session.State == RealtimeChannelState.Connected, "连接后 claim 成功");

            var body = JsonNode.Parse(Assert.Single(claimBodies))!.AsObject();
            Assert.Equal("client-1", body["client_id"]!.GetValue<string>());
            Assert.Equal("PC-01", body["device_name"]!.GetValue<string>());
            Assert.Equal("测试店主", body["owner_name"]!.GetValue<string>());
            Assert.True(claimTokenHeaderOk);
            Assert.Contains(messages, m => m.Contains("接单已启用", StringComparison.Ordinal));

            await runtime.StopAsync();
            Assert.Equal(1, releaseCount);
            Assert.False(runtime.TakeOrdersActive);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Minimal_print_task_notification_triggers_http_pull_and_no_claim_when_take_orders_false()
    {
        var dir = TempDir();
        var firstPullRelease = new ManualResetEventSlim(false);
        try
        {
            var pulls = 0;
            var serveTask = 0;
            var connectedEvents = 0;
            var firstPullStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connectedTwice = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var initialSyncCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            HttpResponseMessage Pull()
            {
                var count = Interlocked.Increment(ref pulls);
                if (count == 1)
                {
                    firstPullStarted.TrySetResult(true);
                    if (!firstPullRelease.Wait(TimeSpan.FromSeconds(5)))
                    {
                        throw new TimeoutException("测试门控超时：首轮拉单未放行");
                    }

                    return Json(HttpStatusCode.OK, "{\"success\":true,\"orders\":[]}");
                }

                return Interlocked.Exchange(ref serveTask, 0) == 1
                    ? Json(HttpStatusCode.OK, "{\"success\":true,\"orders\":[{\"task_id\":301,\"order_id\":31,\"file_name\":\"TEST-301.pdf\",\"source\":\"wechat\",\"options\":{\"copies\":1,\"duplex\":\"off\"},\"auto_print\":true}]}")
                    : Json(HttpStatusCode.OK, "{\"success\":true,\"orders\":[]}");
            }

            var handler = new RoutedHandler((request, _) => request.RequestUri!.AbsolutePath switch
            {
                "/api/pull_queued_orders" => Pull(),
                "/api/pricing" => Json(HttpStatusCode.OK, "{\"success\":true,\"pricing\":{}}"),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            });
            var channel = new StubChannel();
            await using var runtime = new CloudDesktopRuntime(
                Options(),
                dir,
                new HttpClient(handler),
                () => channel,
                delay: (_, cancellationToken) => Task.Delay(TimeSpan.FromMinutes(1), cancellationToken));
            runtime.ConnectionStateChanged += (_, e) =>
            {
                if (e.State == RealtimeChannelState.Connected && Interlocked.Increment(ref connectedEvents) >= 2)
                {
                    connectedTwice.TrySetResult(true);
                }
            };
            runtime.OnOfflineOrdersFlushAsync = _ =>
            {
                initialSyncCompleted.TrySetResult(true);
                return Task.CompletedTask;
            };

            runtime.Start();
            // 首轮拉单先卡在门里：等 StubChannel 建连事件和 session 自带的 Connected 事件都走完，
            // 并确保第二轮自动同步被 _syncRunning 合并，之后放开首轮同步，避免后台同步抢走推送后的拉单。
            await firstPullStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await connectedTwice.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // ConnectionStateChanged 在 OnSupervisorStateChanged 内先于 TriggerAutoSync 触发：
            // 让出极短一拍，确保第二次 Connected 的 TriggerAutoSync 已在首轮同步仍占用时被合并。
            await Task.Delay(50);
            firstPullRelease.Set();
            await initialSyncCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var syncRunning = typeof(CloudDesktopRuntime).GetField("_syncRunning", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("CloudDesktopRuntime._syncRunning 字段不存在");
            await WaitUntilAsync(
                () => (int)syncRunning.GetValue(runtime)! == 0,
                "初始同步收尾（_syncRunning 归零）");

            Assert.Equal(1, Volatile.Read(ref pulls));
            Assert.DoesNotContain(handler.Requests, r => r.Path == "/api/printer/claim");
            Assert.False(runtime.TryGetPending(301, out _));
            var pullsBeforeNotification = Volatile.Read(ref pulls);
            Volatile.Write(ref serveTask, 1);

            // C# Hn.Backend 的推送只有 order_id/target_client_id，没有 task_id；客户端应触发 HTTP 拉单。
            channel.Emit(CloudEventNames.PrintTask, new JsonObject
            {
                ["order_id"] = 31, ["order_number"] = "HN-TEST-31", ["target_client_id"] = "client-1", ["server_ts"] = 123,
            });
            await WaitUntilAsync(() => runtime.TryGetPending(301, out _), "通知触发 HTTP 拉单");
            await WaitUntilAsync(
                () => (int)syncRunning.GetValue(runtime)! == 0,
                "通知拉单同步收尾（_syncRunning 归零）");
            // PullQueuedOrdersAsync 每轮只收 1 条：收到 301 后还会再拉 1 轮确认队列为空。
            Assert.Equal(pullsBeforeNotification + 2, Volatile.Read(ref pulls));
            Assert.DoesNotContain(handler.Requests, r => r.Path == "/api/printer/claim");
            Assert.True(runtime.TryGetPending(301, out var task));
            Assert.True(task!.AutoPrint);
        }
        finally
        {
            firstPullRelease.Set();
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }
}
