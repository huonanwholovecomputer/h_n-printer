using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Hn.Desktop.Settings;
using Hn.Desktop.Themes;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 设置窗「已修改」标记（对齐 Python 设置窗 _refresh_nav_texts）：某分类页当前值与已保存值不同时，
/// 侧栏标题后点亮「●」；切到别的页仍保留；改回原值或确认/应用落盘后自动熄灭。
/// </summary>
public sealed class SettingsDirtyMarkerTests
{
    private static readonly string[] Titles =
    {
        "常规", "云端连接", "默认任务参数", "打印缩放", "空白页率拆单", "大作业保护", "打印速度", "打印机双面能力",
    };

    private static void PumpIdle() =>
        Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);

    private static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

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

    private static void EnsureWpfResources(Application app)
    {
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        ThemeManager.ApplyDark(app, false);
    }

    [Fact]
    public void Nav_titles_light_dot_for_unsaved_pages_and_clear_on_revert_reset_or_apply()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-settings-dirty-marker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        RunSta(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                EnsureWpfResources(app);
                var configPath = Path.Combine(dir, "print_config.json");
                File.WriteAllText(configPath, "{}", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(dir, "printer_profiles.json"),
                    "{\"version\":1,\"profiles\":{\"TEST-Queue\":{\"manual_duplex\":true,\"auto_duplex\":true,\"capability_source\":\"manual\",\"first\":\"odd\",\"speed_manual_a\":12,\"speed_manual_b\":4,\"gate_ratio\":0.5,\"flip_ready_sec\":3,\"stack_capacity\":100,\"stack_warn_after_sec\":300,\"landscape_fill\":false,\"next_order_gate\":false,\"note\":\"TEST-NOTE\"}}}",
                    new UTF8Encoding(false));
                var window = new SettingsWindow(configPath);
                try
                {
                    var labels = new[] { window.Nav0Text, window.Nav1Text, window.Nav2Text, window.Nav3Text, window.Nav4Text, window.Nav5Text, window.Nav6Text, window.Nav7Text };
                    for (var i = 0; i < Titles.Length; i++)
                    {
                        Assert.Equal(Titles[i], labels[i].Text);
                        Assert.False(window.IsPageDirty(i), "初始不应有已修改标记：" + Titles[i]);
                    }

                    // 云端连接：改地址 → 点亮；改回原值 → 熄灭。
                    window.CloudApiUrlBox.Text = "http://127.0.0.1:1";
                    PumpIdle();
                    Assert.Equal("云端连接  ●", labels[1].Text);
                    Assert.True(window.IsPageDirty(1));
                    window.CloudApiUrlBox.Text = "";
                    PumpIdle();
                    Assert.Equal("云端连接", labels[1].Text);
                    Assert.False(window.IsPageDirty(1));

                    // 打印缩放：改为自定义缩放 → 点亮；切到别的页仍保持；改回适应页面 → 熄灭；再改并「应用」落盘后熄灭。
                    window.ScaleModeBox.SelectedValue = "percent";
                    PumpIdle();
                    Assert.Equal("打印缩放  ●", labels[3].Text);
                    window.ShowPageForRender(0);
                    PumpIdle();
                    Assert.Equal("打印缩放  ●", labels[3].Text);
                    window.ShowPageForRender(3);
                    PumpIdle();
                    window.ScaleModeBox.SelectedValue = "fit";
                    PumpIdle();
                    Assert.Equal("打印缩放", labels[3].Text);
                    window.ScaleModeBox.SelectedValue = "actual";
                    PumpIdle();
                    Assert.Equal("打印缩放  ●", labels[3].Text);
                    Click(window.ApplyButton);
                    PumpIdle();
                    Assert.Equal("打印缩放", labels[3].Text);
                    Assert.False(window.IsPageDirty(3));

                    // 常规：未勾选开机自启时静默启动禁用；勾选开机自启 → 点亮；再勾选/取消静默（开机自启仍改动）保持点亮；
                    // 取消开机自启回到已保存状态 → 熄灭。
                    Assert.False(window.SilentStartCheckBox.IsEnabled);
                    window.StartupCheckBox.IsChecked = true;
                    PumpIdle();
                    Assert.Equal("常规  ●", labels[0].Text);
                    Assert.True(window.SilentStartCheckBox.IsEnabled);
                    window.SilentStartCheckBox.IsChecked = true;
                    PumpIdle();
                    Assert.Equal("常规  ●", labels[0].Text);
                    window.SilentStartCheckBox.IsChecked = false;
                    PumpIdle();
                    Assert.Equal("常规  ●", labels[0].Text);
                    window.StartupCheckBox.IsChecked = false;
                    PumpIdle();
                    Assert.Equal("常规", labels[0].Text);

                    // 默认任务参数：改双面为单面 → 点亮；点「恢复本页默认」回到已保存的默认值 → 熄灭。
                    window.ShowPageForRender(2);
                    PumpIdle();
                    var embedded = window.DefaultTaskForTest;
                    Assert.NotNull(embedded);
                    embedded!.DuplexBox.SelectedIndex = 1;
                    PumpIdle();
                    Assert.Equal("默认任务参数  ●", labels[2].Text);
                    window.ConfirmResetHandler = _ => true;
                    Click(window.ResetPageButton);
                    PumpIdle();
                    Assert.Equal("默认任务参数", labels[2].Text);
                    Assert.False(window.IsPageDirty(2));

                    // 空白页率拆单 / 大作业保护：改动点亮，改回原值熄灭。
                    window.ShowPageForRender(4);
                    PumpIdle();
                    window.BlankManualBox.Text = "0.5";
                    PumpIdle();
                    Assert.Equal("空白页率拆单  ●", labels[4].Text);
                    window.BlankManualBox.Text = "0.4";
                    PumpIdle();
                    Assert.Equal("空白页率拆单", labels[4].Text);
                    window.ShowPageForRender(5);
                    PumpIdle();
                    window.HealthGateBox.IsChecked = false;
                    PumpIdle();
                    Assert.Equal("大作业保护  ●", labels[5].Text);
                    window.HealthGateBox.IsChecked = true;
                    PumpIdle();
                    Assert.Equal("大作业保护", labels[5].Text);

                    // 打印速度 / 打印机双面能力：共用档案但按页区分字段，速度页改速度只点亮「打印速度」。
                    window.ShowPageForRender(6);
                    PumpIdle();
                    var profiles = window.ProfilesForTest;
                    Assert.NotNull(profiles);
                    Assert.Equal("TEST-Queue", profiles!.CurrentQueue);
                    profiles.SpeedManualABox.Text = "20";
                    PumpIdle();
                    Assert.Equal("打印速度  ●", labels[6].Text);
                    Assert.Equal("打印机双面能力", labels[7].Text);
                    profiles.SpeedManualABox.Text = "12";
                    PumpIdle();
                    Assert.Equal("打印速度", labels[6].Text);
                    Assert.Equal("打印机双面能力", labels[7].Text);

                    // 改双面能力字段只点亮「打印机双面能力」，改回原值熄灭。
                    profiles.ManualDuplexBox.IsChecked = false;
                    PumpIdle();
                    Assert.Equal("打印速度", labels[6].Text);
                    Assert.Equal("打印机双面能力  ●", labels[7].Text);
                    profiles.ManualDuplexBox.IsChecked = true;
                    PumpIdle();
                    Assert.Equal("打印机双面能力", labels[7].Text);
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
}
