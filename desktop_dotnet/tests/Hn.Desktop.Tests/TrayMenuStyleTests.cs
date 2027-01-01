using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Hn.Desktop.Preferences;
using Hn.Desktop.Themes;
using Xunit;
using Drawing = System.Drawing;

namespace Hn.Desktop.Tests;

/// <summary>托盘右键菜单样式：改用自绘主题渲染器，文案/字体/深浅色配色与主界面菜单 token 对齐。</summary>
public sealed class TrayMenuStyleTests
{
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

    [Fact]
    public void Tray_context_menu_uses_themed_renderer_font_and_expected_items()
    {
        RunSta(() =>
        {
            var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            if (app.Resources.MergedDictionaries.Count == 0)
            {
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
                app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
            }
            ThemeManager.ApplyDark(app, false);

            using var tray = new TrayIconService(
                onShow: () => { },
                onExit: () => { },
                onSettings: () => { },
                onSettlement: () => { },
                onWatchToggle: _ => { },
                isWatchEnabled: () => true,
                onPauseAction: _ => { },
                isOrderPaused: () => false);
            var menu = tray.MenuForTest;
            Assert.IsType<TrayMenuRenderer>(menu.Renderer);
            Assert.Equal("Microsoft YaHei UI", menu.Font.Name);
            Assert.True(menu.ShowImageMargin);
            Assert.Equal(new[] { "显示应用", "设置", "暂停接单（仅作转换）", "本地监视", "收支清算", "", "退出" },
                menu.Items.Cast<System.Windows.Forms.ToolStripItem>().Select(i => i.Text).ToArray());
            var pause = Assert.IsType<System.Windows.Forms.ToolStripMenuItem>(menu.Items[2]);
            Assert.IsType<TrayMenuRenderer>(pause.DropDown.Renderer);
            Assert.Equal(new[] { "暂停至手动恢复", "暂停 30 分钟", "暂停 1 小时", "", "恢复接单", "定时时间段设置…" },
                pause.DropDownItems.Cast<System.Windows.Forms.ToolStripItem>().Select(i => i.Text).ToArray());
            var light = TrayMenuPalette.ForTheme(false);
            var dark = TrayMenuPalette.ForTheme(true);
            Assert.Equal(Drawing.Color.FromArgb(255, 255, 255, 255), light.Background);
            Assert.Equal(Drawing.Color.FromArgb(255, 0xEF, 0xF6, 0xFF), light.HoverBackground);
            Assert.Equal(Drawing.Color.FromArgb(255, 0x25, 0x63, 0xEB), light.Accent);
            Assert.Equal(Drawing.Color.FromArgb(255, 0x1F, 0x1F, 0x1F), dark.Background);
            Assert.Equal(Drawing.Color.FromArgb(255, 0x00, 0x78, 0xD4), dark.HoverBackground);
            Assert.Equal(Drawing.Color.FromArgb(255, 0x4F, 0xC1, 0xFF), dark.Accent);
        });
    }
}
