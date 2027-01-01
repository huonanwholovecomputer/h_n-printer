using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Hn.Desktop.Settings;
using Hn.Desktop.Themes;
using Hn.Persistence;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 设置窗「常规」静默启动联动/默认值、底栏逐字段累计已修改项、以及取消/Esc/X 关闭前未保存确认。
/// </summary>
public sealed class SettingsCloseAndDirtyCountTests
{
    private static void PumpIdle() =>
        Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);

    private static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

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

    private static string MakeDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void Startup_defaults_false_and_silent_checkbox_is_disabled_until_startup_is_enabled()
    {
        var dir = MakeDir("hn-startup-page-");
        var configPath = Path.Combine(dir, "print_config.json");
        File.WriteAllText(configPath, "{}", new UTF8Encoding(false));
        try
        {
            RunSta(() =>
            {
                EnsureWpfResources();
                var window = new SettingsWindow(configPath);
                try
                {
                    // 默认两框都 False；未勾选开机自启时静默启动禁用。
                    Assert.True(window.StartupCheckBox.IsChecked != true);
                    Assert.True(window.SilentStartCheckBox.IsChecked != true);
                    Assert.False(window.SilentStartCheckBox.IsEnabled);

                    window.StartupCheckBox.IsChecked = true;
                    PumpIdle();
                    Assert.True(window.SilentStartCheckBox.IsEnabled);
                    Assert.True(window.SilentStartCheckBox.IsChecked != true);
                    window.SilentStartCheckBox.IsChecked = true;
                    PumpIdle();

                    // 恢复本页默认：两框回到 False，且静默重新禁用。
                    Click(window.ResetPageButton);
                    PumpIdle();
                    Assert.True(window.StartupCheckBox.IsChecked != true);
                    Assert.True(window.SilentStartCheckBox.IsChecked != true);
                    Assert.False(window.SilentStartCheckBox.IsEnabled);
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
    public void Footer_dirty_count_accumulates_each_modified_field_including_embedded_forms()
    {
        var dir = MakeDir("hn-dirty-count-");
        var configPath = Path.Combine(dir, "print_config.json");
        File.WriteAllText(configPath, "{}", new UTF8Encoding(false));
        try
        {
            RunSta(() =>
            {
                EnsureWpfResources();
                var window = new SettingsWindow(configPath);
                try
                {
                    Assert.DoesNotContain("已修改", window.FooterHint.Text);

                    // 打印缩放：模式 / 百分比 / 纸张 = 3 项（不是整页 1 项）。
                    window.ScaleModeBox.SelectedValue = "percent";
                    PumpIdle();
                    Assert.Contains("已修改 1 项", window.FooterHint.Text);
                    window.ScalePercentBox.Text = "125";
                    PumpIdle();
                    Assert.Contains("已修改 2 项", window.FooterHint.Text);
                    window.PaperSizeBox.SelectedItem = "A5";
                    PumpIdle();
                    Assert.Contains("已修改 3 项", window.FooterHint.Text);

                    // 空白页率拆单：阈值 / 询问开关各计 1。
                    window.ShowPageForRender(4);
                    PumpIdle();
                    window.BlankManualBox.Text = "0.5";
                    PumpIdle();
                    Assert.Contains("已修改 4 项", window.FooterHint.Text);
                    window.BlankSplitAskBox.IsChecked = false;
                    PumpIdle();
                    Assert.Contains("已修改 5 项", window.FooterHint.Text);

                    // 大作业保护：健康闸门 +1。
                    window.ShowPageForRender(5);
                    PumpIdle();
                    window.HealthGateBox.IsChecked = false;
                    PumpIdle();
                    Assert.Contains("已修改 6 项", window.FooterHint.Text);

                    // 默认任务参数（内嵌表单）：修改一个字段 +1。
                    window.ShowPageForRender(2);
                    PumpIdle();
                    var task = window.DefaultTaskForTest;
                    Assert.NotNull(task);
                    task!.DuplexBox.SelectedIndex = 1;
                    PumpIdle();
                    Assert.Contains("已修改 7 项", window.FooterHint.Text);

                    // 云端连接：地址 / 归属成员各计 1。
                    window.ShowPageForRender(1);
                    PumpIdle();
                    window.CloudApiUrlBox.Text = "http://127.0.0.1:1";
                    PumpIdle();
                    Assert.Contains("已修改 8 项", window.FooterHint.Text);
                    window.CloudOwnerNameBox.Text = "TEST-OWNER";
                    PumpIdle();
                    Assert.Contains("已修改 9 项", window.FooterHint.Text);

                    // 改回原值不计入：内嵌默认任务的字段 / 云端字段各自回落 1 项（不是只增不减）。
                    task.DuplexBox.SelectedIndex = 0;
                    PumpIdle();
                    Assert.Contains("已修改 8 项", window.FooterHint.Text);
                    window.CloudOwnerNameBox.Text = "";
                    PumpIdle();
                    Assert.Contains("已修改 7 项", window.FooterHint.Text);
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
    public void Default_task_options_save_clears_dirty_keys_so_apply_then_confirm_does_not_rewrite()
    {
        var dir = MakeDir("hn-embedded-task-dirty-");
        var configPath = Path.Combine(dir, "print_config.json");
        File.WriteAllText(configPath, "{}", new UTF8Encoding(false));
        try
        {
            RunSta(() =>
            {
                EnsureWpfResources();
                var window = new DefaultTaskOptionsWindow(configPath, new[] { "TEST-Queue" }, _ => null);
                try
                {
                    Assert.Empty(window.SaveDirtyOptions());
                    window.DuplexBox.SelectedIndex = 1; // 默认 on → 改 off
                    PumpIdle();
                    var first = window.SaveDirtyOptions();
                    Assert.Contains("duplex", first);
                    Assert.False(window.HasUnsavedChanges());

                    // 「应用」后表单仍打开，再点「确认」时不得把已保存的字段当新修改重复写盘/上报。
                    var second = window.SaveDirtyOptions();
                    Assert.Empty(second);
                    Assert.DoesNotContain("已修改", window.FooterHint.Text);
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
    public void Unsaved_changes_prompt_on_cancel_and_close_can_stay_discard_or_save_and_close()
    {
        var dir = MakeDir("hn-unsaved-close-");
        var configPath = Path.Combine(dir, "print_config.json");
        File.WriteAllText(configPath, "{}", new UTF8Encoding(false));
        try
        {
            RunSta(() =>
            {
                EnsureWpfResources();
                // 1) 取消按钮 / X 关闭遇到未保存修改：先确认；选「取消」留在窗口，选「不保存」关闭且不写盘。
                var window = new SettingsWindow(configPath)
                {
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000,
                    Top = -20000,
                };
                try
                {
                    window.Show();
                    PumpIdle();
                    window.ScaleModeBox.SelectedValue = "percent";
                    PumpIdle();
                    string[]? captured = null;
                    window.ConfirmUnsavedCloseHandler = pages =>
                    {
                        captured = pages.ToArray();
                        return SettingsUnsavedChoice.Cancel;
                    };
                    Click(window.CancelButton);
                    PumpIdle();
                    Assert.True(window.IsVisible, "选择「取消」后设置窗应保持打开");
                    Assert.NotNull(captured);
                    Assert.Contains("打印缩放", captured);

                    window.ConfirmUnsavedCloseHandler = pages => SettingsUnsavedChoice.Discard;
                    window.Close(); // 模拟右上角 X / Esc 关闭
                    PumpIdle();
                    Assert.False(window.IsVisible);
                    Assert.NotEqual("percent", PrintConfigStore.Read(configPath).GetString("scale_mode"));
                }
                finally
                {
                    if (window.IsVisible) window.Close();
                }

                // 2) 选择「保存并关闭」：落盘后关闭。
                var savePath = Path.Combine(dir, "print_config_save.json");
                File.WriteAllText(savePath, "{}", new UTF8Encoding(false));
                var window2 = new SettingsWindow(savePath)
                {
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000,
                    Top = -20000,
                };
                try
                {
                    window2.Show();
                    PumpIdle();
                    window2.ScaleModeBox.SelectedValue = "percent";
                    PumpIdle();
                    window2.ConfirmUnsavedCloseHandler = pages => SettingsUnsavedChoice.Save;
                    window2.Close();
                    PumpIdle();
                    PumpIdle();
                    Assert.False(window2.IsVisible);
                    Assert.Equal("percent", PrintConfigStore.Read(savePath).GetString("scale_mode"));
                }
                finally
                {
                    if (window2.IsVisible) window2.Close();
                }

                // 3) 确认框按钮文案为 保存并关闭 / 不保存 / 取消，且固定小窗不可放大。
                var prompt = new UnsavedSettingsDialog(new[] { "打印缩放", "大作业保护" });
                try
                {
                    Assert.Equal("保存并关闭", prompt.SaveButton.Content);
                    Assert.Equal("不保存", prompt.DiscardButton.Content);
                    Assert.Equal("取消", prompt.CancelButton.Content);
                    Assert.Equal(ResizeMode.NoResize, prompt.ResizeMode);
                }
                finally
                {
                    prompt.Close();
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
