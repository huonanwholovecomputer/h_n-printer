using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Hn.Backend;
using Hn.Backend.Auth;
using Hn.Backend.Data;
using Hn.Cloud;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// C# 桌面端自动接单闭环的进程内真实集成测试：真实 Kestrel 后端 + 临时 SQLite + 主窗口云运行时
/// （auto 协议 → 原生 /ws/printer → 自动 claim → print_task 通知触发 HTTP 拉单 → 自动下载 → accept_order
/// → RecordOnly 打印 → print_success → 后端 ack/order=sent → 缩略图 JPEG 入库）。
/// </summary>
public class CloudAutoPrintEndToEndTests
{
    private sealed class FakeWeChat : IWeChatSessionClient
    {
        public Task<WeChatSessionResult> ExchangeAsync(string code, string appId, string appSecret, CancellationToken cancellationToken = default)
            => Task.FromResult(WeChatSessionResult.Success(code.StartsWith("TEST-CODE-", StringComparison.Ordinal) ? code["TEST-CODE-".Length..] : "wx-" + code));
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task<JsonObject> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"HTTP {(int)response.StatusCode}: {text}");
        return JsonNode.Parse(text)!.AsObject();
    }

    [Fact]
    public void MainWindow_auto_starts_cloud_runtime_and_auto_prints_auto_print_order_to_sent()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var previousDataEnv = Environment.GetEnvironmentVariable("HN_DESKTOP_DATA_DIR");
            var previousHeadless = Environment.GetEnvironmentVariable("HN_DESKTOP_HEADLESS");
            string? root = null;
            WebApplication? app = null;
            MainWindow? window = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var wpfApp = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                if (wpfApp.Resources.MergedDictionaries.Count == 0)
                {
                    wpfApp.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
                    wpfApp.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
                }

                root = Path.Combine(Path.GetTempPath(), "hn-desktop-auto-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                var dataDir = Path.Combine(root, "desktop-data");
                Directory.CreateDirectory(dataDir);
                Environment.SetEnvironmentVariable("HN_DESKTOP_DATA_DIR", dataDir);
                Environment.SetEnvironmentVariable("HN_DESKTOP_HEADLESS", "1");

                var port = FreePort();
                var baseUrl = $"http://127.0.0.1:{port}";
                var backendOptions = new BackendOptions
                {
                    DatabasePath = Path.Combine(root, "backend.db"),
                    ConversionLockDirectory = Path.Combine(root, "locks"),
                    PricingPath = Path.Combine(root, "pricing.json"),
                    RetentionConfigPath = Path.Combine(root, "retention_config.json"),
                    AvatarDirectory = Path.Combine(root, "avatars"),
                    UploadDirectory = Path.Combine(root, "uploads"),
                    FontDirectory = Path.Combine(root, "fonts"),
                    PublicBaseUrl = baseUrl,
                    LoginTokenSecret = "TEST-LOGIN-SECRET-NOT-REAL-0123456789",
                    SuperAdminOpenId = "TEST-SUPER-OPENID",
                    AdminOpenIds = new[] { "TEST-ADMIN-A" },
                    LegacyPrinterToken = "TEST-LEGACY-PRINTER-TOKEN",
                    WeChatAppId = "TEST-WX-APPID",
                    WeChatAppSecret = "TEST-WX-SECRET-NOT-REAL",
                    SchedulerEnabled = false,
                };

                RunAsyncInDispatcher(async () =>
                {
                    try
                    {
                    var host = BackendApplication.Create(new[] { "--urls", baseUrl }, backendOptions, new FakeWeChat());
                    app = host;
                    await host.StartAsync();
                    using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(20) };

                    // 模拟小程序登录（FakeWeChat 仅测试内使用）；管理员 openid 可下单。
                    var loginResp = await http.PostAsync("/api/login", new StringContent(
                        new JsonObject { ["code"] = "TEST-CODE-TEST-ADMIN-A" }.ToJsonString(), Encoding.UTF8, "application/json"));
                    var login = await JsonAsync(loginResp);
                    var bearer = login["token"]!.GetValue<string>();

                    // 只签发设备 token，不 claim：claim 必须由桌面运行时自己完成。
                    const string clientId = "TEST-DESKTOP-AUTO-01";
                    var tokenReq = new HttpRequestMessage(HttpMethod.Post, "/api/printer/token/create")
                    {
                        Content = new StringContent(new JsonObject
                        {
                            ["client_id"] = clientId, ["label"] = "desktop-auto-test", ["scopes"] = new JsonArray("print", "admin"),
                        }.ToJsonString(), Encoding.UTF8, "application/json"),
                    };
                    tokenReq.Headers.TryAddWithoutValidation("X-Printer-Token", "TEST-LEGACY-PRINTER-TOKEN");
                    var issued = await JsonAsync(await http.SendAsync(tokenReq));
                    var deviceToken = issued["token"]!.GetValue<string>();

                    var config = new JsonObject
                    {
                        ["cloud_enabled"] = true,
                        ["cloud_api_url"] = baseUrl,
                        ["cloud_client_id"] = clientId,
                        ["cloud_device_token"] = deviceToken,
                        ["cloud_token"] = "",
                        ["cloud_owner_name"] = "TEST-OPERATOR",
                        ["cloud_take_orders"] = true,
                        ["cloud_auto_accept"] = true,
                        ["cloud_realtime"] = "auto",
                        ["printer_name"] = "record-only",
                        ["external_watch_enabled"] = false,
                        ["blank_split_interactive"] = false,
                        ["tabs"] = new JsonArray(),
                        ["print_queue"] = new JsonArray(),
                    };
                    File.WriteAllText(Path.Combine(dataDir, "print_config.json"), config.ToJsonString());

                    var win = new MainWindow(loadPreferences: false)
                    {
                        SprintDataDirectory = dataDir,
                        CloudAutoPrintDebounce = TimeSpan.FromMilliseconds(100),
                    };
                    window = win;
                    await win.EnsureCloudRuntimeAsync();
                    Assert.NotNull(win.CloudRuntimeForTest);
                    Assert.True(win.CloudRuntimeForTest!.IsRunning);

                    // 等桌面运行时自己 claim 成功（后端 devices.claiming=1）。
                    await WaitForAsync(async () =>
                    {
                        await using var conn = await host.Services.GetRequiredService<SqliteConnectionFactory>().OpenAsync();
                        await using var q = conn.CreateCommand();
                        q.CommandText = "SELECT COALESCE(claiming,0) FROM devices WHERE client_id=$c"; q.Parameters.AddWithValue("$c", clientId);
                        return Convert.ToInt32(await q.ExecuteScalarAsync() ?? 0) == 1;
                    }, "桌面运行时自动 claim", TimeSpan.FromSeconds(10));

                    // 上传一个真实 3 页 PDF 并建 auto_print=true 订单（目标为本机设备）。
                    var pdfPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "mixed_sizes.pdf");
                    var pdfBytes = await File.ReadAllBytesAsync(pdfPath);
                    using var upload = new MultipartFormDataContent();
                    var fileContent = new ByteArrayContent(pdfBytes);
                    fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                    upload.Add(fileContent, "file", "TEST-auto-order.pdf");
                    var uploadReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = upload };
                    uploadReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                    var uploaded = await JsonAsync(await http.SendAsync(uploadReq));
                    var fileId = uploaded["file_id"]!.GetValue<string>();
                    var submitBody = new JsonObject
                    {
                        ["target_client_id"] = clientId, ["schedule_mode"] = "now", ["auto_print"] = true,
                        ["client_request_id"] = "TEST-DESKTOP-AUTO-REQ", ["owner_name"] = "测试顾客",
                        ["is_admin_print"] = false, ["client"] = "wechat",
                        ["files"] = new JsonArray(new JsonObject
                        {
                            ["file_id"] = fileId, ["file"] = "TEST-auto-order.pdf", ["copies"] = 1, ["duplex"] = "off",
                            ["page_count"] = 3, ["page_count_verified"] = true, ["page_range"] = "",
                        }),
                    };
                    var submitReq = new HttpRequestMessage(HttpMethod.Post, "/api/submit_order")
                    {
                        Content = new StringContent(submitBody.ToJsonString(), Encoding.UTF8, "application/json"),
                    };
                    submitReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                    var submit = await JsonAsync(await http.SendAsync(submitReq));
                    var orderId = submit["order_id"]?.GetValue<long>() ?? submit["order"]!["id"]!.GetValue<long>();

                    // 没有任何手工刷新/下载/打印：等桌面自动走完下载→accept→RecordOnly→print_success。
                    await WaitForAsync(async () =>
                    {
                        await using var conn = await host.Services.GetRequiredService<SqliteConnectionFactory>().OpenAsync();
                        await using var q = conn.CreateCommand();
                        q.CommandText = "SELECT status FROM orders WHERE id=$id"; q.Parameters.AddWithValue("$id", orderId);
                        var sent = string.Equals((string?)await q.ExecuteScalarAsync(), "sent", StringComparison.Ordinal);
                        return sent && win.LastPrintSnapshot?.Phase == PrintJobPhase.Completed;
                    }, "云端订单自动打印并回执 sent", TimeSpan.FromSeconds(25));

                    Assert.Equal(PrintJobPhase.Completed, win.LastPrintSnapshot?.Phase);
                    Assert.Equal(3, win.LastPrintSnapshot?.PagesSent);
                    Assert.Empty(win.Files); // 自动单不污染操作员文件列表

                    await using (var conn = await host.Services.GetRequiredService<SqliteConnectionFactory>().OpenAsync())
                    {
                        await using var order = conn.CreateCommand();
                        order.CommandText = "SELECT status, source FROM orders WHERE id=$id AND source='wechat'"; order.Parameters.AddWithValue("$id", orderId);
                        await using (var r = await order.ExecuteReaderAsync())
                        {
                            Assert.True(await r.ReadAsync());
                            Assert.Equal("sent", r.GetString(0));
                            Assert.Equal("wechat", r.GetString(1)); // 硬规矩 5：来源不被改写
                        }
                        await using var cloudThumb = conn.CreateCommand();
                        cloudThumb.CommandText = "SELECT COUNT(*) FROM cloud_file_thumbs WHERE file_id=$f AND fmt='jpeg'"; cloudThumb.Parameters.AddWithValue("$f", fileId);
                        Assert.Equal(1L, Convert.ToInt64(await cloudThumb.ExecuteScalarAsync()));
                        await using var localThumb = conn.CreateCommand();
                        localThumb.CommandText = "SELECT COUNT(*) FROM local_order_thumbs WHERE order_number=$o AND fmt='jpeg'";
                        localThumb.Parameters.AddWithValue("$o", submit["order_number"]?.GetValue<string>() ?? submit["order"]!["order_number"]!.GetValue<string>());
                        Assert.Equal(1L, Convert.ToInt64(await localThumb.ExecuteScalarAsync()));
                    }

                    win.DisposeForSelfTest();
                    }
                    finally
                    {
                        try { window?.DisposeForSelfTest(); } catch (Exception) { }
                        if (app is not null)
                        {
                            try { await app.StopAsync(); } catch (Exception) { }
                            try { await app.DisposeAsync(); } catch (Exception) { }
                        }
                    }
                });

                static void RunAsyncInDispatcher(Func<Task> action)
                {
                    var task = action();
                    while (!task.IsCompleted)
                    {
                        var frame = new DispatcherFrame();
                        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                        Dispatcher.PushFrame(frame);
                        Thread.Sleep(1);
                    }
                    if (task.IsFaulted) throw task.Exception!.InnerException ?? task.Exception;
                    if (task.IsCanceled) throw new OperationCanceledException();
                }

                static async Task WaitForAsync(Func<Task<bool>> condition, string what, TimeSpan timeout)
                {
                    var deadline = DateTime.UtcNow + timeout;
                    while (true)
                    {
                        if (await condition()) return;
                        if (DateTime.UtcNow > deadline) throw new TimeoutException("等待超时：" + what);
                        await Task.Delay(50);
                    }
                }
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                Environment.SetEnvironmentVariable("HN_DESKTOP_DATA_DIR", previousDataEnv);
                Environment.SetEnvironmentVariable("HN_DESKTOP_HEADLESS", previousHeadless);
                if (root is not null)
                {
                    try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "桌面自动接单集成测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}
