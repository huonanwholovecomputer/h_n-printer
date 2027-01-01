using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Desktop.Themes;
using Xunit;
using ShapePath = System.Windows.Shapes.Path;

namespace Hn.Desktop.Tests;

/// <summary>
/// 界面细节回归：自定义内容按钮禁用时文字也要变灰；日志等宽字体显式声明中文回退字体，
/// 避免 WPF 把个别中文（如「关」）回退到另一套字形。
/// </summary>
public sealed class LogFontAndButtonDisabledStyleTests
{
    private static void PumpIdle() =>
        Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);

    private static void RunSta(Action action, int timeoutSeconds = 60)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(timeoutSeconds)), "STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static Application EnsureWpfResources()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        ThemeManager.ApplyDark(app, false);
        return app;
    }

    [Fact]
    public void Disabled_button_with_custom_stackpanel_content_greys_text_and_icon()
    {
        RunSta(() =>
        {
            var app = EnsureWpfResources();
            var text = new TextBlock { Text = "清理空页", VerticalAlignment = VerticalAlignment.Center };
            var icon = new ShapePath
            {
                Data = Geometry.Parse("M 2,2 L 12,12"),
                Style = (Style)app.FindResource("ButtonIconGlyphStyle"),
            };
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(icon);
            panel.Children.Add(text);
            var button = new Button { Content = panel, Padding = new Thickness(12, 5, 12, 5) };
            var window = new Window
            {
                Width = 200,
                Height = 90,
                Content = button,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
            };
            try
            {
                window.Show();
                PumpIdle();
                var enabledText = ((SolidColorBrush)text.Foreground).Color;
                button.IsEnabled = false;
                PumpIdle();
                var disabled = ((SolidColorBrush)app.FindResource("DisabledForegroundBrush")).Color;
                Assert.NotEqual(disabled, enabledText);
                Assert.Equal(disabled, ((SolidColorBrush)button.Foreground).Color);
                Assert.Equal(disabled, ((SolidColorBrush)text.Foreground).Color);
                Assert.Equal(disabled, ((SolidColorBrush)icon.Stroke).Color);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Mono_font_token_declares_explicit_cjk_fallback()
    {
        RunSta(() =>
        {
            var app = EnsureWpfResources();
            var family = Assert.IsType<FontFamily>(app.FindResource("MonoFontFamily"));
            Assert.Contains("Consolas", family.Source, StringComparison.Ordinal);
            Assert.Contains("Microsoft YaHei UI", family.Source, StringComparison.Ordinal);
        });
    }
}
