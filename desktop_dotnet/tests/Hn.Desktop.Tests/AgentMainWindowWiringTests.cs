using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.ViewModels;
using Hn.LocalServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Hn.Desktop.Tests;

public class AgentMainWindowWiringTests
{
    private sealed class RecordingSink : IPrintSprintSink
    {
        public List<PrintSprintEvent> Events { get; } = new();
        public Task HandleAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken = default) { Events.Add(printEvent); return Task.CompletedTask; }
    }

    private static void Run(string dir, ref Exception? failure)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        var dispatcher = Dispatcher.CurrentDispatcher;
        T Wait<T>(Func<Task<T>> start)
        {
            var frame = new DispatcherFrame();
            var task = start();
            task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            return task.GetAwaiter().GetResult();
        }
        void WaitVoid(Func<Task> start) => Wait(async () => { await start().ConfigureAwait(true); return true; });

        LocalHttpHost? fakeHost = null;
        MainWindow? window = null;
        try
        {
            fakeHost = LocalHttpHost.StartAsync(new LocalHttpHostOptions { Port = 0 }, a =>
            {
                a.MapGet("/api/printer/orders", (HttpContext ctx) => Results.Json(new
                {
                    success = true, data = new
                    {
                        orders = new[] { new { order_id = 7, order_number = "HN20261221-0001", owner = "TEST-Old" } },
                        total = 1, limit = 5, offset = 0, since = "", until = "", summary = new { },
                    },
                }));
                a.MapGet("/api/admin/statistics/revenue", () => Results.Json(new
                {
                    success = true, data = new { assignable_users = new[] { new { openid = "TEST-OPENID", nickname = "TEST-Member" } } },
                }));
                a.MapPost("/api/admin/order_user", async (HttpContext ctx) =>
                {
                    using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                    var body = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
                    ctx.Response.ContentType = "application/json; charset=utf-8";
                    await ctx.Response.WriteAsync(new JsonObject
                    {
                        ["success"] = true, ["data"] = new JsonObject
                        {
                            ["order_id"] = body["order_id"]?.GetValue<string>() ?? "7", ["previous_openid"] = "TEST-Old",
                            ["openid"] = body["openid"]?.GetValue<string>() ?? "", ["nickname"] = "TEST-Member",
                            ["manual_user_by"] = body["by"]?.GetValue<string>() ?? "", ["manual_user_at"] = "2026-12-21 17:00:00",
                        },
                    }.ToJsonString());
                });
            }).GetAwaiter().GetResult();
            File.WriteAllText(Path.Combine(dir, "print_config.json"), new JsonObject
            {
                ["cloud_enabled"] = true, ["cloud_api_url"] = fakeHost.BaseUrl, ["cloud_token"] = "TEST-CLOUD-TOKEN",
                ["cloud_client_id"] = "TEST-CLIENT-WIRING", ["cloud_device_name"] = "TEST-PC", ["cloud_owner_name"] = "TEST-Owner",
            }.ToJsonString());
            window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir };
            var sink = new RecordingSink();
            window.PrintSinkFactory = () => sink;
            WaitVoid(() => window.EnsureAgentApiAsync());
            var server = window.AgentApiServerForTest!;
            var state = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "agent_api.json")))!.AsObject();
            var token = state["token"]!.GetValue<string>();
            using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            JsonObject Agent(string op, object? p = null)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "/api")
                {
                    Content = new StringContent(new JsonObject { ["op"] = op, ["params"] = p is null ? new JsonObject() : JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(p)) }.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                req.Headers.TryAddWithoutValidation("X-Agent-Token", token);
                var resp = Wait(() => http.SendAsync(req));
                var json = JsonNode.Parse(resp.Content.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();
                if (resp.StatusCode != HttpStatusCode.OK) throw new InvalidOperationException(op + " -> " + resp.StatusCode + " " + json.ToJsonString());
                return json["result"]!.AsObject();
            }

            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "mixed_sizes.pdf");
            var second = Path.Combine(dir, "TEST-second.pdf");
            File.Copy(fixture, second);
            WaitVoid(() => window.AddPathsAsync(new[] { fixture }));
            var row = Assert.Single(window.Files);
            Assert.True(row.PageCount > 0, "主窗口 AddPathsAsync 应经 PdfInspectService 填入真实页数");
            Assert.Contains("inspect", row.PageCountSourceText);
            var inspected = Agent("tabs.get");
            var job0 = inspected["jobs"]![0]!.AsObject();
            Assert.Equal(row.PageCount, job0["page_count"]!.GetValue<int>());
            Assert.True(job0["pages_known"]!.GetValue<bool>());

            // 主窗口改参数 → Agent 立即看到同一份
            row.CopiesText = "3"; row.PageRange = "1-2"; row.AgentDuplex = "on"; row.AgentRemark = "TEST-UI";
            var afterUi = Agent("tabs.get")["jobs"]![0]!.AsObject();
            Assert.Equal(3, afterUi["copies"]!.GetValue<int>());
            Assert.Equal("1-2", afterUi["page_range"]!.GetValue<string>());
            Assert.Equal("on", afterUi["duplex"]!.GetValue<string>());
            Assert.Equal("TEST-UI", afterUi["remark"]!.GetValue<string>());

            // Agent 增改排序 → 主窗口 Files 实时同步 + FileStaging
            var added = Agent("files.add", new { paths = new[] { second } });
            Assert.Equal(1, added["added"]!.GetValue<int>());
            Assert.Equal(2, window.Files.Count);
            var stagedRow = window.Files.Single(r => r.Path == second);
            Assert.StartsWith(Path.Combine(dir, "file_cache"), stagedRow.StagedPath);
            Assert.True(File.Exists(stagedRow.StagedPath));
            Assert.True(stagedRow.PageCount > 0);
            Agent("files.update", new { tab = "1", index = 0, copies = 2, @remark = "TEST-AGENT", duplex = "off" });
            Assert.Equal("2", row.CopiesText);
            Assert.Equal("TEST-AGENT", row.AgentRemark);
            Assert.Equal("off", row.AgentDuplex);
            Agent("files.reorder", new { tab = "1", index = 1, target = 0 });
            Assert.Equal(second, window.Files[0].Path);
            Agent("files.remove", new { tab = "1", index = 0 });
            Assert.Single(window.Files);
            Assert.Equal(fixture, window.Files[0].Path);
            Agent("files.add", new { paths = new[] { second } });

            // tabs.print 走主窗口受控 RecordOnly 入口：确认后调用既有打印协调器，默认闸门绝不出纸
            var printed = Agent("tabs.print", new { tab = "1", confirm = true });
            Assert.True(printed["started"]!.GetValue<bool>());
            Assert.Equal("record-only", printed["backend"]!.GetValue<string>());
            Assert.NotNull(window.LastPrintSnapshot);
            Assert.NotEmpty(sink.Events);
            Assert.NotEqual(PrintJobPhase.Failed, window.LastPrintSnapshot!.Phase);

            // 云端：配置来自 print_config.json；cloud.orders 真走 fake 云端；owner 拒绝→approval_denied，批准后经本地财务会话代理写
            var orders = Agent("cloud.orders", new { order = "HN20261221-0001", limit = 5 });
            Assert.Equal(1, orders["total"]!.GetValue<int>());
            Assert.Equal("HN20261221-0001", orders["orders"]![0]!["order_number"]!.GetValue<string>());
            var req = new HttpRequestMessage(HttpMethod.Post, "/api")
            {
                Content = new StringContent("{\"op\":\"cloud.order_owner\",\"params\":{\"order\":\"HN20261221-0001\",\"user\":\"TEST-Member\",\"by\":\"TEST-Op\"}}", Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("X-Agent-Token", token);
            var deniedResp = Wait(() => http.SendAsync(req));
            Assert.Equal(HttpStatusCode.Forbidden, deniedResp.StatusCode);
            Assert.Equal("approval_denied", JsonNode.Parse(deniedResp.Content.ReadAsStringAsync().GetAwaiter().GetResult())!["error"]!["code"]!.GetValue<string>());

            var settlement = Wait(() => window.EnsureSettlementServerAsync());
            using (var local = new HttpClient { BaseAddress = new Uri(settlement.BaseUrl) })
            {
                using var setupReq = new HttpRequestMessage(HttpMethod.Post, "/api/local/finance_auth/setup")
                {
                    Content = new StringContent("{\"module\":\"orderstatus\",\"new_password\":\"TEST-Pass-123\"}", Encoding.UTF8, "application/json"),
                };
                setupReq.Headers.TryAddWithoutValidation("X-Launch-Token", settlement.LaunchToken);
                var setupResp = Wait(() => local.SendAsync(setupReq));
                Assert.Equal(HttpStatusCode.OK, setupResp.StatusCode);
            }
            window.AgentOwnerApprovalHandler = (order, targetUser, by) => Task.FromResult<string?>("TEST-Pass-123");
            var owned = Agent("cloud.order_owner", new { order = "HN20261221-0001", user = "TEST-Member", by = "TEST-Op" });
            Assert.Equal("TEST-OPENID", owned["openid"]!.GetValue<string>());
            Assert.Equal("TEST-Op", owned["manual_user_by"]!.GetValue<string>());
            Assert.Equal("TEST-Member", owned["nickname"]!.GetValue<string>());
            window.DisposeForSelfTest();
            Assert.False(File.Exists(Path.Combine(dir, "agent_api.json")));
        }
        catch (Exception exception) { failure = exception; }
        finally
        {
            try { window?.DisposeForSelfTest(); } catch (Exception) { }
            try { if (fakeHost is not null) Task.Run(async () => await fakeHost.DisposeAsync()).GetAwaiter().GetResult(); } catch (Exception) { }
        }
    }

    [Fact]
    public void MainWindow_agent_files_are_bidirectionally_synced_and_use_pdf_inspect_record_only_and_cloud_callbacks()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-agent-wire-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            Exception? inner = null;
            try { Run(dir, ref inner); }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
            failure = inner;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)), "Agent 主机接线 STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}
