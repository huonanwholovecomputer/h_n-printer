using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Cloud;
using Hn.Desktop.Interaction;
using Hn.Desktop.Preferences;
using Hn.Desktop.Settings;
using Hn.Desktop.Themes;
using Hn.Desktop.ViewModels;
using Hn.Update;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 本轮界面修复回归：下载码窗紧凑高度、关于与主窗版本号、检查更新直接结果/跨线程刷新/进度条显示、
/// 日志窗云端设备列表与远端日志分片拉取、右侧日志原生滚轮不被平滑滚动拦截。
/// </summary>
public sealed class UiFollowupTests
{
    private static void PumpOnce() =>
        Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);

    private static void AwaitOnPump(Task task, string what)
    {
        PumpUntil(() => task.IsCompleted, what);
        if (task.IsFaulted) throw new Xunit.Sdk.XunitException(what + " 异常：" + (task.Exception!.InnerException ?? task.Exception));
        if (task.IsCanceled) throw new Xunit.Sdk.XunitException(what + " 被取消");
    }

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) throw new Xunit.Sdk.XunitException("超时：" + what);
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher) { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }

    private static void RunSta(Action action, int timeoutSeconds = 60)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                action();
            }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(timeoutSeconds)), "STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static void EnsureWpfResources()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        ThemeManager.ApplyDark(app, false);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    [Fact]
    public void Download_code_dialog_height_fits_content()
    {
        RunSta(() =>
        {
            EnsureWpfResources();
            var dialog = new DownloadCodeDialog(previewResult: new CloudDownloadCodeResult(
                true, "TEST-CODE", "periodic", "2027-01-25 23:59:59", true, "https://github.com/TEST/repo/releases", ""))
            {
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
            };
            try
            {
                dialog.Show();
                PumpOnce();
                dialog.UpdateLayout();
                Assert.Equal(SizeToContent.Height, dialog.SizeToContent);
                Assert.True(dialog.ActualHeight < 380, $"下载码窗内容自适应后仍过高：{dialog.ActualHeight}");
                Assert.True(dialog.ActualHeight >= 260, $"下载码窗过矮可能裁切内容：{dialog.ActualHeight}");
            }
            finally
            {
                dialog.Close();
            }
        });
    }

    [Fact]
    public void About_dialog_and_main_window_title_include_current_version_and_python_style_about_text()
    {
        RunSta(() =>
        {
            EnsureWpfResources();
            var version = BuildVersion.Current;
            var about = new AboutDialog();
            try
            {
                Assert.Contains("关于 HN 本地打印工具", about.Title);
                Assert.Contains("HN 本地打印工具", about.ProductVersionText.Text);
                Assert.Contains($"v{version}", about.ProductVersionText.Text);
                Assert.Equal(ResizeMode.NoResize, about.ResizeMode);
            }
            finally
            {
                about.Close();
            }

            var xaml = File.ReadAllText(Path.Combine(RepoRoot(), "desktop_dotnet", "src", "Hn.Desktop", "Interaction", "AboutDialog.xaml"));
            Assert.Contains("本地文件一键打印工具，支持多种文件格式。", xaml);
            Assert.Contains("支持拖放添加、自动计费、浅色/深色主题切换。", xaml);
            Assert.Contains("核心流程：文件 → PDF → Windows 原生 GDI 静默打印", xaml);
            Assert.Contains("外部工具（可选）", xaml);
            Assert.Contains("仅用于学习用途", xaml);
            Assert.Contains("github.com/huonanwholovecomputer/h_n-printer", xaml);

            var main = new MainWindow(loadPreferences: false);
            try
            {
                Assert.Equal($"HN 打印工具 v{version}", main.Title);
            }
            finally
            {
                main.DisposeForSelfTest();
            }
        });
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "desktop_dotnet"))) return dir.FullName;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录");
    }

    [Fact]
    public void Update_window_marshals_background_notifications_and_hides_progress_when_not_downloading()
    {
        RunSta(() =>
        {
            EnsureWpfResources();
            var vm = new UpdateCheckViewModel(
                _ => Task.FromResult(new UpdateCheckResult(true, false, "3.0.0", "3.0.0", null, null)),
                (_, _) => Task.FromResult(new UpdatePrepareResult(false, "TEST", null, null, null)),
                (_, _) => "TEST-update.cmd",
                "3.0.0", "TEST-INSTALL");
            var window = new UpdateWindow(vm, _ => false, "TEST-HN.exe");
            window.InitializeForDiagnostics();
            try
            {
                Assert.Equal(Visibility.Collapsed, window.Progress.Visibility);
                Assert.Equal(0, window.Progress.Value);

                // 模拟后台线程完成检查并直接 Raise PropertyChanged（没有经过 UI Dispatcher）：
                // 旧实现会在这里抛“调用线程无法访问此对象”，新实现必须切回 UI 线程刷新。
                var task = Task.Run(() => vm.CheckAsync());
                AwaitOnPump(task, "后台检查更新完成");
                PumpUntil(() => window.StatusText.Text.Contains("当前已是最新版本"), "更新窗状态刷新");
                Assert.Equal(UpdateUiState.UpToDate, vm.State);
                Assert.Contains("当前已是最新版本", window.StatusText.Text);
                Assert.Equal(Visibility.Collapsed, window.Progress.Visibility);
                Assert.Equal(Visibility.Collapsed, window.Progress.Visibility);
                Assert.Equal(Visibility.Visible, window.CloseButton.Visibility);
                Assert.Equal(Visibility.Visible, window.DownloadButton.Visibility);
                Assert.Equal(Visibility.Visible, window.InstallButton.Visibility);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Logs_window_lists_cloud_devices_and_pulls_remote_logs_by_chunks()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-logs-cloud-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            RunSta(() =>
            {
                EnsureWpfResources();
                DesktopLog.Append(dir, "LOCAL-LOG-LINE");
                var handler = new FakeLogsHandler();
                var http = new HttpClient(handler);
                var recovery = new CloudDeviceTokenRecovery(
                    new CloudCredentials("TEST-DEVICE-TOKEN", "TEST-TOKEN", "SELF-CLIENT"),
                    new CloudHttpDeviceTokenIssuer(http, "http://127.0.0.1:9", "SELF-CLIENT"));
                var cloud = new CloudHttpClient(http, "http://127.0.0.1:9", "SELF-CLIENT", recovery);
                var window = new LogsWindow(dir, cloud, "SELF-CLIENT");
                try
                {
                    window.InitializeForDiagnostics();
                    Assert.Single(window.Rows);
                    Assert.True(window.HasCloudClient);

                    var devicesTask = window.RefreshDevicesForTestAsync();
                    AwaitOnPump(devicesTask, "云端设备列表刷新完成");

                    // 本机第一项 + 两台远端（自己这台不重复列）；在线/离线与“待升级”标注正确。
                    Assert.Equal(3, window.DeviceBox.Items.Count);
                    Assert.Contains("已获取 3 个设备", window.DeviceStateText.Text);
                    var optionTexts = window.DeviceBox.Items.OfType<LogDeviceOption>().Select(option => option.Display).ToList();
                    Assert.Equal("本机（当前这台工具）", optionTexts[0]);
                    Assert.Contains("TEST-在线主机", optionTexts[1]);
                    Assert.Contains("● 在线", optionTexts[1]);
                    Assert.DoesNotContain("待升级", optionTexts[1]);
                    Assert.Contains("TEST-离线主机", optionTexts[2]);
                    Assert.Contains("○ 离线", optionTexts[2]);
                    Assert.Contains("（待升级）", optionTexts[2]);

                    var selectTask = window.SelectDeviceForTestAsync("dev-online");
                    AwaitOnPump(selectTask, "远端日志文件列表刷新完成");
                    Assert.Single(window.Rows);
                    Assert.True(window.Rows[0].IsRemote);
                    Assert.Equal("desktop-2027-01-01.log", window.Rows[0].Name);
                    Assert.Contains("设备：", window.SummaryText.Text);
                    Assert.Contains("共 1 个日志文件", window.SummaryText.Text);

                    // 选中远端文件后自动分片拉取（48 KB/片，直到 eof），正文与状态回填到 UI。
                    PumpUntil(() => window.LogContentBox.Text.Contains("REMOTE-LOG-END"), "远端日志分片拉取完成");
                    Assert.Contains("REMOTE-LOG-START", window.LogContentBox.Text);
                    Assert.Contains("已读取", window.StatusText.Text);
                    Assert.Single(window.Rows);
                    Assert.True(window.Rows[0].IsRemote);
                    var reads = handler.Requests.Where(r => r.Path == "/api/log/browse" && r.Body.Contains("\"action\":\"read\"")).ToList();
                    Assert.True(reads.Count >= 2, "60 KB 远端日志应至少分 2 片拉取；实际=" + reads.Count);
                    Assert.Contains(handler.Requests, r => r.Path == "/api/log/devices" && r.Method == "GET");
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void Logs_window_right_pane_is_not_intercepted_by_smooth_scroll()
    {
        RunSta(() =>
        {
            EnsureWpfResources();
            var dir = Path.Combine(Path.GetTempPath(), "hn-logs-wheel-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                for (var i = 0; i < 200; i++) DesktopLog.Append(dir, $"TEST wheel line {i:D3} " + new string('x', 120));
                var window = new LogsWindow(dir)
                {
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000,
                    Top = -20000,
                };
                try
                {
                    window.Show();
                    PumpOnce();
                    window.UpdateLayout();
                    PumpUntil(() => window.LogContentBox.Text.Contains("TEST wheel line 199"), "本地日志加载");
                    var textBox = window.LogContentBox;
                    var viewer = FindDescendant<ScrollViewer>(textBox);
                    Assert.NotNull(viewer);
                    Assert.True(viewer!.ScrollableHeight > 0, "日志正文应可滚动");
                    Assert.True(SmoothScroll.DefersToNativeTextBox(textBox));

                    var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                    {
                        RoutedEvent = UIElement.PreviewMouseWheelEvent,
                        Source = textBox,
                    };
                    textBox.RaiseEvent(args);
                    Assert.False(args.Handled, "右侧日志正文的滚轮不应被平滑滚动拦截，应留给 TextBox 原生滚动");
                    Assert.Equal(0, viewer.VerticalOffset);
                }
                finally
                {
                    window.Close();
                }
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });
    }

    private sealed class FakeLogsHandler : HttpMessageHandler
    {
        public List<(string Method, string Path, string Body)> Requests { get; } = new();

        private static readonly string RemoteContent =
            "REMOTE-LOG-START\n" + string.Concat(Enumerable.Repeat("REMOTE-LOG-LINE-0123456789-ABCDEFGHIJKLMNOPQRSTUVWXYZ\n", 1000)) + "REMOTE-LOG-END\n";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            lock (Requests) Requests.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body));
            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath == "/api/log/devices")
            {
                return Json(new JsonObject
                {
                    ["success"] = true,
                    ["proto"] = new JsonObject { ["log"] = 2 },
                    ["devices"] = new JsonArray
                    {
                        new JsonObject { ["client_id"] = "SELF-CLIENT", ["device_name"] = "TEST-本机", ["online"] = true, ["log_proto"] = 2 },
                        new JsonObject { ["client_id"] = "dev-online", ["device_name"] = "TEST-在线主机", ["online"] = true, ["log_proto"] = 2 },
                        new JsonObject { ["client_id"] = "dev-offline", ["device_name"] = "TEST-离线主机", ["online"] = false, ["log_proto"] = 1, ["sched_proto"] = 1 },
                    },
                });
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/api/log/browse")
            {
                var obj = JsonNode.Parse(body) as JsonObject;
                var action = obj?["action"]?.GetValue<string>() ?? "";
                var bytes = Encoding.UTF8.GetBytes(RemoteContent);
                if (action == "list")
                {
                    return Json(new JsonObject
                    {
                        ["success"] = true,
                        ["files"] = new JsonArray
                        {
                            new JsonObject { ["name"] = "desktop-2027-01-01.log", ["size"] = bytes.Length, ["mtime"] = 1798761600 },
                        },
                    });
                }

                if (action == "read")
                {
                    var offset = obj?["offset"] is JsonValue ov && ov.TryGetValue<int>(out var off) ? off : 0;
                    var max = obj?["max_bytes"] is JsonValue mv && mv.TryGetValue<int>(out var mb) ? mb : 48 * 1024;
                    offset = Math.Min(offset, bytes.Length);
                    var count = Math.Min(max, bytes.Length - offset);
                    var next = offset + count;
                    return Json(new JsonObject
                    {
                        ["success"] = true,
                        ["content"] = Encoding.UTF8.GetString(bytes, offset, count),
                        ["bytes"] = count,
                        ["next_offset"] = next,
                        ["eof"] = next >= bytes.Length,
                    });
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"success\":false,\"message\":\"TEST 404\"}", Encoding.UTF8, "application/json"),
            };
        }

        private static HttpResponseMessage Json(JsonNode node) =>
            new(HttpStatusCode.OK) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
    }
}
