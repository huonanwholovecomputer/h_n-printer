using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using Hn.Desktop.Batch;
using Hn.Desktop.Interaction;
using Hn.Desktop.Settings;
using Hn.Desktop.Themes;
using Hn.Persistence;
using Xunit;
using Ellipse = System.Windows.Shapes.Ellipse;
using ShapePath = System.Windows.Shapes.Path;

namespace Hn.Desktop.Tests;

/// <summary>
/// M1 视觉/交互基线回归：Python 4.9.3 中性哑光色板、单色矢量图标字典、
/// 禁用态标签/价格灰阶、18px 单选圆点、Ctrl+=/- 份数快捷键、回车打开口径、滚轮防误改。
/// </summary>
public class M1VisualInteractionTests
{
    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "desktop_dotnet"))) return dir.FullName;
        }
        throw new DirectoryNotFoundException("找不到仓库根目录");
    }

    private static string ThemePath(string name) =>
        Path.Combine(RepoRoot(), "desktop_dotnet", "src", "Hn.Desktop", "Themes", name);

    private static Dictionary<string, string> BrushColors(string path)
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var doc = XDocument.Load(path);
        return doc.Root!.Elements()
            .Where(e => e.Name.LocalName == "SolidColorBrush")
            .ToDictionary(
                e => ((string?)e.Attribute(x + "Key")) ?? throw new InvalidDataException("SolidColorBrush 缺 x:Key"),
                e => ((string?)e.Attribute("Color") ?? "").ToUpperInvariant(),
                StringComparer.Ordinal);
    }

    [Fact]
    public void Theme_tokens_match_python_493_neutral_matte_palette_and_dark_tokens_override_all_surface_keys()
    {
        var light = BrushColors(ThemePath("Tokens.xaml"));
        var dark = BrushColors(ThemePath("Tokens.Dark.xaml"));

        Assert.Equal("#F5F6F8", light["WindowBackgroundBrush"]);
        Assert.Equal("#FFFFFF", light["PanelBackgroundBrush"]);
        Assert.Equal("#FFFFFF", light["InputBackgroundBrush"]);
        Assert.Equal("#FFFFFF", light["ButtonBackgroundBrush"]);
        Assert.Equal("#FFFFFF", light["TableBackgroundBrush"]);
        Assert.Equal("#F8F9FB", light["TableHeaderBackgroundBrush"]);
        Assert.Equal("#FAFBFC", light["TableAlternateBackgroundBrush"]);
        Assert.Equal("#F9FAFB", light["PanelAltBackgroundBrush"]);
        Assert.Equal("#E2E5EC", light["TableBorderBrush"]);
        Assert.Equal("#E5E7EB", light["BorderBrush"]);
        Assert.Equal("#2563EB", light["AccentBrush"]);
        Assert.Equal("#1D4ED8", light["AccentHoverBrush"]);
        Assert.Equal("#2563EB", light["PrimaryButtonBackgroundBrush"]);
        Assert.Equal("#2563EB", light["RadioDotBrush"]);
        Assert.Equal("#18181B", light["ForegroundBrush"]);
        Assert.Equal("#9CA3AF", light["DisabledForegroundBrush"]);
        Assert.Equal("#CFE3FF", light["RowSelectedBrush"]);
        Assert.Equal("#3F3F46", light["IconForegroundBrush"]);
        Assert.Equal("#2563EB", light["IconAccentBrush"]);

        Assert.Equal("#1F1F1F", dark["WindowBackgroundBrush"]);
        Assert.Equal("#181818", dark["InputBackgroundBrush"]);
        Assert.Equal("#181818", dark["TableBackgroundBrush"]);
        Assert.Equal("#1A1A1A", dark["TableAlternateBackgroundBrush"]);
        Assert.Equal("#202020", dark["TableHeaderBackgroundBrush"]);
        Assert.Equal("#181818", dark["LogBackgroundBrush"]);
        Assert.Equal("#181818", dark["StatusBackgroundBrush"]);
        Assert.Equal("#2B2B2B", dark["BorderBrush"]);
        Assert.Equal("#0078D4", dark["AccentBrush"]);
        Assert.Equal("#0078D4", dark["RadioDotBrush"]);
        Assert.Equal("#23D18B", dark["PrimaryButtonBackgroundBrush"]);
        Assert.Equal("#CCCCCC", dark["ForegroundBrush"]);
        Assert.Equal("#6E6E6E", dark["DisabledForegroundBrush"]);
        Assert.Equal("#264F78", dark["RowSelectedBrush"]);
        // 深色若漏掉同名 key，浅色值会穿透，所以所有浅色键都必须在深色覆盖层里有定义。
        foreach (var key in light.Keys)
        {
            Assert.True(dark.ContainsKey(key), "Tokens.Dark.xaml 缺少覆盖 key：" + key);
        }
    }

    [Fact]
    public void Icon_dictionary_contains_python_icons_and_xaml_uses_them_instead_of_emoji_or_symbol_glyphs()
    {
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var icons = XDocument.Load(ThemePath("Icons.xaml"));
        var keys = icons.Root!.Elements()
            .Select(e => (string?)e.Attribute(x + "Key"))
            .Where(k => k is not null)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var name in new[] { "refresh", "trash", "copy", "folder_plus", "clear", "undo", "cloud_upload", "check", "sliders" })
        {
            var key = "Icon" + string.Concat(name.Split('_').Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
            Assert.Contains(key, keys);
        }
        Assert.Contains("IconPlay", keys);
        Assert.Contains("IconPrinter", keys);

        // 设置页侧栏 8 个分类图标：逐个校验几何边界（24×24 网格内居中、最小边 ≥12、最大边 ≤19），
        // 防止近似端点圆弧把圆心算偏（常规/打印缩放）或图标只剩半高（打印速度）。
        foreach (var key in new[] { "IconGeneral", "IconCloud", "IconTask", "IconZoom", "IconSplit", "IconShield", "IconGauge", "IconPrinter" })
        {
            var element = icons.Root!.Elements().Single(e => (string?)e.Attribute(x + "Key") == key);
            var bounds = Geometry.Parse(element.Value.Trim()).Bounds;
            Assert.InRange(bounds.Width, 12.0, 19.0);
            Assert.InRange(bounds.Height, 12.0, 19.0);
            Assert.InRange(bounds.X + bounds.Width / 2, 10.5, 13.5);
            Assert.InRange(bounds.Y + bounds.Height / 2, 10.5, 13.5);
        }

        var styles = File.ReadAllText(ThemePath("Styles.xaml"), Encoding.UTF8);
        Assert.Contains(@"x:Key=""IconGlyphStyle""", styles);
        Assert.Contains("Stroke\" Value=\"{DynamicResource IconForegroundBrush}\"", styles);
        Assert.Contains(@"Source=""Icons.xaml""", styles);
        Assert.Contains(@"<Ellipse x:Name=""dot""", styles);
        Assert.Contains(@"Width=""10"" Height=""10""", styles);
        Assert.Contains(@"Width=""18"" Height=""18""", styles);

        var main = File.ReadAllText(Path.Combine(RepoRoot(), "desktop_dotnet", "src", "Hn.Desktop", "MainWindow.xaml"), Encoding.UTF8);
        foreach (var resource in new[] { "IconRefresh", "IconClear", "IconCopy", "IconFolderPlus", "IconCloudUpload", "IconTrash" })
        {
            Assert.Contains("{StaticResource " + resource + "}", main);
        }
        var mainCode = File.ReadAllText(Path.Combine(RepoRoot(), "desktop_dotnet", "src", "Hn.Desktop", "MainWindow.xaml.cs"), Encoding.UTF8);
        Assert.Contains("\"IconUndo\"", mainCode);
        var workspaceCode = File.ReadAllText(Path.Combine(RepoRoot(), "desktop_dotnet", "src", "Hn.Desktop", "MainWindow.Workspace.cs"), Encoding.UTF8);
        Assert.Contains("\"IconCheck\"", workspaceCode);
        Assert.DoesNotContain("Content=\"✖", main);
        Assert.DoesNotContain("Content=\"☁", main);
        Assert.DoesNotContain("Content=\"▶", main);
        Assert.DoesNotContain("Content=\"⏷", main);

        var settings = File.ReadAllText(Path.Combine(RepoRoot(), "desktop_dotnet", "src", "Hn.Desktop", "Settings", "SettingsWindow.xaml"), Encoding.UTF8);
        foreach (var resource in new[] { "IconGeneral", "IconCloud", "IconTask", "IconZoom", "IconSplit", "IconShield", "IconGauge", "IconPrinter", "IconUndo" })
        {
            Assert.Contains("{StaticResource " + resource + "}", settings);
        }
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

    [Fact]
    public void Disabled_labels_prices_and_copies_shortcuts_follow_python_rules()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-m1-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        RunSta(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                EnsureWpfResources(app);
                var configPath = Path.Combine(dir, "print_config.json");
                File.WriteAllText(configPath,
                    "{\"delivery_location\":\"TEST-A\",\"delivery_percentages\":{\"TEST-A\":25,\"TEST-B\":10},\"urgency_prices\":{\"低\":0,\"中\":0.5,\"高\":1.0},\"cover_page_price\":0.1}",
                    new UTF8Encoding(false));
                var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir };
                try
                {
                    var rowA = new FileRow(Path.Combine(dir, "TEST-a.pdf")) { PageCountText = "5", AgentDuplex = "on", CopiesText = "1" };
                    var rowB = new FileRow(Path.Combine(dir, "TEST-b.pdf")) { PageCountText = "3", AgentDuplex = "on", CopiesText = "99" };
                    window.Files.Add(rowA);
                    window.Files.Add(rowB);
                    PumpIdle();

                    // 初始：派送=否，地点标签/下拉/百分比全部禁用且灰阶；优先级低/首页否的 0.00 元也灰掉。
                    Assert.False(window.DeliveryLocationBox.IsEnabled);
                    Assert.False(window.DeliveryLocationLabel.IsEnabled);
                    Assert.False(window.DeliveryPercentText.IsEnabled);
                    var disabled = (SolidColorBrush)window.FindResource("DisabledForegroundBrush");
                    Assert.Equal(disabled.Color, ((SolidColorBrush)window.DeliveryPercentText.Foreground).Color);
                    Assert.Equal(disabled.Color, ((SolidColorBrush)window.DeliveryLocationLabel.Foreground).Color);

                    Assert.False(window.UrgencyPriceText.IsEnabled);
                    Assert.Equal("0.00 元", window.UrgencyPriceText.Text);
                    Assert.Equal(disabled.Color, ((SolidColorBrush)window.UrgencyPriceText.Foreground).Color);
                    Assert.False(window.CoverPriceText.IsEnabled);
                    Assert.Equal("0.00 元", window.CoverPriceText.Text);
                    Assert.Equal(disabled.Color, ((SolidColorBrush)window.CoverPriceText.Foreground).Color);

                    // 首次添加/打印发起：分别判断灰阶。
                    Assert.True(window.TabFirstAddedText.IsEnabled);
                    Assert.False(window.TabStartedText.IsEnabled);
                    Assert.Equal(disabled.Color, ((SolidColorBrush)window.TabStartedText.Foreground).Color);

                    // 开启派送、优先级高、首页：联动恢复可用与真实价格。
                    window.DeliveryBox.SelectedIndex = 1;
                    window.UrgencyBox.SelectedIndex = 2;
                    window.CoverPageBox.SelectedIndex = 1;
                    PumpIdle();
                    Assert.True(window.DeliveryLocationBox.IsEnabled);
                    Assert.True(window.DeliveryLocationLabel.IsEnabled);
                    Assert.True(window.DeliveryPercentText.IsEnabled);
                    Assert.Equal("25%", window.DeliveryPercentText.Text);
                    var readonlyValue = (SolidColorBrush)window.FindResource("ReadonlyValueForegroundBrush");
                    Assert.Equal(readonlyValue.Color, ((SolidColorBrush)window.DeliveryPercentText.Foreground).Color);
                    Assert.True(window.UrgencyPriceText.IsEnabled);
                    Assert.NotEqual("0.00 元", window.UrgencyPriceText.Text);
                    Assert.True(window.CoverPriceText.IsEnabled);
                    Assert.Equal("0.10 元", window.CoverPriceText.Text);

                    // Ctrl+= / Ctrl+-：逐行各自 ±1，夹在 1–99，冻结页拒绝。
                    window.FileList.SelectedItems.Clear();
                    window.FileList.SelectedItems.Add(rowA);
                    window.FileList.SelectedItems.Add(rowB);
                    PumpIdle();
                    window.AdjustSelectedCopiesFromShortcut(1);
                    Assert.Equal("2", rowA.CopiesText);
                    Assert.Equal("99", rowB.CopiesText);
                    Assert.Contains("1 个文件", window.StatusText);
                    Assert.Contains("边界", window.StatusText);

                    window.AdjustSelectedCopiesFromShortcut(-1);
                    Assert.Equal("1", rowA.CopiesText);
                    Assert.Equal("98", rowB.CopiesText);
                    window.AdjustSelectedCopiesFromShortcut(-1);
                    Assert.Equal("1", rowA.CopiesText);
                    Assert.Equal("97", rowB.CopiesText);

                    window.ActiveTab.IsFrozen = true;
                    window.AdjustSelectedCopiesFromShortcut(1);
                    Assert.Equal("1", rowA.CopiesText);
                    Assert.Contains("锁定", window.StatusText);
                    window.ActiveTab.IsFrozen = false;

                    // 回车打开口径：不支持的扩展名不启动外部程序并汇总失败；清空按钮使用矢量图标而非文字符号。
                    var binA = Path.Combine(dir, "TEST-open-a.bin");
                    var binB = Path.Combine(dir, "TEST-open-b.bin");
                    File.WriteAllText(binA, "TEST");
                    File.WriteAllText(binB, "TEST");
                    var binRowA = new FileRow(binA) { PageCountText = "1" };
                    var binRowB = new FileRow(binB) { PageCountText = "1" };
                    window.Files.Add(binRowA);
                    window.Files.Add(binRowB);
                    PumpIdle();
                    window.FileList.SelectedItems.Clear();
                    window.FileList.SelectedItems.Add(binRowA);
                    window.FileList.SelectedItems.Add(binRowB);
                    window.OpenSelectedFilesDefault();
                    Assert.Contains("没能打开", window.StatusText);
                    Assert.Contains("TEST-open-a.bin", window.StatusText);

                    window.SetClearButtonVisual(undoState: true, "5s");
                    Assert.Contains("撤销清空", window.ClearButtonText.Text);
                    Assert.NotNull(window.ClearButtonIcon.Data);
                    Assert.NotEqual((Geometry)window.FindResource("IconClear"), window.ClearButtonIcon.Data);
                    window.SetClearButtonVisual(undoState: false);
                    Assert.Equal("清空列表", window.ClearButtonText.Text);
                }
                finally
                {
                    window.DisposeForSelfTest();
                }
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });

        Assert.Contains(ShortcutsDialog.Items, i => i.Keys == "回车" && i.Description.Contains("原件优先"));
        Assert.Contains(ShortcutsDialog.Items, i => i.Keys.Contains("Ctrl+="));
        Assert.Contains(ShortcutsDialog.Items, i => i.Keys == "Ctrl+-");
    }

    [Fact]
    public void Settings_sidebar_has_monochrome_icons_and_disabled_scale_label_follows_control()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-m1-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        RunSta(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                EnsureWpfResources(app);
                var configPath = Path.Combine(dir, "print_config.json");
                File.WriteAllText(configPath, "{\"scale_mode\":\"fit\",\"scale_percent\":150}", new UTF8Encoding(false));
                var window = new SettingsWindow(configPath);
                try
                {
                    var navs = new[] { window.Nav0, window.Nav1, window.Nav2, window.Nav3, window.Nav4, window.Nav5, window.Nav6, window.Nav7 };
                    foreach (var nav in navs)
                    {
                        var panel = Assert.IsType<StackPanel>(nav.Content);
                        var box = Assert.IsType<Viewbox>(panel.Children[0]);
                        var path = Assert.IsType<ShapePath>(box.Child);
                        Assert.NotNull(path.Data);
                    }
                    Assert.Same(window.FindResource("AccentButtonStyle"), window.ConfirmButton.Style);
                    Assert.Equal("确认", window.ConfirmButton.Content);
                    Assert.Equal("取消", window.CancelButton.Content);
                    Assert.Equal("应用", window.ApplyButton.Content);
                    Assert.False(window.ScalePercentBox.IsEnabled);
                    Assert.False(window.ScalePercentLabel.IsEnabled);
                    window.ScaleModeBox.SelectedValue = "percent";
                    PumpIdle();
                    Assert.True(window.ScalePercentBox.IsEnabled);
                    Assert.True(window.ScalePercentLabel.IsEnabled);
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

    [Fact]
    public void Settings_footer_has_four_buttons_and_reset_visibility_and_enabled_state_follow_defaults()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-m1-settings-footer-" + Guid.NewGuid().ToString("N"));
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
                var window = new SettingsWindow(configPath);
                try
                {
                    // 底部按钮：恢复本页默认在左下角；确认（主按钮、回车默认）、取消（Esc）、应用在右下角。
                    Assert.IsType<Grid>(window.ResetPageButton.Parent);
                    Assert.Equal(0, Grid.GetColumn(window.ResetPageButton));
                    var resetLabel = Assert.IsType<StackPanel>(window.ResetPageButton.Content);
                    Assert.Equal("恢复本页默认", Assert.IsType<TextBlock>(resetLabel.Children[1]).Text);
                    Assert.Equal("确认", window.ConfirmButton.Content);
                    Assert.Equal("取消", window.CancelButton.Content);
                    Assert.Equal("应用", window.ApplyButton.Content);
                    Assert.Same(window.FindResource("AccentButtonStyle"), window.ConfirmButton.Style);
                    Assert.True(window.ConfirmButton.IsDefault);
                    Assert.True(window.CancelButton.IsCancel);
                    var actions = Assert.IsType<StackPanel>(window.ConfirmButton.Parent);
                    Assert.Equal(2, Grid.GetColumn(actions));
                    Assert.Equal(new[] { window.ConfirmButton, window.CancelButton, window.ApplyButton }, actions.Children.Cast<Button>().ToArray());

                    // ① 常规：从默认状态（未开机启动、未静默启动）出发，未开机自启时静默不可用；开启开机自启并勾选静默后可恢复，
                    // 恢复后回默认（两框 False、静默重新禁用）并灰显。
                    if (window.StartupCheckBox.IsChecked == true)
                    {
                        Assert.True(window.ResetPageButton.IsEnabled);
                        ClickButton(window.ResetPageButton);
                        PumpIdle();
                    }
                    Assert.True(window.StartupCheckBox.IsChecked != true);
                    Assert.Equal(Visibility.Visible, window.ResetPageButton.Visibility);
                    Assert.False(window.ResetPageButton.IsEnabled);
                    Assert.False(window.SilentStartCheckBox.IsEnabled);
                    window.SilentStartCheckBox.IsChecked = true;
                    PumpIdle();
                    Assert.False(window.ResetPageButton.IsEnabled);
                    window.SilentStartCheckBox.IsChecked = false;
                    window.StartupCheckBox.IsChecked = true;
                    PumpIdle();
                    Assert.True(window.SilentStartCheckBox.IsEnabled);
                    Assert.True(window.ResetPageButton.IsEnabled);
                    window.SilentStartCheckBox.IsChecked = true;
                    PumpIdle();
                    Assert.True(window.ResetPageButton.IsEnabled);
                    ClickButton(window.ResetPageButton);
                    PumpIdle();
                    Assert.True(window.SilentStartCheckBox.IsChecked != true);
                    Assert.True(window.StartupCheckBox.IsChecked != true);
                    Assert.False(window.SilentStartCheckBox.IsEnabled);
                    Assert.False(window.ResetPageButton.IsEnabled);

                    // ② 云端连接：无统一默认（保留已填写的地址/令牌），整页隐藏恢复按钮。
                    window.ShowPageForRender(1);
                    PumpIdle();
                    Assert.Equal(Visibility.Collapsed, window.ResetPageButton.Visibility);

                    // ③ 默认任务参数：默认时灰显；改动后可用；恢复前必须确认，取消不丢已填内容，确认才回默认。
                    window.ShowPageForRender(2);
                    PumpIdle();
                    var embedded = window.DefaultTaskForTest;
                    Assert.NotNull(embedded);
                    Assert.Equal(Visibility.Visible, window.ResetPageButton.Visibility);
                    Assert.False(window.ResetPageButton.IsEnabled);
                    embedded!.DuplexBox.SelectedIndex = 1; // 默认双面(on) → 单面(off)
                    PumpIdle();
                    Assert.True(window.ResetPageButton.IsEnabled);
                    string? prompt = null;
                    window.ConfirmResetHandler = message => { prompt = message; return false; };
                    ClickButton(window.ResetPageButton);
                    PumpIdle();
                    Assert.NotNull(prompt);
                    Assert.Contains("已填写", prompt);
                    Assert.Equal(1, embedded.DuplexBox.SelectedIndex);
                    Assert.True(window.ResetPageButton.IsEnabled);
                    window.ConfirmResetHandler = _ => true;
                    ClickButton(window.ResetPageButton);
                    PumpIdle();
                    Assert.Equal(0, embedded.DuplexBox.SelectedIndex);
                    Assert.False(window.ResetPageButton.IsEnabled);

                    // ④ 打印缩放：默认 A4/fit 时灰显；改成自定义缩放后可用，恢复后再次灰显。
                    window.ShowPageForRender(3);
                    PumpIdle();
                    Assert.Equal(Visibility.Visible, window.ResetPageButton.Visibility);
                    Assert.False(window.ResetPageButton.IsEnabled);
                    window.ScaleModeBox.SelectedValue = "percent";
                    PumpIdle();
                    Assert.True(window.ResetPageButton.IsEnabled);
                    ClickButton(window.ResetPageButton);
                    PumpIdle();
                    Assert.Equal("fit", window.ScaleModeBox.SelectedValue as string);
                    Assert.False(window.ResetPageButton.IsEnabled);

                    // ⑤ 空白页率拆单：默认值可恢复且恢复后灰显。
                    window.ShowPageForRender(4);
                    PumpIdle();
                    Assert.Equal(Visibility.Visible, window.ResetPageButton.Visibility);
                    Assert.False(window.ResetPageButton.IsEnabled);
                    window.BlankManualBox.Text = "0.5";
                    PumpIdle();
                    Assert.True(window.ResetPageButton.IsEnabled);
                    ClickButton(window.ResetPageButton);
                    PumpIdle();
                    Assert.Equal("0.4", window.BlankManualBox.Text);
                    Assert.False(window.ResetPageButton.IsEnabled);

                    // ⑥ 大作业保护：默认值可恢复且恢复后灰显。
                    window.ShowPageForRender(5);
                    PumpIdle();
                    Assert.Equal(Visibility.Visible, window.ResetPageButton.Visibility);
                    Assert.False(window.ResetPageButton.IsEnabled);
                    window.HealthGateBox.IsChecked = false;
                    PumpIdle();
                    Assert.True(window.ResetPageButton.IsEnabled);
                    ClickButton(window.ResetPageButton);
                    PumpIdle();
                    Assert.True(window.HealthGateBox.IsChecked == true);
                    Assert.False(window.ResetPageButton.IsEnabled);

                    // ⑦ 打印速度 / 打印机双面能力：按队列的标定档案没有统一默认，整页隐藏恢复按钮。
                    window.ShowPageForRender(6);
                    PumpIdle();
                    Assert.Equal(Visibility.Collapsed, window.ResetPageButton.Visibility);
                    Assert.Equal(Visibility.Visible, window.PageProfiles.Visibility);
                    Assert.NotNull(window.ProfilesHost.Content);
                    var profiles = window.ProfilesForTest;
                    Assert.NotNull(profiles);
                    // 「打印速度」页只显示速度/闸门与攒批行为，不显示双面能力卡片；按钮与标题也属于速度页。
                    Assert.Equal("打印速度（按打印队列档案）", window.ProfilesPageTitle.Text);
                    Assert.Equal(Visibility.Collapsed, profiles!.CapabilityCard.Visibility);
                    Assert.Equal(Visibility.Visible, profiles.SpeedCard.Visibility);
                    Assert.Equal(Visibility.Visible, profiles.BehaviorCard.Visibility);
                    Assert.Equal(Visibility.Collapsed, window.CalibrationWizardButton.Visibility);
                    window.ShowPageForRender(7);
                    PumpIdle();
                    Assert.Equal(Visibility.Collapsed, window.ResetPageButton.Visibility);
                    Assert.Equal(Visibility.Visible, window.PageProfiles.Visibility);
                    Assert.NotNull(window.ProfilesHost.Content);
                    // 「打印机双面能力」页只显示能力/手动页序卡片，并保留实机校准/验证向导入口。
                    Assert.Equal("打印机双面能力（按打印队列）", window.ProfilesPageTitle.Text);
                    Assert.Equal(Visibility.Visible, profiles.CapabilityCard.Visibility);
                    Assert.Equal(Visibility.Collapsed, profiles.SpeedCard.Visibility);
                    Assert.Equal(Visibility.Collapsed, profiles.BehaviorCard.Visibility);
                    Assert.Equal(Visibility.Visible, window.CalibrationWizardButton.Visibility);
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

    [Fact]
    public void Settings_apply_saves_all_pages_without_closing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-m1-settings-apply-" + Guid.NewGuid().ToString("N"));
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
                    // 改两个不同页面，点「应用」应一次性保存所有页、不弹框、不关闭设置窗。
                    window.ShowPageForRender(3);
                    PumpIdle();
                    window.ScaleModeBox.SelectedValue = "actual";
                    window.ShowPageForRender(4);
                    PumpIdle();
                    window.BlankManualBox.Text = "0.5";
                    PumpIdle();
                    ClickButton(window.ApplyButton);
                    PumpIdle();

                    var saved = PrintConfigStore.Read(configPath);
                    Assert.Equal("actual", saved.GetString(SettingKeys.ScaleMode));
                    Assert.Equal(0.5, saved.Root[SettingKeys.BlankSplitThresholdManual]!.GetValue<double>(), 6);
                    Assert.True(window.IsVisible, "点「应用」后设置窗应保持打开");
                    Assert.Contains("已应用 2 项", window.FooterHint.Text);
                    // 已应用的 0.5 仍偏离默认 0.4：恢复按钮保持可用，可再恢复默认。
                    Assert.True(window.ResetPageButton.IsEnabled);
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

    private static void ClickButton(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    [Fact]
    public void Radio_indicator_is_18px_with_centered_10px_dot_and_keeps_ring_neutral_when_checked()
    {
        RunSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            EnsureWpfResources(app);
            var radio = new RadioButton { Content = "TEST", IsChecked = true };
            radio.ApplyTemplate();
            radio.Measure(new Size(200, 40));
            radio.Arrange(new Rect(0, 0, 200, 40));
            radio.UpdateLayout();
            var tab = new Grid { Children = { radio } };
            tab.Measure(new Size(200, 40));
            tab.Arrange(new Rect(0, 0, 200, 40));
            tab.UpdateLayout();
            radio.ApplyTemplate();
            var ring = Assert.IsType<Ellipse>(radio.Template.FindName("ring", radio));
            var dot = Assert.IsType<Ellipse>(radio.Template.FindName("dot", radio));
            Assert.Equal(18, ring.Width);
            Assert.Equal(18, ring.Height);
            Assert.Equal(10, dot.Width);
            Assert.Equal(10, dot.Height);
            Assert.Equal(HorizontalAlignment.Center, dot.HorizontalAlignment);
            Assert.Equal(VerticalAlignment.Center, dot.VerticalAlignment);
            Assert.Equal(Visibility.Visible, dot.Visibility);
            var border = (SolidColorBrush)app.FindResource("RadioBorderBrush");
            Assert.Equal(border.Color, ((SolidColorBrush)ring.Stroke).Color);
        });
    }

    [Fact]
    public void Mouse_wheel_over_combo_in_scrolling_panel_never_changes_selection_and_scrolls_outer_panel()
    {
        RunSta(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            EnsureWpfResources(app);
            var stack = new StackPanel();
            var combo = new ComboBox { Width = 180 };
            for (var i = 0; i < 6; i++) combo.Items.Add(new ComboBoxItem { Content = "选项 " + i });
            combo.SelectedIndex = 2;
            stack.Children.Add(new Border { Height = 60 });
            stack.Children.Add(combo);
            stack.Children.Add(new Border { Height = 600 });
            var viewer = new ScrollViewer { Width = 260, Height = 120, Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var window = new Window
            {
                Width = 300, Height = 160, Content = viewer, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
            };
            try
            {
                SmoothScroll.Attach(window);
                window.Show();
                window.UpdateLayout();
                PumpIdle();
                Assert.True(viewer.ScrollableHeight > 100, $"ScrollableHeight={viewer.ScrollableHeight}");
                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = combo,
                };
                combo.RaiseEvent(wheel);
                Assert.True(wheel.Handled);
                Assert.Equal(2, combo.SelectedIndex);
                var until = Stopwatch.StartNew();
                while (until.ElapsedMilliseconds < 260)
                {
                    var frame = new DispatcherFrame();
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                    timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
                    timer.Start();
                    Dispatcher.PushFrame(frame);
                    Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);
                }
                Assert.Equal(2, combo.SelectedIndex);
                Assert.True(viewer.VerticalOffset > 0, "滚轮应滚动外层滚动面板，实际 offset=0");
            }
            finally
            {
                window.Close();
            }
        });
    }
}
