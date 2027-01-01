using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Hn.Desktop.Batch;
using Hn.Desktop.Themes;
using Hn.Persistence;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 对齐 Python：归属默认取本机所属人（云端 printer_state.owner_name / cloud_owner_name），
/// 成员列表展示云端收支配置记录的全部成员；合计为 ¥0.00 时复制价格按钮置灰禁用。
/// </summary>
public sealed class OwnerAndCopyPriceParityTests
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

    private static void EnsureWpfResources(Application app)
    {
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        ThemeManager.ApplyDark(app, false);
    }

    private static string[] ComboTexts(ComboBox combo) =>
        combo.Items.Cast<ComboBoxItem>().Select(i => i.Content?.ToString() ?? "").ToArray();

    private static string? ComboTag(ComboBox combo) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string;

    private static string MakeDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Cleanup(string dir)
    {
        try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Owner_defaults_to_device_owner_and_member_list_covers_all_cloud_recorded_members()
    {
        var dir = MakeDir("hn-owner-default-");
        var configPath = Path.Combine(dir, "print_config.json");
        File.WriteAllText(configPath, new JsonObject
        {
            ["cloud_enabled"] = true,
            ["cloud_token"] = "TEST-TOKEN",
            ["cloud_members"] = new JsonArray("成员甲", "成员乙", "丙"),
            ["cloud_owner_name"] = "成员乙",
        }.ToJsonString());
        RunSta(() =>
        {
            var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            EnsureWpfResources(app);
            var window = new MainWindow { SprintDataDirectory = dir, SuppressLoadedSideEffects = true };
            try
            {
                window.SprintDataDirectory = dir;
                window.LoadMembersFromConfig();
                PumpIdle();
                // 列表包含云端记录的全部成员；默认归属 = 本机所属人。
                Assert.Equal(new[] { "（无成员）", "成员甲", "成员乙", "丙" }, ComboTexts(window.OwnerCombo));
                Assert.Equal("成员乙", window.ActiveTab.OwnerName);
                Assert.Equal("成员乙", ComboTag(window.OwnerCombo));

                var first = window.ActiveTab;
                var second = window.CreateAndActivateTab();
                Assert.Equal("成员乙", second.OwnerName);
                Assert.Equal("成员乙", ComboTag(window.OwnerCombo));

                // 用户手动选成员甲 → 不再跟随默认；切页后保持。
                var memberA = window.OwnerCombo.Items.Cast<ComboBoxItem>().First(i => (i.Tag as string) == "成员甲");
                window.OwnerCombo.SelectedItem = memberA;
                PumpIdle();
                Assert.Equal("成员甲", second.OwnerName);
                Assert.False(second.OwnerAutoAssigned);
                window.ActivateTab(first);
                PumpIdle();
                Assert.Equal("成员乙", ComboTag(window.OwnerCombo));
                window.ActivateTab(second);
                PumpIdle();
                Assert.Equal("成员甲", ComboTag(window.OwnerCombo));

                // 云端 printer_state 只带 owner_name（没有 capabilities）也必须处理：
                // 落盘 cloud_owner_name、更新默认归属页，手动选过成员的页不动。
                window.ActivateTab(first);
                PumpIdle();
                window.HandlePrinterStateFromCloud(new JsonObject { ["owner_name"] = "丙" });
                var saved = PrintConfigStore.Read(configPath);
                Assert.Equal("丙", saved.GetString("cloud_owner_name"));
                Assert.Equal("丙", window.GetDeviceOwnerName());
                Assert.Equal("丙", first.OwnerName);
                Assert.Equal("丙", ComboTag(window.OwnerCombo));
                Assert.Equal("成员甲", second.OwnerName);

                // 之后新建的标签页默认仍是新的本机所属人。
                var third = window.CreateAndActivateTab();
                Assert.Equal("丙", third.OwnerName);
                Assert.Equal("丙", ComboTag(window.OwnerCombo));

                // 云端收支配置刷新：新成员补上、有效已选归属保持，并落盘缓存。
                window.ApplyCloudMembers(new[] { "成员甲", "成员乙", "丙", "丁" }, saveToConfig: true, preferredOwner: "丙");
                Assert.Equal(new[] { "（无成员）", "成员甲", "成员乙", "丙", "丁" }, ComboTexts(window.OwnerCombo));
                Assert.Equal("丙", third.OwnerName);
                Assert.Equal(4, PrintConfigStore.Read(configPath).Root["cloud_members"]!.AsArray().Count);

                // 名单里没有当前本机所属人时，可编辑默认页退回首位成员。
                window.ApplyCloudMembers(new[] { "成员甲", "成员乙" }, saveToConfig: false, preferredOwner: "丙");
                Assert.Equal("成员甲", third.OwnerName);
                Assert.Equal("成员甲", ComboTag(window.OwnerCombo));
            }
            finally
            {
                window.Close();
            }
        });
        Cleanup(dir);
    }

    [Fact]
    public void Owner_falls_back_to_first_member_or_no_member_and_admin_print_disabled_without_members()
    {
        var dirA = MakeDir("hn-owner-fallback-");
        File.WriteAllText(Path.Combine(dirA, "print_config.json"), new JsonObject
        {
            ["cloud_members"] = new JsonArray("成员甲", "成员乙"),
            ["cloud_owner_name"] = "不在名单的人",
        }.ToJsonString());
        var dirB = MakeDir("hn-owner-nomember-");
        File.WriteAllText(Path.Combine(dirB, "print_config.json"), "{}");
        RunSta(() =>
        {
            var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            EnsureWpfResources(app);
            var a = new MainWindow { SprintDataDirectory = dirA, SuppressLoadedSideEffects = true };
            try
            {
                a.SprintDataDirectory = dirA;
                a.LoadMembersFromConfig();
                PumpIdle();
                Assert.Equal(new[] { "（无成员）", "成员甲", "成员乙" }, ComboTexts(a.OwnerCombo));
                Assert.Equal("成员甲", a.ActiveTab.OwnerName);
                Assert.Equal("成员甲", ComboTag(a.OwnerCombo));
                Assert.True(a.AdminPrintCheck.IsEnabled);
            }
            finally
            {
                a.Close();
            }

            var b = new MainWindow { SprintDataDirectory = dirB, SuppressLoadedSideEffects = true };
            try
            {
                b.SprintDataDirectory = dirB;
                b.LoadMembersFromConfig();
                PumpIdle();
                Assert.Equal(new[] { "（无成员）" }, ComboTexts(b.OwnerCombo));
                Assert.Equal("", b.ActiveTab.OwnerName);
                Assert.False(b.AdminPrintCheck.IsEnabled);
            }
            finally
            {
                b.Close();
            }
        });
        Cleanup(dirA);
        Cleanup(dirB);
    }

    [Fact]
    public void Copy_price_button_is_greyed_when_total_is_zero_and_enabled_when_positive()
    {
        var zeroDir = MakeDir("hn-copy-zero-");
        File.WriteAllText(Path.Combine(zeroDir, "print_config.json"), new JsonObject
        {
            ["simplex_price"] = 0.0,
            ["duplex_price"] = 0.0,
            ["color_simplex_price"] = 0.0,
            ["color_duplex_price"] = 0.0,
            ["cover_page_price"] = 0.0,
            ["urgency_prices"] = new JsonObject { ["低"] = 0.0, ["中"] = 0.0, ["高"] = 0.0 },
        }.ToJsonString());
        var positiveDir = MakeDir("hn-copy-positive-");
        File.WriteAllText(Path.Combine(positiveDir, "print_config.json"), new JsonObject
        {
            ["simplex_price"] = 0.20,
            ["duplex_price"] = 0.30,
            ["color_simplex_price"] = 0.40,
            ["color_duplex_price"] = 0.60,
            ["cover_page_price"] = 0.10,
        }.ToJsonString());
        RunSta(() =>
        {
            var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            EnsureWpfResources(app);
            var zero = new MainWindow { SprintDataDirectory = zeroDir, SuppressLoadedSideEffects = true };
            try
            {
                // 空标签页合计 0：不可复制。
                Assert.False(zero.CopyPriceButton.IsEnabled);
                var row = new FileRow(Path.Combine(zeroDir, "TEST-zero.pdf")) { PageCountText = "1", AgentDuplex = "off" };
                zero.Files.Add(row);
                PumpIdle();
                Assert.Equal(0m, zero.ComputeTabTotal(zero.ActiveTab).Total);
                Assert.False(zero.CopyPriceButton.IsEnabled);
                Assert.Contains("¥0.00", zero.CopyPriceButton.ToolTip?.ToString() ?? "");
                // 即使直接触发点击事件，零价格也不允许复制/预占订单号。
                var orderNumberBefore = zero.ActiveTab.OrderNumber;
                zero.CopyPriceButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                PumpIdle();
                Assert.Contains("¥0.00", zero.StatusBlock.Text);
                Assert.Equal(orderNumberBefore, zero.ActiveTab.OrderNumber);
            }
            finally
            {
                zero.Close();
            }

            var positive = new MainWindow { SprintDataDirectory = positiveDir, SuppressLoadedSideEffects = true };
            try
            {
                Assert.False(positive.CopyPriceButton.IsEnabled); // 空标签页仍为 0
                var row = new FileRow(Path.Combine(positiveDir, "TEST-positive.pdf")) { PageCountText = "1", AgentDuplex = "off" };
                positive.Files.Add(row);
                PumpIdle();
                Assert.True(positive.ComputeTabTotal(positive.ActiveTab).Total > 0m);
                Assert.True(positive.CopyPriceButton.IsEnabled);
                Assert.DoesNotContain("不允许复制", positive.CopyPriceButton.ToolTip?.ToString() ?? "");
            }
            finally
            {
                positive.Close();
            }
        });
        Cleanup(zeroDir);
        Cleanup(positiveDir);
    }
}
