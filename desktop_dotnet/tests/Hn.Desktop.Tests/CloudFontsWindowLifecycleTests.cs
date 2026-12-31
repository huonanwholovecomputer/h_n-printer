using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.Fonts;
using Xunit;

namespace Hn.Desktop.Tests;

public class CloudFontsWindowLifecycleTests
{
    private sealed class StubIssuer : ICloudDeviceTokenIssuer
    {
        public Task<CloudTokenIssueResult> IssueAsync(CloudCredentials deadCredentials, CancellationToken cancellationToken = default) =>
            Task.FromResult(CloudTokenIssueResult.Succeeded("TEST-FRESH-DEVICE-TOKEN"));
    }

    private sealed class BlockingCatalogHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource<HttpResponseMessage> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> CancelObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Entered.TrySetResult(true);
            if (cancellationToken.CanBeCanceled)
            {
                cancellationToken.Register(() => CancelObserved.TrySetResult(true));
            }

            // 故意忽略取消令牌等待外部放行，用于模拟“晚到结果”验证关闭后的防回调。
            return await _release.Task.ConfigureAwait(false);
        }

        public void Complete(HttpStatusCode statusCode, string json) =>
            _release.TrySetResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    private const string CatalogJson =
        "{\"success\":true,\"etag\":\"v1\",\"generated_at\":\"2026-12-21\",\"fonts\":[{\"id\":\"font-1\",\"family\":\"TEST黑体\",\"status\":\"available\",\"sha256\":\"TEST-SHA256\",\"ext\":\".ttf\",\"size\":123}],\"wants\":[],\"counts\":{\"fonts\":1}}";

    private static CloudFontClient CreateClient(HttpMessageHandler handler)
    {
        var recovery = new CloudDeviceTokenRecovery(
            new CloudCredentials("TEST-DEVICE-TOKEN", "TEST-LEGACY-TOKEN", "client-1"),
            new StubIssuer());
        return new CloudFontClient(new HttpClient(handler), "https://cloud.example.test", "client-1", recovery);
    }

    private static CloudFontsWindow CreateWindow(string dir, CloudFontClient client)
    {
        var window = new CloudFontsWindow(CloudClientOptions.FromConfig(null, dir), dir, client)
        {
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
        };
        return window;
    }

    private static void RunOnSta(Action scenario)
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
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml"),
                    });
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml"),
                    });
                }

                scenario();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "CloudFontsWindow STA 测试超时");
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("等待超时：" + what);
            }

            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }

    [Fact]
    public void Closing_cancels_inflight_refresh_and_late_catalog_result_never_touches_closed_window()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-fonts-close-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            RunOnSta(() =>
            {
                Exception? unhandled = null;
                Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
                {
                    unhandled = e.Exception;
                    e.Handled = true;
                };
                var handler = new BlockingCatalogHandler();
                var window = CreateWindow(dir, CreateClient(handler));
                try
                {
                    window.Show();
                    PumpUntil(() => handler.Entered.Task.IsCompleted, "catalog request started");
                    Assert.False(window.IsClosedForWork);
                    Assert.Equal("正在读取云端字体清单…", window.StatusText.Text);
                    var statusAtClose = window.StatusText.Text;
                    var connectionAtClose = window.ConnectionText.Text;
                    var countAtClose = window.CountText.Text;

                    window.Close();
                    Assert.True(window.IsClosedForWork);
                    PumpUntil(() => handler.CancelObserved.Task.IsCompleted, "cancellation token observed by handler");

                    // 传输层忽略取消、晚到返回成功清单：仍不得更新已关窗的 Rows/StatusText/ConnectionText/CountText。
                    handler.Complete(HttpStatusCode.OK, CatalogJson);
                    var drain = window.WaitForPendingOperationsAsync();
                    PumpUntil(() => drain.IsCompleted, "pending refresh drained");
                    Assert.True(drain.IsCompletedSuccessfully, "关窗后应等待在飞任务结束并释放");
                    Assert.Empty(window.Rows);
                    Assert.Equal(statusAtClose, window.StatusText.Text);
                    Assert.Equal(connectionAtClose, window.ConnectionText.Text);
                    Assert.Equal(countAtClose, window.CountText.Text);
                    Assert.Null(unhandled);
                }
                finally
                {
                    if (!window.IsClosedForWork)
                    {
                        window.Close();
                    }
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Refresh_still_populates_rows_when_window_stays_open_and_close_drains_cleanly()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-fonts-open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            RunOnSta(() =>
            {
                Exception? unhandled = null;
                Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
                {
                    unhandled = e.Exception;
                    e.Handled = true;
                };
                var handler = new BlockingCatalogHandler();
                handler.Complete(HttpStatusCode.OK, CatalogJson);
                var window = CreateWindow(dir, CreateClient(handler));
                try
                {
                    window.Show();
                    PumpUntil(() => window.Rows.Count == 1 && window.StatusText.Text == "就绪。", "catalog rows applied");
                    Assert.Equal("TEST黑体", window.Rows[0].Family);
                    Assert.True(window.Rows[0].CanInstall);
                    Assert.Contains("清单来源：网络", window.ConnectionText.Text);

                    window.Close();
                    Assert.True(window.IsClosedForWork);
                    var drain = window.WaitForPendingOperationsAsync();
                    PumpUntil(() => drain.IsCompleted, "pending operation drained");
                    Assert.True(drain.IsCompletedSuccessfully);
                    Assert.Null(unhandled);
                }
                finally
                {
                    if (!window.IsClosedForWork)
                    {
                        window.Close();
                    }
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Status_badges_are_plain_chinese_without_unicode_decorations()
    {
        static string Badge(string status, bool installed = false) =>
            new CloudFontRow("TEST-ID", "测试字体", status, "说明", "TEST-SHA", ".ttf", Installed: installed).StatusBadge;

        Assert.Equal("只有子集字体", Badge("subset"));
        Assert.Equal("无法修复", Badge("unfixable"));
        Assert.DoesNotContain("◐", Badge("subset"));
        Assert.DoesNotContain("✗", Badge("unfixable"));
        Assert.Equal("可一键装", Badge("available"));
        Assert.Equal("名称与内容不符", Badge("mismatch"));
        Assert.Equal("云端还没有", Badge("missing"));
        Assert.Equal("Word 云字体", Badge("exempt"));
        Assert.Equal("本机已装", Badge("installed"));
    }
}
