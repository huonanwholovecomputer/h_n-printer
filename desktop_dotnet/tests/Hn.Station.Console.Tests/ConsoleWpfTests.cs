using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Hn.Station;

namespace Hn.Station.Console.Tests;

public class ConsoleWpfTests
{
    [Fact]
    public void Theme_resources_match_contract_and_switch_live()
    {
        WpfTest.RunSta(() =>
        {
            var app = WpfTest.EnsureResources();
            try
            {
                ThemeService.ApplyDark(app, false);
                Assert.False(ThemeService.IsDark);
                Assert.Equal("浅色", ThemeService.DisplayName);
                Assert.Equal(Color.FromRgb(0xF5, 0xF6, 0xF8), WpfTest.BrushColor(app, "WindowBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0xFF, 0xFF, 0xFF), WpfTest.BrushColor(app, "PanelBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0xFF, 0xFF, 0xFF), WpfTest.BrushColor(app, "TableBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0xFF, 0xFF, 0xFF), WpfTest.BrushColor(app, "InputBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0x18, 0x18, 0x1B), WpfTest.BrushColor(app, "ForegroundBrush"));
                Assert.Equal(Color.FromRgb(0x6B, 0x72, 0x80), WpfTest.BrushColor(app, "SubtleForegroundBrush"));
                Assert.Equal(Color.FromRgb(0xE5, 0xE7, 0xEB), WpfTest.BrushColor(app, "BorderBrush"));
                Assert.Equal(Color.FromRgb(0x25, 0x63, 0xEB), WpfTest.BrushColor(app, "AccentBrush"));
                Assert.Equal(Color.FromRgb(0x15, 0x80, 0x3D), WpfTest.BrushColor(app, "SuccessBrush"));
                Assert.Equal(Color.FromRgb(0xB4, 0x53, 0x09), WpfTest.BrushColor(app, "WarningBrush"));
                Assert.Equal(Color.FromRgb(0xDC, 0x26, 0x26), WpfTest.BrushColor(app, "DangerBrush"));
                Assert.Equal(Color.FromRgb(0x16, 0xA3, 0x4A), WpfTest.BrushColor(app, "SemanticGreenBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0xD9, 0x77, 0x06), WpfTest.BrushColor(app, "SemanticAmberBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0xDC, 0x26, 0x26), WpfTest.BrushColor(app, "SemanticRedBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0x25, 0x63, 0xEB), WpfTest.BrushColor(app, "SemanticBlueBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0xFF, 0xFF, 0xFF), WpfTest.BrushColor(app, "SemanticNeutralBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0x15, 0x80, 0x3D), WpfTest.BrushColor(app, "HeroOkBrush"));
                Assert.Equal(Color.FromRgb(0x16, 0xA3, 0x4A), WpfTest.BrushColor(app, "HeroBarOkBrush"));
                Assert.Equal(Color.FromRgb(0xD9, 0x77, 0x06), WpfTest.BrushColor(app, "HeroBarWarnBrush"));
                Assert.Equal(Color.FromRgb(0xDC, 0x26, 0x26), WpfTest.BrushColor(app, "HeroBarErrorBrush"));

                Assert.True(ThemeService.ApplyDark(app, true));
                Assert.True(ThemeService.IsDark);
                Assert.Equal("深色", ThemeService.DisplayName);
                Assert.Equal(Color.FromRgb(0x1F, 0x1F, 0x1F), WpfTest.BrushColor(app, "WindowBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0x26, 0x26, 0x26), WpfTest.BrushColor(app, "PanelBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0x18, 0x18, 0x18), WpfTest.BrushColor(app, "TableBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0x18, 0x18, 0x18), WpfTest.BrushColor(app, "InputBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0xE6, 0xE6, 0xE6), WpfTest.BrushColor(app, "ForegroundBrush"));
                Assert.Equal(Color.FromRgb(0x9A, 0x9A, 0x9A), WpfTest.BrushColor(app, "SubtleForegroundBrush"));
                Assert.Equal(Color.FromRgb(0x32, 0x32, 0x32), WpfTest.BrushColor(app, "BorderBrush"));
                Assert.Equal(Color.FromRgb(0x00, 0x78, 0xD4), WpfTest.BrushColor(app, "AccentBrush"));
                Assert.Equal(Color.FromRgb(0x23, 0xD1, 0x8B), WpfTest.BrushColor(app, "SuccessBrush"));
                Assert.Equal(Color.FromRgb(0xF5, 0xC7, 0x6A), WpfTest.BrushColor(app, "WarningBrush"));
                Assert.Equal(Color.FromRgb(0xF4, 0x87, 0x71), WpfTest.BrushColor(app, "DangerBrush"));
                Assert.Equal(Color.FromRgb(0x1F, 0x7A, 0x53), WpfTest.BrushColor(app, "SemanticGreenBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0x9A, 0x67, 0x00), WpfTest.BrushColor(app, "SemanticAmberBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0xB9, 0x1C, 0x1C), WpfTest.BrushColor(app, "SemanticRedBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0x00, 0x78, 0xD4), WpfTest.BrushColor(app, "SemanticBlueBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0x2B, 0x2B, 0x2B), WpfTest.BrushColor(app, "SemanticNeutralBackgroundBrush"));
                Assert.Equal(Color.FromRgb(0x23, 0xD1, 0x8B), WpfTest.BrushColor(app, "HeroOkBrush"));
                Assert.Equal(Color.FromRgb(0x4F, 0xC1, 0xFF), WpfTest.BrushColor(app, "HeroInfoBrush"));
                Assert.Equal(Color.FromRgb(0xF5, 0xC7, 0x6A), WpfTest.BrushColor(app, "HeroWarnBrush"));
                Assert.Equal(Color.FromRgb(0xF4, 0x87, 0x71), WpfTest.BrushColor(app, "HeroErrorBrush"));
                Assert.Equal(Color.FromRgb(0x23, 0xD1, 0x8B), WpfTest.BrushColor(app, "HeroBarOkBrush"));
                Assert.Equal(Color.FromRgb(0x00, 0x78, 0xD4), WpfTest.BrushColor(app, "HeroBarInfoBrush"));
                Assert.Equal(Color.FromRgb(0xF5, 0xC7, 0x6A), WpfTest.BrushColor(app, "HeroBarWarnBrush"));
                Assert.Equal(Color.FromRgb(0xF4, 0x87, 0x71), WpfTest.BrushColor(app, "HeroBarErrorBrush"));

                // 重复应用同一主题不叠加覆盖字典；切回浅色移除。
                ThemeService.ApplyDark(app, true);
                var darkCount = app.Resources.MergedDictionaries.Count(d =>
                    d.Source is not null && d.Source.OriginalString.Contains("Tokens.Dark.xaml", StringComparison.OrdinalIgnoreCase));
                Assert.Equal(1, darkCount);
                ThemeService.ApplyDark(app, false);
                darkCount = app.Resources.MergedDictionaries.Count(d =>
                    d.Source is not null && d.Source.OriginalString.Contains("Tokens.Dark.xaml", StringComparison.OrdinalIgnoreCase));
                Assert.Equal(0, darkCount);
                Assert.Equal(Color.FromRgb(0xF5, 0xF6, 0xF8), WpfTest.BrushColor(app, "WindowBackgroundBrush"));

                // 矢量图标几何均已注册（M1 共享 + 控制台补充）。
                foreach (var key in new[]
                         {
                             "IconRefresh", "IconSliders", "IconCloud", "IconGauge", "IconPrinter", "IconPlay",
                             "IconTask", "IconCopy", "IconCheck", "IconUndo", "IconCloudUpload", "IconClear",
                             "IconSun", "IconMoon", "IconPause", "IconStop", "IconPower", "IconBroom", "IconScroll",
                             "IconSkipForward",
                         })
                {
                    Assert.IsAssignableFrom<Geometry>(app.FindResource(key));
                }
            }
            finally
            {
                ThemeService.ApplyDark(app, false);
            }
        });
    }

    [Fact]
    public void Source_uses_vector_icons_and_contains_no_emoji_from_python_ui()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "desktop_dotnet", "src", "Hn.Station.Console")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        var projectDir = Path.Combine(root!.FullName, "desktop_dotnet", "src", "Hn.Station.Console");
        var forbidden = new[] { "☀", "🖐", "🧹", "⚙", "📜", "↻", "▶", "🌙", "🟢", "⏹", "⏸" };
        var files = Directory.EnumerateFiles(projectDir, "*.*", SearchOption.AllDirectories)
            .Where(path => (path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                           && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var symbol in forbidden)
            {
                Assert.False(text.Contains(symbol, StringComparison.Ordinal), $"{file} 仍包含 emoji {symbol}");
            }
        }

        var mainXaml = File.ReadAllText(Path.Combine(projectDir, "MainWindow.xaml"));
        foreach (var key in new[]
                 {
                     "IconPrinter", "IconSun", "IconMoon", "IconBroom", "IconCheck", "IconSkipForward",
                     "IconPower", "IconStop", "IconPause", "IconPlay", "IconSliders", "IconScroll",
                     "IconRefresh", "IconCloudUpload", "IconCloud", "IconGauge",
                 })
        {
            Assert.Contains($"StaticResource {key}", mainXaml);
        }
        Assert.DoesNotContain("Segoe UI Emoji", mainXaml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Segoe UI Emoji", File.ReadAllText(Path.Combine(projectDir, "Themes", "ConsoleStyles.xaml")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Wheel_guard_blocks_combo_value_change_and_smooth_scroll_is_wired()
    {
        WpfTest.RunSta(() =>
        {
            WpfTest.EnsureResources();
            var window = new Window
            {
                Width = 360,
                Height = 260,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
                Background = Brushes.Transparent,
            };
            var panel = new StackPanel();
            var combo = new ComboBox
            {
                ItemsSource = new[] { "选项一", "选项二", "选项三" },
                SelectedIndex = 1,
                Height = 32,
                Margin = new Thickness(10),
            };
            var scroller = new ScrollViewer
            {
                Height = 100,
                VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
                Content = new Border { Height = 600 },
            };
            panel.Children.Add(combo);
            panel.Children.Add(scroller);
            window.Content = panel;
            SmoothScroll.Attach(window);
            window.Show();
            window.UpdateLayout();

            Assert.True(SmoothScroll.IsInsideClosedCombo(combo));
            Assert.False(SmoothScroll.IsInsideClosedCombo(panel));
            Assert.True(scroller.ScrollableHeight > 0);

            // 在未展开的 ComboBox 上滚轮：事件被接管，选中值保持不变。
            var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
            {
                RoutedEvent = Mouse.PreviewMouseWheelEvent,
                Source = combo,
            };
            combo.RaiseEvent(wheel);
            Assert.True(wheel.Handled);
            Assert.Equal(1, combo.SelectedIndex);

            // 在滚动区域滚轮：启动平滑滚动动画并最终下移。
            var scrollWheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
            {
                RoutedEvent = Mouse.PreviewMouseWheelEvent,
                Source = scroller,
            };
            scroller.RaiseEvent(scrollWheel);
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (scroller.VerticalOffset <= 0.1 && DateTime.UtcNow < deadline)
            {
                window.Dispatcher.Invoke(new Action(() => { }), System.Windows.Threading.DispatcherPriority.Background);
                Thread.Sleep(20);
            }
            Assert.True(scrollWheel.Handled);
            Assert.True(scroller.VerticalOffset > 0.1, $"期望平滑滚动生效，实际偏移 {scroller.VerticalOffset}");
            window.Close();
        });
    }

    [Fact]
    public void Main_window_dimensions_controls_and_fullscreen_contract()
    {
        WpfTest.RunSta(() =>
        {
            var app = WpfTest.EnsureResources();
            var preview = ConsoleScenarios.Create("awaiting_flip");
            var controller = new FakeConsoleController
            {
                Config = preview.Config,
                Snapshot = preview.Snapshot,
                CloudState = preview.CloudState,
                PrinterStatus = preview.PrinterStatus,
            };
            var vm = new StationConsoleViewModel(controller, controller.ConfigPath, darkOverride: false, refreshMs: 0,
                applyTheme: dark => ThemeService.ApplyDark(app, dark));
            WpfTest.Wait(vm.RefreshAsync());
            vm.SelectFirstQueueRow();
            var window = new MainWindow(vm, autoStartPolling: false);
            try
            {
                Assert.Equal("HN 常驻打印站点 · 控制台", window.Title);
                Assert.Equal(1180, window.Width);
                Assert.Equal(740, window.Height);
                Assert.Equal(960, window.MinWidth);
                Assert.Equal(640, window.MinHeight);
                Assert.NotNull(window.Icon);
                Assert.NotNull(window.FindName("StartPrintButton"));
                Assert.NotNull(window.FindName("QueueGrid"));
                Assert.NotNull(window.FindName("BatchGrid"));
                Assert.NotNull(window.FindName("ThemeButton"));
                Assert.NotNull(window.FindName("ClearFaultButton"));
                Assert.NotNull(window.FindName("FlipConfirmButton"));
                Assert.NotNull(window.FindName("FlipSkipButton"));
                Assert.NotNull(window.FindName("FeedbackText"));
                Assert.False(window.ShutdownApplicationOnClose);

                window.EnterFullscreen();
                Assert.True(window.IsFullscreen);
                Assert.Equal(WindowStyle.None, window.WindowStyle);
                Assert.Equal(ResizeMode.NoResize, window.ResizeMode);
                Assert.Equal(WindowState.Maximized, window.WindowState);
                window.ExitFullscreen();
                Assert.False(window.IsFullscreen);
                Assert.Equal(WindowStyle.SingleBorderWindow, window.WindowStyle);
                Assert.Equal(ResizeMode.CanResize, window.ResizeMode);
                Assert.Equal(WindowState.Normal, window.WindowState);
                window.ToggleFullscreen();
                Assert.True(window.IsFullscreen);
                window.ToggleFullscreen();
                Assert.False(window.IsFullscreen);
            }
            finally
            {
                window.Close();
            }
            Assert.True(vm.IsClosed);
        });
    }

    [Fact]
    public void Offscreen_render_smoke_outputs_six_expected_sizes_and_theme_pixels()
    {
        WpfTest.RunSta(() =>
        {
            var app = WpfTest.EnsureResources();
            using var workspace = new TempWorkspace();
            var dir = Path.Combine(workspace.Root, "render");
            Directory.CreateDirectory(dir);
            try
            {
                var light = ConsoleRenderer.RenderMain(Path.Combine(dir, "console_light.png"), false, "awaiting_flip");
                Assert.Equal((1180, 740), WpfTest.PngSize(light));
                Assert.Equal(Color.FromRgb(0xF5, 0xF6, 0xF8), WpfTest.Pixel(light, 4, 4));
                Assert.Equal(Color.FromRgb(0xD9, 0x77, 0x06), WpfTest.Pixel(light, 27, 100));
                Assert.True(new FileInfo(light).Length > 20_000);

                var dark = ConsoleRenderer.RenderMain(Path.Combine(dir, "console_dark.png"), true, "awaiting_flip");
                Assert.Equal((1180, 740), WpfTest.PngSize(dark));
                Assert.Equal(Color.FromRgb(0x1F, 0x1F, 0x1F), WpfTest.Pixel(dark, 4, 4));
                Assert.Equal(Color.FromRgb(0xF5, 0xC7, 0x6A), WpfTest.Pixel(dark, 27, 100));
                Assert.True(new FileInfo(dark).Length > 20_000);

                var fault = ConsoleRenderer.RenderMain(Path.Combine(dir, "console_fault_dark.png"), true, "fault");
                Assert.Equal((1180, 740), WpfTest.PngSize(fault));
                Assert.Equal(Color.FromRgb(0x1F, 0x1F, 0x1F), WpfTest.Pixel(fault, 4, 4));
                Assert.Equal(Color.FromRgb(0xF4, 0x87, 0x71), WpfTest.Pixel(fault, 27, 100));
                Assert.True(new FileInfo(fault).Length > 20_000);

                var settingsLight = ConsoleRenderer.RenderSettings(Path.Combine(dir, "settings_light.png"), false);
                var settingsLightSize = WpfTest.PngSize(settingsLight);
                Assert.Equal(760, settingsLightSize.Width);
                Assert.InRange(settingsLightSize.Height, 500, 900);
                Assert.Equal(Color.FromRgb(0xF5, 0xF6, 0xF8), WpfTest.Pixel(settingsLight, 5, 5));

                var settingsDark = ConsoleRenderer.RenderSettings(Path.Combine(dir, "settings_dark.png"), true);
                Assert.Equal(settingsLightSize, WpfTest.PngSize(settingsDark));
                Assert.Equal(Color.FromRgb(0x1F, 0x1F, 0x1F), WpfTest.Pixel(settingsDark, 5, 5));

                var logs = ConsoleRenderer.RenderLogs(Path.Combine(dir, "logs_dark.png"), true);
                Assert.Equal((920, 520), WpfTest.PngSize(logs));
                Assert.Equal(Color.FromRgb(0x1F, 0x1F, 0x1F), WpfTest.Pixel(logs, 5, 5));
                Assert.True(new FileInfo(logs).Length > 20_000);

                foreach (var path in new[] { light, dark, fault, settingsLight, settingsDark, logs })
                {
                    Assert.False(File.Exists(path + ".error.txt"));
                }
            }
            finally
            {
                ThemeService.ApplyDark(app, false);
            }
        });
    }
}
