using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Hn.Desktop.Settings;
using Hn.Desktop.ViewModels;
using Hn.Update;
using Xunit;

namespace Hn.Desktop.Tests;

public class UpdateWindowTests
{
    private static void RunScenario(string dir, ref Exception? failure)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        try
        {
            var staged = Path.Combine(dir, "ready-setup.exe");
            File.WriteAllBytes(staged, new byte[] { 77, 90 });
            var manifest = new ValidatedUpdateManifest("9.9.9", "https://hn-space.cn/updates/h_n_printer_setup_9.9.9.exe", "sha256", new string('a', 64), "ed25519", "TEST-SIG", "TEST 更新日志", new System.Text.Json.Nodes.JsonObject());
            var writes = 0; var launched = "";
            var cmdFile = Path.Combine(dir, "updates", "update.cmd");
            var vm = new UpdateCheckViewModel(
                _ => Task.FromResult(new UpdateCheckResult(true, true, "3.0.0", "9.9.9", manifest, null)),
                (_, _) => Task.FromResult(new UpdatePrepareResult(true, null, "9.9.9", staged, "TEST-rollback-note")),
                (setup, exe) =>
                {
                    writes++;
                    Directory.CreateDirectory(Path.GetDirectoryName(cmdFile)!);
                    File.WriteAllText(cmdFile, "@echo off /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-");
                    Assert.Equal(staged, setup); Assert.Equal("TEST-exe", exe);
                    return cmdFile;
                }, "3.0.0", UpdateStager.DefaultInstallDirectory);
            vm.CheckAsync().GetAwaiter().GetResult();
            var window = new UpdateWindow(vm, cmd => { launched = cmd; return true; }, "TEST-exe");
            window.InitializeForDiagnostics();
            Assert.False(window.InstallButton.IsEnabled);
            Assert.Equal(0, writes);
            vm.DownloadAsync().GetAwaiter().GetResult();
            window.InitializeForDiagnostics();
            Assert.Equal(UpdateUiState.Ready, vm.State);
            Assert.True(window.InstallButton.IsEnabled);
            Assert.Equal(0, writes); // ready 不自动写 update.cmd/不安装
            Assert.False(File.Exists(cmdFile));
            Assert.Contains("previous", window.RollbackText.Text);
            window.InstallButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(1, writes);
            Assert.Equal(cmdFile, launched);
            Assert.Equal(cmdFile, window.LaunchedCommandPath);
            Assert.True(window.LastLaunchAccepted);
            Assert.Equal("TEST-exe", window.ExecutablePath);
        }
        catch (Exception exception) { failure = exception; }
    }

    [Fact]
    public void Update_window_only_runs_installer_after_explicit_click()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-update-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            Exception? inner = null;
            try { RunScenario(dir, ref inner); }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
            failure = inner;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "更新窗 STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}
