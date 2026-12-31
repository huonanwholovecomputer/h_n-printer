using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Hn.Desktop.Interaction;
using Hn.Desktop.ViewModels;
using Hn.Persistence;
using Hn.Printing;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 主窗口接线验收（2026-12-31 同步 Python verify_split_print_window.py ②）：
/// 空白页拆单一整段（询问 → 记住不再问 → 打印单面组 → 取走确认 → 打印双面组）
/// 全部驱动同一个 SplitPrintDialog 对象；取纸确认后才扣出纸槽台账；窗口收尾自动隐藏。
/// </summary>
public class SplitDialogMainWindowTests
{
    private sealed class RecordingSink : IPrintSprintSink
    {
        public List<PrintSprintEvent> Events { get; } = new();
        public Task HandleAsync(PrintSprintEvent printEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(printEvent);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void MainWindow_drives_one_split_dialog_through_blank_flow_and_remembers_choice()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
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

                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                RunAsyncInDispatcher(ScenarioAsync);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(40)), "SplitDialog MainWindow STA 测试超时");
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }

    [Fact]
    public void MainWindow_gates_big_job_chunks_through_the_same_dialog_when_interactive()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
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

                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                RunAsyncInDispatcher(BigJobScenarioAsync);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "BigJob MainWindow STA 测试超时");
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }

    private static async Task BigJobScenarioAsync()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "hn-bigjob-dialog-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        MainWindow? window = null;
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "hundred_pages.pdf");
            Assert.True(File.Exists(fixture), "fixture missing: " + fixture);
            var source = Path.Combine(dataDir, "TEST-100页.pdf");
            File.Copy(fixture, source);
            var sink = new RecordingSink();
            window = new MainWindow(loadPreferences: false)
            {
                SprintDataDirectory = dataDir,
                SuppressLoadedSideEffects = true,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
            };
            window.PrintSinkFactory = () => sink;
            window.PrintThumbnailFactory = _ => null;
            window.PrintBackendFactory = _ => new RecordOnlyBackend();
            window.Show();
            Pump();
            window.AddPaths(new[] { source });
            var row = Assert.Single(window.Files);
            row.PageCountText = "100";
            Pump();

            var runTask = window.RunPrintSprintAsync(new PrintSafetyGate(), PrintSequenceMode.Simplex, interactive: true);
            PumpUntil(() => window.SplitDialogForTest is { IsVisible: true, CurrentStage: "big_wait" },
                "大作业第 1 块出完等待确认");
            var dialog = window.SplitDialogForTest!;
            Assert.Equal("big_job", dialog.CurrentMode);
            Assert.Equal("大作业分块打印", dialog.TitleText.Text);
            Assert.Contains("第1块", dialog.StepsText);
            Assert.Contains("第3块", dialog.StepsText);
            Assert.Equal("第 1 / 3 块已出完（40 面）", dialog.StatusTextValue);
            Assert.Equal("开始打印第 2 / 3 块", dialog.PrimaryText);
            Assert.Equal(Visibility.Visible, dialog.ProgressBox.Visibility);
            Assert.Contains("已送 40 / 100 面", dialog.ProgressText.Text);
            // 等待确认下一块时关窗无效
            dialog.Close();
            Pump();
            Assert.True(dialog.IsVisible);
            Assert.Equal("开始打印第 2 / 3 块", dialog.PrimaryText);

            Click(dialog.PrimaryButton);
            PumpUntil(() => ReferenceEquals(window.SplitDialogForTest, dialog)
                && dialog.IsVisible && dialog.CurrentStage == "big_wait"
                && dialog.StatusTextValue.Contains("第 2 / 3 块已出完"), "大作业第 2 块出完等待确认");
            Assert.Equal("开始打印第 3 / 3 块", dialog.PrimaryText);
            Assert.Contains("已送 80 / 100 面", dialog.ProgressText.Text);

            Click(dialog.PrimaryButton);
            PumpUntil(() => runTask.IsCompleted, "大作业分块打印完成");
            var snapshot = await runTask;
            Assert.Equal(PrintJobPhase.Completed, snapshot.Phase);
            Assert.Single(sink.Events);
            Assert.Equal(PrintSprintEventKind.Printed, sink.Events[0].Kind);
            Assert.Equal("TEST-100页.pdf", sink.Events[0].Job.DisplayName);
            Assert.False(dialog.IsVisible);
            Assert.Equal("done", dialog.CurrentStage);
            Assert.Equal("idle", dialog.CurrentMode);
        }
        finally
        {
            if (window is not null)
            {
                window.DisposeForSelfTest();
                try { window.Close(); } catch (InvalidOperationException) { }
            }

            Pump();
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { }
        }
    }

    private static async Task ScenarioAsync()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "hn-split-dialog-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        MainWindow? window = null;
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "mixed_sizes.pdf");
            Assert.True(File.Exists(fixture), "fixture missing: " + fixture);
            var duplexPath = Path.Combine(dataDir, "TEST-D.pdf");
            var simplexPath = Path.Combine(dataDir, "TEST-S.pdf");
            File.Copy(fixture, duplexPath);
            File.Copy(fixture, simplexPath);
            var trayPath = Path.Combine(dataDir, "tray.json");
            File.WriteAllText(trayPath, "{\"sheets\":5}", new UTF8Encoding(false));

            var sink = new RecordingSink();
            window = new MainWindow(loadPreferences: false)
            {
                SprintDataDirectory = dataDir,
                SuppressLoadedSideEffects = true,
                TrayLedgerPath = trayPath,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
            };
            window.PrintSinkFactory = () => sink;
            window.PrintThumbnailFactory = _ => null;
            window.PrintBackendFactory = _ => new RecordOnlyBackend();
            window.ManualFlipHandler = async coordinator => await coordinator.ContinuePass2Async();
            window.Show();
            Pump();
            window.AddPaths(new[] { duplexPath, simplexPath });
            var rows = window.Files.ToList();
            Assert.Equal(2, rows.Count);
            rows[0].PageCountText = "2"; // 双面组：1 张纸、0 空白
            rows[1].PageCountText = "1"; // 单面组：1 张纸、1 空白（2 张里 1 张 = 50% ≥ 40%）
            Pump();

            var runTask = window.RunPrintSprintAsync(new PrintSafetyGate(), PrintSequenceMode.ManualDuplex, interactive: true);
            PumpUntil(() => window.SplitDialogForTest is { IsVisible: true, CurrentStage: "ask" }, "拆单询问窗出现");
            var dialog = window.SplitDialogForTest!;
            Assert.Equal("blank", dialog.CurrentMode);
            Assert.Equal("这一单要拆成两次打印吗？", dialog.StatusTextValue);
            Assert.Contains("只需单面的文件 1 个，需要双面的文件 1 个", dialog.DetailTextValue);
            Assert.Contains("只需单面的文件", dialog.DetailTextValue);
            Assert.Contains("触发阈值：比例 ≥40% 或 张数 ≥30 张", dialog.DetailTextValue);
            Assert.Equal(Visibility.Visible, dialog.RememberCheck.Visibility);

            dialog.RememberCheck.IsChecked = true;
            Click(dialog.PrimaryButton);
            PumpUntil(() => ReferenceEquals(window.SplitDialogForTest, dialog)
                && dialog.CurrentStage == "pickup" && dialog.IsVisible, "取纸确认阶段（同一窗口）");
            Assert.Equal(5, JsonNode.Parse(File.ReadAllText(trayPath))!["sheets"]!.GetValue<int>());
            Assert.Equal("已取走，开始打印双面文件", dialog.PrimaryText);
            Assert.Contains("单面组已打完", dialog.StatusTextValue);
            Assert.Equal("还没取走，照打", dialog.SecondaryText);

            Click(dialog.PrimaryButton);
            PumpUntil(() => runTask.IsCompleted, "整批打印完成");
            var snapshot = await runTask;
            Assert.Equal(PrintJobPhase.Completed, snapshot.Phase);
            var batch = window.LastBlankSplitResult!;
            Assert.True(batch.Success, batch.Error);
            Assert.True(batch.SplitApplied);
            Assert.Equal(1, batch.SimplexBlockCount);
            Assert.Equal(1, batch.SheetsTaken);
            Assert.Equal(5, batch.TrayBefore);
            Assert.Equal(4, batch.TrayAfter);
            Assert.Equal(2, batch.PrintedCount);
            Assert.Equal(30, batch.MinBlanks);
            Assert.Equal(new[] { "TEST-S.pdf", "TEST-D.pdf" }, sink.Events.Select(e => e.Job.DisplayName).ToArray());
            Assert.All(sink.Events, e => Assert.Equal(PrintSprintEventKind.Printed, e.Kind));
            Assert.Equal(4, JsonNode.Parse(File.ReadAllText(trayPath))!["sheets"]!.GetValue<int>());
            var config = PrintConfigStore.Read(Path.Combine(dataDir, "print_config.json"));
            Assert.False(config.BlankSplitAsk);
            Assert.Contains("已记住：以后达到拆单条件直接拆成两次", string.Join("\n", window.Logs));
            Assert.False(dialog.IsVisible);
            Assert.Equal("done", dialog.CurrentStage);
        }
        finally
        {
            if (window is not null)
            {
                window.DisposeForSelfTest();
                try { window.Close(); } catch (InvalidOperationException) { }
            }

            Pump();
            try { Directory.Delete(dataDir, recursive: true); } catch (IOException) { }
        }
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void PumpUntil(Func<bool> condition, string what, int timeoutMs = 10000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("等待超时：" + what);
            }

            Pump();
            Thread.Sleep(5);
        }
    }

    private static void RunAsyncInDispatcher(Func<Task> action)
    {
        var task = action();
        while (!task.IsCompleted)
        {
            Pump();
            Thread.Sleep(1);
        }

        if (task.IsFaulted)
        {
            ExceptionDispatchInfo.Capture(task.Exception!.InnerException ?? task.Exception).Throw();
        }

        if (task.IsCanceled) throw new OperationCanceledException();
    }
}
