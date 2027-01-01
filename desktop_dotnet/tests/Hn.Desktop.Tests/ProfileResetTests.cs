using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Hn.Desktop.Preferences;
using Hn.Desktop.Settings;
using Hn.Desktop.Themes;
using Hn.Persistence;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 打印速度 / 打印机双面能力页的「恢复本页默认」：按当前选中队列的本页字段与模型默认值比较，
/// 有偏差才可用；恢复前确认；只重置本页字段并保留自动双面人工结论。
/// </summary>
public sealed class ProfileResetTests
{
    private static void PumpIdle() =>
        Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);

    private static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    private static string? Tag(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string;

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
    public void Profile_pages_restore_current_section_defaults_with_confirmation_and_keep_manual_capability_conclusion()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-profile-reset-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "print_config.json");
        var profilesPath = Path.Combine(dir, "printer_profiles.json");
        File.WriteAllText(configPath, "{}", new System.Text.UTF8Encoding(false));
        File.WriteAllText(profilesPath, new JsonObject
        {
            ["version"] = 1,
            ["profiles"] = new JsonObject
            {
                ["TEST-Queue"] = new JsonObject
                {
                    ["auto_duplex"] = false,
                    ["capability_source"] = "manual",
                    ["manual_duplex"] = true,
                    ["first"] = "odd",
                    ["reverse_second"] = false,
                    ["second_rotate_180"] = false,
                    ["speed_manual_a"] = 12,
                    ["speed_manual_b"] = 4,
                    ["gate_ratio"] = 0.6,
                    ["flip_ready_sec"] = 5,
                    ["stack_capacity"] = 100,
                    ["stack_warn_after_sec"] = 300,
                    ["landscape_fill"] = false,
                    ["next_order_gate"] = true,
                    ["note"] = "TEST-NOTE",
                },
            },
        }.ToJsonString(), new System.Text.UTF8Encoding(false));

        RunSta(() =>
        {
            var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            EnsureWpfResources(app);
            var window = new SettingsWindow(configPath);
            try
            {
                var profiles = window.ProfilesForTest;
                Assert.NotNull(profiles);

                // 打印速度页：与模型默认有偏差 → 恢复按钮可用；取消确认不改任何字段。
                window.ShowPageForRender(6);
                PumpIdle();
                Assert.Equal(Visibility.Visible, window.ResetPageButton.Visibility);
                Assert.True(window.ResetPageButton.IsEnabled);
                string? prompt = null;
                window.ConfirmResetHandler = message => { prompt = message; return false; };
                Click(window.ResetPageButton);
                PumpIdle();
                Assert.NotNull(prompt);
                Assert.Contains("TEST-Queue", prompt);
                Assert.Contains("自动双面人工结论保留不变", prompt);
                Assert.Equal("12", profiles!.SpeedManualABox.Text);
                Assert.True(window.ResetPageButton.IsEnabled);

                // 确认恢复：只重置速度/闸门/攒批行为，双面能力字段与人工结论不动。
                window.ConfirmResetHandler = _ => true;
                Click(window.ResetPageButton);
                PumpIdle();
                Assert.Equal("0", profiles.SpeedManualABox.Text);
                Assert.Equal("0", profiles.SpeedManualBBox.Text);
                Assert.Equal("0.5", profiles.GateRatioBox.Text);
                Assert.Equal("0", profiles.FlipReadySecBox.Text);
                Assert.Equal("90", profiles.StackCapacityBox.Text);
                Assert.Equal("1800", profiles.StackWarnAfterSecBox.Text);
                Assert.True(profiles.LandscapeFillBox.IsChecked == true);
                Assert.True(profiles.NextOrderGateBox.IsChecked != true);
                Assert.Equal("", profiles.NoteBox.Text);
                Assert.True(profiles.ManualDuplexBox.IsChecked == true);
                Assert.True(profiles.ReverseSecondBox.IsChecked != true);
                Assert.True(profiles.SecondRotateBox.IsChecked != true);
                Assert.Equal("false", Tag(profiles.AutoCapabilityBox));
                // 恢复后本页已等于默认值 → 按钮灰显；但相对磁盘仍是未保存改动 → 本页 ● 点亮。
                Assert.False(window.ResetPageButton.IsEnabled);
                Assert.True(window.IsPageDirty(6));
                Assert.False(window.IsPageDirty(7));

                // 打印机双面能力页：重置能力/手动页序，保留人工双面结论，速度字段不变。
                window.ShowPageForRender(7);
                PumpIdle();
                Assert.Equal(Visibility.Visible, window.ResetPageButton.Visibility);
                Assert.True(window.ResetPageButton.IsEnabled);
                Click(window.ResetPageButton);
                PumpIdle();
                Assert.True(profiles.ManualDuplexBox.IsChecked != true);
                Assert.Equal("odd", Tag(profiles.FirstBox));
                Assert.True(profiles.ReverseSecondBox.IsChecked == true);
                Assert.True(profiles.SecondRotateBox.IsChecked == true);
                Assert.Equal("false", Tag(profiles.AutoCapabilityBox));
                Assert.Equal("0", profiles.SpeedManualABox.Text); // 速度页字段不被能力页重置影响
                Assert.False(window.ResetPageButton.IsEnabled);

                // 应用落盘：两页恢复值写入，人工双面结论仍保留为 manual / 不支持自动双面。
                Click(window.ApplyButton);
                PumpIdle();
                var saved = PrinterProfileStore.ReadFile(profilesPath).Profiles["TEST-Queue"];
                Assert.False(saved.ManualDuplex);
                Assert.True(saved.ReverseSecond);
                Assert.True(saved.SecondRotate180);
                Assert.Equal(0.0, saved.SpeedManualA);
                Assert.Equal(0.5, saved.GateRatio);
                Assert.Equal(90, saved.StackCapacity);
                Assert.Equal(1800, saved.StackWarnAfterSec);
                Assert.True(saved.LandscapeFill);
                Assert.False(saved.NextOrderGate);
                Assert.Equal("", saved.Note);
                Assert.False(saved.AutoDuplex);
                Assert.Equal("manual", saved.CapabilitySource);
                Assert.False(window.ResetPageButton.IsEnabled); // 落盘后已等于默认 → 仍灰显
                Assert.False(window.IsPageDirty(6));
                Assert.False(window.IsPageDirty(7));
            }
            finally
            {
                window.Close();
            }
        });
        try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
