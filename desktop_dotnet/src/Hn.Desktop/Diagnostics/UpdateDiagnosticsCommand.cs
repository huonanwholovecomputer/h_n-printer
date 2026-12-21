using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Hn.Desktop.Settings;
using Hn.Desktop.Themes;
using Hn.Desktop.ViewModels;
using Hn.Update;

namespace Hn.Desktop.Diagnostics;

/// <summary>W5 更新窗无头探针/渲染（不联网、不写 update.cmd、不启动安装器）。</summary>
internal static class UpdateDiagnosticsCommand
{
    private static UpdateWindow Build()
    {
        var manifest = new ValidatedUpdateManifest("9.9.9", "https://hn-space.cn/updates/h_n_printer_setup_9.9.9.exe", "sha256", new string('a', 64), "ed25519", "TEST-SIG", "TEST 更新说明：修复与改进", new System.Text.Json.Nodes.JsonObject());
        var staged = Path.Combine(Path.GetTempPath(), "hn-update-probe-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(staged, new byte[] { 77, 90 });
        var vm = new UpdateCheckViewModel(
            _ => Task.FromResult(new UpdateCheckResult(true, true, "3.0.0", "9.9.9", manifest, null)),
            (_, _) => Task.FromResult(new UpdatePrepareResult(true, null, "9.9.9", staged, "TEST-rollback-note.txt")),
            (_, _) => "TEST-update.cmd", "3.0.0", "D:\\TEST-Install");
        var window = new UpdateWindow(vm, _ => false, "TEST-HN.exe");
        window.InitializeForDiagnostics();
        return window;
    }

    public static int RunProbe()
    {
        var checks = 0; var failures = new List<string>();
        void Check(string name, bool condition) { checks++; if (!condition) failures.Add(name); Console.WriteLine((condition ? "PASS " : "FAIL ") + name); }
        try
        {
            var window = Build();
            var vm = window.ViewModel;
            Check("initial version current 3.0.0 shown", window.VersionText.Text.Contains("3.0.0"));
            Check("initial state idle no download/install buttons", vm.State == UpdateUiState.Idle && !window.DownloadButton.IsEnabled && !window.InstallButton.IsEnabled);
            vm.CheckAsync().GetAwaiter().GetResult();
            window.InitializeForDiagnostics();
            Check("check available shows version/log/notes", vm.State == UpdateUiState.Available && window.VersionText.Text.Contains("9.9.9") && window.NotesText.Text.Contains("TEST 更新说明") && window.DownloadButton.IsEnabled && !window.InstallButton.IsEnabled);
            Check("before download progress is 0", window.Progress.Value == 0);
            vm.DownloadAsync().GetAwaiter().GetResult();
            window.InitializeForDiagnostics();
            Check("ready state enables explicit install button + rollback hint + progress 100", vm.State == UpdateUiState.Ready && window.InstallButton.IsEnabled && window.RollbackText.Text.Contains("previous") && window.RollbackText.Text.Contains("不会自动安装") && window.Progress.Value == 100);
            Check("no installer launched and no command written before explicit click", !window.LastLaunchAccepted && window.LaunchedCommandPath.Length == 0 && vm.CommandPath.Length == 0);
            if (window.Content is FrameworkElement content)
            {
                content.Measure(new Size(640, 460)); content.Arrange(new Rect(0, 0, 640, 460)); content.UpdateLayout();
                Check("content measured", content.ActualWidth > 0 && content.ActualHeight > 0);
            }
            else Check("content exists", false);
        }
        catch (Exception exception) { failures.Add("exception:" + exception.Message); Console.WriteLine("UPDATE PROBE FAIL " + exception); }
        Console.WriteLine($"UPDATE PROBE {checks - failures.Count}/{checks} OK");
        return failures.Count == 0 ? 0 : 1;
    }

    public static int RunRender(string outputPath, bool dark)
    {
        var fullPath = Path.GetFullPath(outputPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        if (dark) ThemeManager.ApplyDark(Application.Current, true);
        var window = Build();
        var vm = window.ViewModel;
        vm.CheckAsync().GetAwaiter().GetResult();
        vm.DownloadAsync().GetAwaiter().GetResult();
        window.InitializeForDiagnostics();
        const int width = 640, height = 460;
        if (window.Content is not FrameworkElement content) throw new InvalidOperationException("更新窗没有可渲染内容");
        content.Measure(new Size(width, height)); content.Arrange(new Rect(0, 0, width, height)); content.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen()) dc.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
        bitmap.Render(background); bitmap.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(stream);
        Console.WriteLine($"UPDATE RENDER OK {fullPath} {width}x{height} dark={dark}");
        return 0;
    }
}
