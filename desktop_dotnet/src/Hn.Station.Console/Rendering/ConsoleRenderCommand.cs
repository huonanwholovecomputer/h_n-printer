using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Hn.Station.Console;

/// <summary>
/// 无头真渲染入口（--render / --render-settings / --render-logs）。窗口移到屏幕外真实 Show，
/// 等布局与模板跑完后用 RenderTargetBitmap 输出窗口内容 PNG（不含原生标题栏）。
/// </summary>
public static class ConsoleRenderCommand
{
    public static int Run(string[] args, Application app)
    {
        try
        {
            var dark = args.Any(a => a.Equals("--dark", StringComparison.OrdinalIgnoreCase));
            if (TryValue(args, "--render", out var mainTarget) && !string.IsNullOrWhiteSpace(mainTarget))
            {
                var scenario = TryValue(args, "--scenario", out var s) ? s : "normal";
                var width = 1180;
                var height = 740;
                if (TryValue(args, "--size", out var size) && size.Split('x', 'X') is { Length: 2 } parts
                    && int.TryParse(parts[0], out var parsedWidth) && int.TryParse(parts[1], out var parsedHeight))
                {
                    width = Math.Max(960, parsedWidth);
                    height = Math.Max(640, parsedHeight);
                }
                ConsoleRenderer.RenderMain(mainTarget, dark, scenario, width, height);
                return 0;
            }
            if (TryValue(args, "--render-settings", out var settingsTarget) && !string.IsNullOrWhiteSpace(settingsTarget))
            {
                ConsoleRenderer.RenderSettings(settingsTarget, dark);
                return 0;
            }
            if (TryValue(args, "--render-logs", out var logsTarget) && !string.IsNullOrWhiteSpace(logsTarget))
            {
                ConsoleRenderer.RenderLogs(logsTarget, dark);
                return 0;
            }
            return 2;
        }
        catch (Exception ex)
        {
            TryWriteError(args, ex);
            return 1;
        }
    }

    internal static bool HasFlag(string[] args, string name)
        => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    internal static bool TryValue(string[] args, string name, out string value)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                value = i + 1 < args.Length ? args[i + 1] : "";
                return true;
            }
            var prefix = name + "=";
            if (args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = args[i][prefix.Length..];
                return true;
            }
        }
        value = "";
        return false;
    }

    private static void TryWriteError(string[] args, Exception ex)
    {
        try
        {
            var target = "";
            foreach (var name in new[] { "--render", "--render-settings", "--render-logs" })
            {
                if (TryValue(args, name, out var value) && !string.IsNullOrWhiteSpace(value))
                {
                    target = value;
                    break;
                }
            }
            if (target.Length > 0)
            {
                var full = Path.GetFullPath(target);
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(full + ".error.txt", ex.ToString());
            }
        }
        catch (Exception)
        {
        }
    }
}

public static class ConsoleRenderer
{
    public static string RenderMain(string pngPath, bool dark, string scenario = "normal", int width = 1180, int height = 740)
    {
        var app = RequireApplication();
        ThemeService.ApplyDark(app, dark);
        var controller = ConsoleScenarios.Create(scenario);
        var viewModel = new StationConsoleViewModel(controller, controller.ConfigPath, dark, 0,
            value => ThemeService.ApplyDark(app, value));
        viewModel.RefreshAsync().GetAwaiter().GetResult();
        viewModel.SelectFirstQueueRow();
        var window = new MainWindow(viewModel, autoStartPolling: false)
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Width = width,
            Height = height,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        try
        {
            CaptureWindow(window, pngPath, width, height);
            return pngPath;
        }
        finally
        {
            window.Close();
        }
    }

    public static string RenderSettings(string pngPath, bool dark)
    {
        var app = RequireApplication();
        ThemeService.ApplyDark(app, dark);
        var controller = ConsoleScenarios.Create("awaiting_flip");
        var viewModel = new StationSettingsViewModel(controller, controller.CloudState);
        var dialog = new StationSettingsDialog(viewModel)
        {
            WindowStyle = WindowStyle.None,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        try
        {
            CaptureWindow(dialog, pngPath, null, null);
            return pngPath;
        }
        finally
        {
            dialog.Close();
        }
    }

    public static string RenderLogs(string pngPath, bool dark)
    {
        var app = RequireApplication();
        ThemeService.ApplyDark(app, dark);
        var controller = ConsoleScenarios.Create("awaiting_flip");
        var viewModel = new StationLogViewModel(controller);
        var dialog = new StationLogDialog(viewModel)
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            Width = 920,
            Height = 520,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        try
        {
            CaptureWindow(dialog, pngPath, null, null, () =>
            {
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (viewModel.IsBusy && DateTime.UtcNow < deadline)
                {
                    Pump();
                    Thread.Sleep(20);
                }
                Pump();
                dialog.ScrollLogToEnd();
            });
            return pngPath;
        }
        finally
        {
            dialog.Close();
        }
    }

    private static Application RequireApplication()
        => Application.Current ?? throw new InvalidOperationException("渲染需要 WPF Application 资源已加载");

    private static void CaptureWindow(Window window, string pngPath, int? width, int? height, Action? afterShow = null)
    {
        var full = Path.GetFullPath(pngPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        window.Show();
        Pump();
        Thread.Sleep(100);
        Pump();
        window.UpdateLayout();
        afterShow?.Invoke();
        Pump();
        window.UpdateLayout();

        var pixelWidth = width ?? (int)Math.Round(window.ActualWidth);
        var pixelHeight = height ?? (int)Math.Round(window.ActualHeight);
        if (pixelWidth <= 0 || pixelHeight <= 0)
        {
            throw new InvalidOperationException($"渲染窗口尺寸非法：{pixelWidth}x{pixelHeight}");
        }
        var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var dc = background.RenderOpen())
        {
            dc.DrawRectangle(window.Background ?? Brushes.Transparent, null, new Rect(0, 0, pixelWidth, pixelHeight));
        }
        bitmap.Render(background);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            encoder.Save(stream);
        }
        try
        {
            var errorFile = full + ".error.txt";
            if (File.Exists(errorFile)) File.Delete(errorFile);
        }
        catch (IOException)
        {
        }
        System.Console.WriteLine($"RENDER SAVED {full} ({pixelWidth}x{pixelHeight})");
    }

    private static void Pump()
    {
        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        dispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);
        dispatcher.Invoke(new Action(() => { }), DispatcherPriority.Render);
    }
}
