using System.Windows;
using System.Windows.Media.Imaging;

namespace Hn.Station.Console;

public partial class App : Application
{
    private const string IconPackUri = "pack://application:,,,/Hn.Station.Console;component/Assets/HN_printer.ico";
    private static BitmapFrame? _appIcon;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        HookWindowIcons();
        TitleBarTheme.HookAllWindows();
        SmoothScroll.InstallGlobal();

        var args = e.Args ?? Array.Empty<string>();
        if (args.Any(a => a.Equals("--render", StringComparison.OrdinalIgnoreCase)
                          || a.StartsWith("--render=", StringComparison.OrdinalIgnoreCase)
                          || a.Equals("--render-settings", StringComparison.OrdinalIgnoreCase)
                          || a.StartsWith("--render-settings=", StringComparison.OrdinalIgnoreCase)
                          || a.Equals("--render-logs", StringComparison.OrdinalIgnoreCase)
                          || a.StartsWith("--render-logs=", StringComparison.OrdinalIgnoreCase)))
        {
            var code = ConsoleRenderCommand.Run(args, this);
            Shutdown(code);
            return;
        }

        var configPath = ArgumentValue(args, "--config") ?? StationConfig.DefaultConfigPath();
        bool? themeOverride = ArgumentValue(args, "--theme")?.Trim().ToLowerInvariant() switch
        {
            "dark" => true,
            "light" => false,
            _ => null,
        };
        var refreshMs = int.TryParse(ArgumentValue(args, "--refresh-ms"), out var parsedRefresh)
            ? Math.Max(500, parsedRefresh)
            : 2000;
        var startFullscreen = args.Any(a => a.Equals("--fullscreen", StringComparison.OrdinalIgnoreCase));
        var dark = themeOverride ?? ConsoleThemePreferences.LoadDark(configPath);
        ThemeService.ApplyDark(this, dark);

        var window = new MainWindow(
            configPath,
            themeOverride,
            refreshMs,
            startFullscreen,
            shutdownAppOnClose: true);
        MainWindow = window;
        window.Show();
    }

    private static void HookWindowIcons()
    {
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window && window.Icon is null)
                {
                    ConsoleWindowIcon.Apply(window);
                }
            }));
    }

    internal static string? ArgumentValue(IReadOnlyList<string> args, string name)
    {
        for (var i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }
        var prefix = name + "=";
        foreach (var arg in args)
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return arg[prefix.Length..];
        }
        return null;
    }

    internal static BitmapFrame? LoadAppIcon()
    {
        try
        {
            _appIcon ??= BitmapFrame.Create(new Uri(IconPackUri, UriKind.Absolute));
            return _appIcon;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

internal static class ConsoleWindowIcon
{
    public static void Apply(Window window)
    {
        var icon = App.LoadAppIcon();
        if (icon is not null) window.Icon = icon;
    }
}
