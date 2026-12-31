using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.Cloud;
using Hn.Desktop.ViewModels;
using Hn.LocalServer;
using Hn.Persistence;

namespace Hn.Desktop.Tests;

/// <summary>
/// M1 缩略图补传/重试/清理闭环回归：
///   · 本地单缩略图上传 404 短退避（1.5s → 3s，延迟可注入），仅首页重试；
///   · 运行时 LocalOrderSubmitted / storage_config_updated / clear_local_cache 事件；
///   · LocalThumbStore → 云端补传（前 6 页、键只用 file_name、不传 file_id/original_name）；
///   · 离线补报 FlushOfflineLocalOrdersAsync 成功后补传本机缩略图，并把 -L 旧号目录合并到云端正式号。
/// </summary>
public class M1LocalThumbAndRetryTests
{
    private sealed class ScriptedHandler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<(string Method, string Path, string Query, string Body, string Token)> Requests { get; } = new();
        private readonly object _gate = new();

        public void Enqueue(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            lock (_gate) Responses.Enqueue(responder);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var token = request.Headers.TryGetValues(CloudCredentials.PrinterTokenHeader, out var values) ? string.Join(",", values) : "";
            lock (_gate)
            {
                Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, request.RequestUri!.Query, body, token));
                if (Responses.Count == 0) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                return Responses.Dequeue()(request);
            }
        }
    }

    private sealed class NeverIssuer : ICloudDeviceTokenIssuer
    {
        public int Calls { get; private set; }
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(CloudTokenIssueResult.Succeeded("TEST-FRESH-DEVICE-TOKEN"));
        }
    }

    private sealed class StubChannel : IRealtimeChannel
    {
        public string Name => "stub";
        public RealtimeChannelState State { get; private set; } = RealtimeChannelState.Disconnected;
        public event EventHandler<RealtimeChannelStateChanged>? StateChanged;
        public event EventHandler<RealtimeEvent>? EventReceived;
        public List<(string Name, JsonNode? Payload)> Sent { get; } = new();

        public Task ConnectAsync(RealtimeConnectRequest request, CancellationToken cancellationToken = default)
        {
            State = RealtimeChannelState.Connected;
            StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State));
            return Task.CompletedTask;
        }

        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            State = RealtimeChannelState.Disconnected;
            StateChanged?.Invoke(this, new RealtimeChannelStateChanged(State));
            return Task.CompletedTask;
        }

        public Task SendEventAsync(string eventName, JsonNode? payload = null, CancellationToken cancellationToken = default)
        {
            lock (Sent) Sent.Add((eventName, payload?.DeepClone()));
            return Task.CompletedTask;
        }

        public void Emit(string name, JsonNode? payload = null) => EventReceived?.Invoke(this, new RealtimeEvent(name, payload));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static CloudHttpClient CreateClient(ScriptedHandler handler, Action<TimeSpan>? onDelay = null, Action<int>? onIssue = null)
    {
        var issuer = new NeverIssuer();
        var recovery = new CloudDeviceTokenRecovery(new CloudCredentials("TEST-DEVICE-TOKEN", "TEST-LEGACY-TOKEN", "client-1"), issuer);
        return new CloudHttpClient(new HttpClient(handler), "https://cloud.example.test", "client-1", recovery,
            (delay, _) => { onDelay?.Invoke(delay); onIssue?.Invoke(issuer.Calls); return Task.CompletedTask; });
    }

    private static CloudClientOptions Options() => new()
    {
        Enabled = true,
        ApiUrl = "https://cloud.example.test",
        Token = "TEST-LEGACY-TOKEN",
        DeviceToken = "TEST-DEVICE-TOKEN",
        ClientId = "client-1",
        DeviceName = "PC-01",
    };

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-m1-thumb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                if (app.Resources.MergedDictionaries.Count == 0)
                {
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
                }

                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "M1 STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static void PumpUntil(Task task)
    {
        var frame = new DispatcherFrame();
        task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(frame);
        Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString());
    }

    private static T Completed<T>(Task<T> task) => task.GetAwaiter().GetResult();
    private static void Completed(Task task) => task.GetAwaiter().GetResult();

    private static async Task WaitUntilAsync(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("等待超时：" + what);
            await Task.Delay(15);
        }
    }

    [Fact]
    public async Task Upload_local_order_thumb_retries_404_on_page_one_with_injected_1_5s_and_3s_backoff()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(_ => Json(HttpStatusCode.NotFound, "{\"success\":false,\"message\":\"订单不存在\"}"));
        handler.Enqueue(_ => Json(HttpStatusCode.NotFound, "{\"success\":false,\"message\":\"订单不存在\"}"));
        handler.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"pages\":1}"));
        var delays = new List<TimeSpan>();
        var client = CreateClient(handler, d => delays.Add(d));
        var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 1, 2, 3 };

        var result = await client.UploadLocalOrderThumbAsync("TEST-ORDER-1", "TEST-a.pdf", 1, "jpeg", bytes);

        Assert.True(result.Success, result.Error);
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(new[] { TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3.0) }, delays);
        Assert.Equal("TEST-DEVICE-TOKEN", handler.Requests[0].Token);
        Assert.Equal("TEST-DEVICE-TOKEN", handler.Requests[2].Token);
        foreach (var request in handler.Requests)
        {
            Assert.Equal("/api/local/order_thumb", request.Path);
            var body = JsonNode.Parse(request.Body)!.AsObject();
            Assert.Equal("TEST-ORDER-1", body["order_number"]!.GetValue<string>());
            Assert.Equal("TEST-a.pdf", body["name"]!.GetValue<string>());
            Assert.Equal(1, body["page"]!.GetValue<int>());
            Assert.Equal("jpeg", body["fmt"]!.GetValue<string>());
            Assert.Equal(Convert.ToBase64String(bytes), body["data"]!.GetValue<string>());
            Assert.False(body.ContainsKey("file_id"));
            Assert.False(body.ContainsKey("original_name"));
        }
    }

    [Fact]
    public async Task Upload_local_order_thumb_does_not_retry_non_404_or_non_first_page_404_and_stops_after_two_backoffs()
    {
        var handler = new ScriptedHandler();
        handler.Enqueue(_ => Json(HttpStatusCode.BadRequest, "{\"success\":false,\"message\":\"非图\"}"));
        var delays = new List<TimeSpan>();
        var client = CreateClient(handler, d => delays.Add(d));
        var bytes = new byte[] { 0xFF, 0xD8, 0xFF };
        var bad = await client.UploadLocalOrderThumbAsync("TEST-ORDER", "TEST.pdf", 1, "jpeg", bytes);
        Assert.False(bad.Success);
        Assert.Single(handler.Requests);
        Assert.Empty(delays);
        Assert.Equal(400, bad.Status);

        handler.Enqueue(_ => Json(HttpStatusCode.NotFound, "{}"));
        var page2 = await client.UploadLocalOrderThumbAsync("TEST-ORDER", "TEST.pdf", 2, "jpeg", bytes);
        Assert.False(page2.Success);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Empty(delays);

        // 连续 404：1 次原始 + 2 次重试后停止，状态 404 返回给调用方。
        for (var i = 0; i < 3; i++) handler.Enqueue(_ => Json(HttpStatusCode.NotFound, "{\"success\":false,\"message\":\"订单不存在\"}"));
        var exhausted = await client.UploadLocalOrderThumbAsync("TEST-ORDER", "TEST.pdf", 1, "jpeg", bytes);
        Assert.False(exhausted.Success);
        Assert.Equal(404, exhausted.Status);
        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal(new[] { TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3.0) }, delays);
    }

    [Fact]
    public async Task Cloud_runtime_notifies_local_order_submitted_and_retention_and_clear_cache_events()
    {
        var dir = TempDir();
        try
        {
            var handler = new ScriptedHandler();
            handler.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"order_number\":\"HN20261230-CLOUD-1\"}"));
            handler.Enqueue(_ => Json(HttpStatusCode.InternalServerError, "{\"success\":false,\"message\":\"TEST-失败\"}"));
            handler.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"orders\":[]}"));
            handler.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"pricing\":{}}"));
            var channel = new StubChannel();
            await using var runtime = new CloudDesktopRuntime(Options(), dir, new HttpClient(handler), () => channel, delay: (_, _) => Task.CompletedTask);

            var submitted = new List<CloudLocalOrderSubmitted>();
            var retentions = new List<int>();
            var cleared = new List<string>();
            runtime.LocalOrderSubmitted += (_, e) => { lock (submitted) submitted.Add(e); };
            runtime.StorageRetentionChanged += (_, hours) => { lock (retentions) retentions.Add(hours); };
            runtime.ClearLocalCacheRequested += (_, message) => { lock (cleared) cleared.Add(message); };

            var payload = new JsonObject { ["order_number"] = "HN20261230-L1", ["files"] = new JsonArray(new JsonObject { ["file_name"] = "TEST-a.pdf" }) };
            var ok = await runtime.SubmitLocalOrderAsync(payload);
            Assert.True(ok.Success);
            var first = Assert.Single(submitted);
            Assert.Equal("HN20261230-CLOUD-1", first.OrderNumber);
            Assert.Same(payload, first.Payload);
            Assert.Equal("TEST-DEVICE-TOKEN", handler.Requests[0].Token);
            Assert.Equal("client-1", JsonNode.Parse(handler.Requests[0].Body)!["client_id"]!.GetValue<string>());

            var failed = await runtime.SubmitLocalOrderAsync(payload);
            Assert.False(failed.Success);
            Assert.Single(submitted); // 失败不触发补传事件

            runtime.Start();
            await WaitUntilAsync(() => runtime.Session.State == RealtimeChannelState.Connected, "运行时连接 stub 通道");
            channel.Emit("storage_config_updated", new JsonObject { ["retention_days"] = 7, ["retention_hours"] = 0 });
            channel.Emit("storage_config_updated", new JsonObject { ["retention_days"] = 0, ["retention_hours"] = 0 });
            channel.Emit("storage_config_updated", new JsonObject { ["retention_days"] = 3, ["retention_hours"] = 6 });
            channel.Emit("clear_local_cache", new JsonObject { ["message"] = "TEST-管理员清空缓存" });
            await WaitUntilAsync(() =>
            {
                lock (retentions)
                {
                    lock (cleared)
                    {
                        return retentions.Count == 3 && cleared.Count == 1;
                    }
                }
            }, "收到保留期与清空缓存事件");
            Assert.Equal(new[] { 168, 24, 78 }, retentions);
            Assert.Equal("TEST-管理员清空缓存", cleared[0]);
            await runtime.StopAsync();
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public async Task Local_order_thumb_uploader_reads_stored_pages_and_uploads_first_six_with_file_name_key()
    {
        var dir = TempDir();
        try
        {
            var store = new LocalThumbStore(dir);
            var fileBytes = new List<byte[]>();
            for (var page = 1; page <= 7; page++)
            {
                var bytes = new byte[] { 0xFF, 0xD8, 0xFF, (byte)page };
                fileBytes.Add(bytes);
                LocalThumbStore.Save(dir, "HN20261230-L1", "TEST-Report 01.PDF", bytes, "jpeg", page);
            }
            var handler = new ScriptedHandler();
            for (var i = 0; i < 6; i++) handler.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"pages\":6}"));
            await using var runtime = new CloudDesktopRuntime(Options(), dir, new HttpClient(handler), () => new StubChannel(), delay: (_, _) => Task.CompletedTask);
            var payload = new JsonObject
            {
                ["files"] = new JsonArray(
                    new JsonObject { ["file_name"] = "TEST-Report 01.PDF" },
                    new JsonObject { ["file_name"] = "TEST-missing.pdf" }),
            };
            var logs = new List<string>();
            var uploaded = await LocalOrderThumbUploader.UploadOrderThumbsAsync(store, "HN20261230-L1", payload, runtime, logs.Add);
            Assert.Equal(6, uploaded);
            Assert.Equal(6, handler.Requests.Count);
            for (var i = 0; i < 6; i++)
            {
                var request = handler.Requests[i];
                Assert.Equal("/api/local/order_thumb", request.Path);
                var body = JsonNode.Parse(request.Body)!.AsObject();
                Assert.Equal("HN20261230-L1", body["order_number"]!.GetValue<string>());
                Assert.Equal("TEST-Report 01.PDF", body["name"]!.GetValue<string>());
                Assert.Equal(i + 1, body["page"]!.GetValue<int>());
                Assert.Equal("jpeg", body["fmt"]!.GetValue<string>());
                Assert.Equal(Convert.ToBase64String(fileBytes[i]), body["data"]!.GetValue<string>());
                Assert.False(body.ContainsKey("file_id"));
                Assert.False(body.ContainsKey("original_name"));
            }
            Assert.Contains(logs, line => line.Contains("已补传", StringComparison.Ordinal));
        }
        finally { Cleanup(dir); }
    }

    [Fact]
    public void Flush_offline_local_orders_uploads_renamed_local_thumbs_after_success()
    {
        var dir = TempDir();
        try
        {
            RunSta(() =>
            {
                var handler = new ScriptedHandler();
                handler.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"order_number\":\"HN20261230-CLOUD1\"}"));
                for (var i = 0; i < 2; i++)
                {
                    handler.Enqueue(_ => Json(HttpStatusCode.OK, "{\"success\":true,\"pages\":2}"));
                }
                var runtime = new CloudDesktopRuntime(Options(), dir, new HttpClient(handler), () => new StubChannel(), delay: (_, _) => Task.CompletedTask);
                var window = new MainWindow(loadPreferences: false)
                {
                    SprintDataDirectory = dir,
                    SuppressLoadedSideEffects = true,
                };
                try
                {
                    window.SetCloudRuntimeForTest(runtime);
                    var page1 = new byte[] { 0xFF, 0xD8, 0xFF, 1 };
                    var page2 = new byte[] { 0xFF, 0xD8, 0xFF, 2 };
                    LocalThumbStore.Save(dir, "HN20261230-L1", "TEST-a.pdf", page1, "jpeg", 1);
                    LocalThumbStore.Save(dir, "HN20261230-L1", "TEST-a.pdf", page2, "jpeg", 2);
                    var payload = new JsonObject
                    {
                        ["order_number"] = "HN20261230-L1",
                        ["owner_name"] = "TEST-Owner",
                        ["files"] = new JsonArray(new JsonObject { ["file_name"] = "TEST-a.pdf", ["page_count"] = 2, ["copies"] = 1 }),
                    };
                    var store = OfflineOrderStore.ForDataDirectory(dir);
                    store.Enqueue("HN20261230-L1", "TEST-Owner", payload, "离线暂存");
                    Assert.Equal(1, store.PendingCount());

                    var flush = window.FlushOfflineLocalOrdersAsync();
                    PumpUntil(flush);
                    Assert.Equal(1, Completed(flush));
                    Assert.Equal(0, store.PendingCount());
                    var thumbs = new LocalThumbStore(dir);
                    Assert.Equal("", thumbs.Find("HN20261230-L1", "TEST-a.pdf", 1));
                    Assert.NotEqual("", thumbs.Find("HN20261230-CLOUD1", "TEST-a.pdf", 1));
                    Assert.NotEqual("", thumbs.Find("HN20261230-CLOUD1", "TEST-a.pdf", 2));

                    var thumbRequests = handler.Requests.Where(r => r.Path == "/api/local/order_thumb").ToList();
                    Assert.Equal(2, thumbRequests.Count);
                    Assert.All(thumbRequests, request =>
                    {
                        var body = JsonNode.Parse(request.Body)!.AsObject();
                        Assert.Equal("HN20261230-CLOUD1", body["order_number"]!.GetValue<string>());
                        Assert.Equal("TEST-a.pdf", body["name"]!.GetValue<string>());
                    });
                    Assert.Equal(new[] { 1, 2 }, thumbRequests
                        .Select(r => JsonNode.Parse(r.Body)!["page"]!.GetValue<int>())
                        .OrderBy(p => p).ToArray());
                }
                finally
                {
                    try { window.Close(); } catch (Exception) { }
                    try { Completed(runtime.DisposeAsync().AsTask()); } catch (Exception) { }
                }
            });
        }
        finally { Cleanup(dir); }
    }
}
