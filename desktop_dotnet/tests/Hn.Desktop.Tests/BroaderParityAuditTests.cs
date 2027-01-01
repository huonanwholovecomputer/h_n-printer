using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Desktop;
using Hn.Desktop.Batch;
using Hn.Desktop.Cloud;
using Hn.Desktop.Themes;
using Hn.Persistence;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 扩大排查后的同源回归：本地模式成员刷新、深色主题密码框、云端下单工作台零价复制保护。
/// </summary>
public sealed class BroaderParityAuditTests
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

    private static Application EnsureWpfResources(bool dark = false)
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        ThemeManager.ApplyDark(app, dark);
        return app;
    }

    [Fact]
    public void Owner_list_refreshes_from_local_print_data_when_cloud_not_connected()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-local-members-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "print_config.json");
        var dataPath = Path.Combine(dir, "print_data.json");
        File.WriteAllText(configPath, "{}", new UTF8Encoding(false));
        File.WriteAllText(dataPath, new JsonObject
        {
            ["config"] = new JsonObject
            {
                ["members"] = new JsonArray(
                    new JsonObject { ["id"] = "a", ["name"] = "本地甲" },
                    new JsonObject { ["id"] = "b", ["name"] = " 本地乙 " },
                    new JsonObject { ["id"] = "c", ["name"] = "张三" }),
            },
        }.ToJsonString(), new UTF8Encoding(false));
        try
        {
            RunSta(() =>
            {
                var app = EnsureWpfResources();
                var window = new MainWindow { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    var refresh = window.RefreshCloudMembersAsync();
                    PumpIdle();
                    Assert.True(refresh.IsCompletedSuccessfully);
                    var texts = window.OwnerCombo.Items.Cast<ComboBoxItem>().Select(i => i.Content?.ToString() ?? "").ToArray();
                    Assert.Equal(new[] { "（无成员）", "本地甲", "本地乙" }, texts);
                    Assert.Equal("本地甲", window.ActiveTab.OwnerName);
                    Assert.Equal(2, PrintConfigStore.Read(configPath).Root["cloud_members"]!.AsArray().Count);

                    // 本地文件缺失时保留现有成员名单，不把正在用的下拉清空。
                    File.Delete(dataPath);
                    var refresh2 = window.RefreshCloudMembersAsync();
                    PumpIdle();
                    Assert.True(refresh2.IsCompletedSuccessfully);
                    Assert.Equal(new[] { "（无成员）", "本地甲", "本地乙" },
                        window.OwnerCombo.Items.Cast<ComboBoxItem>().Select(i => i.Content?.ToString() ?? "").ToArray());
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
    public void Refreshing_unchanged_local_members_does_not_rewrite_config_or_clobber_backup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-local-members-save-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "print_config.json");
        var backupPath = configPath + ".bak";
        File.WriteAllText(configPath, "{}", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "print_data.json"), new JsonObject
        {
            ["config"] = new JsonObject
            {
                ["members"] = new JsonArray(
                    new JsonObject { ["id"] = "a", ["name"] = "本地甲" },
                    new JsonObject { ["id"] = "b", ["name"] = "本地乙" }),
            },
        }.ToJsonString(), new UTF8Encoding(false));
        try
        {
            RunSta(() =>
            {
                var app = EnsureWpfResources();
                var window = new MainWindow { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
                try
                {
                    var first = window.RefreshCloudMembersAsync();
                    PumpIdle();
                    Assert.True(first.IsCompletedSuccessfully);
                    Assert.Equal(2, PrintConfigStore.Read(configPath).Root["cloud_members"]!.AsArray().Count);

                    // 模拟一份宝贵的上一版备份：成员名单未变化时再次刷新（主窗激活/归属下拉打开）不得重写配置。
                    File.WriteAllText(backupPath, "BACKUP-SENTINEL", new UTF8Encoding(false));
                    var second = window.RefreshCloudMembersAsync();
                    PumpIdle();
                    Assert.True(second.IsCompletedSuccessfully);
                    Assert.Equal("BACKUP-SENTINEL", File.ReadAllText(backupPath));
                    Assert.Equal(2, PrintConfigStore.Read(configPath).Root["cloud_members"]!.AsArray().Count);

                    // 名单真的变化时才重写并刷新缓存。
                    File.WriteAllText(Path.Combine(dir, "print_data.json"), new JsonObject
                    {
                        ["config"] = new JsonObject
                        {
                            ["members"] = new JsonArray(new JsonObject { ["id"] = "c", ["name"] = "本地丙" }),
                        },
                    }.ToJsonString(), new UTF8Encoding(false));
                    var third = window.RefreshCloudMembersAsync();
                    PumpIdle();
                    Assert.True(third.IsCompletedSuccessfully);
                    Assert.Equal(new[] { "本地丙" }, PrintConfigStore.Read(configPath).Root["cloud_members"]!.AsArray()
                        .Select(node => node!.GetValue<string>()).ToArray());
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
    public void Password_box_uses_themed_template_in_dark_mode()
    {
        RunSta(() =>
        {
            var app = EnsureWpfResources(dark: true);
            var box = new PasswordBox { Width = 300, Height = 30, Password = "TEST-TOKEN" };
            var window = new Window
            {
                Width = 340,
                Height = 80,
                Content = box,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
            };
            try
            {
                window.Show();
                PumpIdle();
                box.ApplyTemplate();
                Assert.NotNull(box.Template.FindName("PART_ContentHost", box));
                var expected = ((SolidColorBrush)app.FindResource("InputBackgroundBrush")).Color;
                Assert.Equal(expected, ((SolidColorBrush)box.Background).Color);
                Assert.NotEqual(Color.FromRgb(0xFF, 0xFF, 0xFF), expected); // 深色主题确为深底
                var foreground = ((SolidColorBrush)app.FindResource("ForegroundBrush")).Color;
                Assert.Equal(foreground, ((SolidColorBrush)box.Foreground).Color);
            }
            finally
            {
                window.Close();
                ThemeManager.ApplyDark(app, false);
            }
        });
    }

    [Fact]
    public void Publisher_workbench_copy_price_is_disabled_when_total_is_zero()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-publisher-zero-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "TEST-file.txt");
        File.WriteAllText(file, "TEST", new UTF8Encoding(false));
        try
        {
            RunSta(() =>
            {
                var app = EnsureWpfResources();
                var dlg = new PublisherSubmitWindow(dir, new[] { new FileRow(file) }, new BatchOptions(), initialPage: 0, suppressNetwork: true);
                try
                {
                    dlg.Show();
                    dlg.UpdateLayout();
                    PumpIdle();
                    var row = dlg.FileRows[0];
                    row.PageCount = 8;
                    row.Duplex = "off";
                    var pricing = Assert.IsType<PublisherPricingConfig>(
                        typeof(PublisherSubmitWindow).GetField("_pricing", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(dlg));
                    pricing.SimplexPrice = 0m;
                    pricing.DuplexPrice = 0m;
                    pricing.ColorSimplexPrice = 0m;
                    pricing.ColorDuplexPrice = 0m;
                    pricing.CoverPagePrice = 0m;
                    typeof(PublisherSubmitWindow).GetMethod("RefreshFee", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(dlg, null);
                    PumpIdle();

                    Assert.Equal(0m, dlg.ComputeCurrentFee().Total);
                    Assert.False(dlg.CopyPriceButton.IsEnabled);
                    Assert.Contains("¥0.00", dlg.CopyPriceButton.ToolTip?.ToString() ?? "");
                    dlg.CopyPriceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.NotEqual("已复制", dlg.CopyPriceButton.Content?.ToString());
                    Assert.Contains("¥0.00", dlg.NoteLabel.Text);
                }
                finally
                {
                    dlg.Close();
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
