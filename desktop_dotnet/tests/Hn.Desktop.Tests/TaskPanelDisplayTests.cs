using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Hn.Desktop.Batch;
using Hn.Persistence;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>右侧任务参数面板显示规则：未选中显示默认项、封面单独打印显隐/预填、缩放行与设置同源且灰控件不回写。</summary>
public class TaskPanelDisplayTests
{
    private static void RunScenario(string dir, ref Exception? failure)
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }

        var configPath = Path.Combine(dir, "print_config.json");
        File.WriteAllText(configPath,
            "{\"scale_mode\":\"percent\",\"scale_percent\":150,\"delivery_location\":\"TEST-A\",\"delivery_percentages\":{\"TEST-A\":25,\"TEST-B\":10}}",
            new UTF8Encoding(false));
        try
        {
            var window = new MainWindow(loadPreferences: false) { SprintDataDirectory = dir };
            try
            {
                // 未选中文件：下拉不空白，显示默认项但整组禁用。
                Assert.Equal(0, window.RowDuplexCombo.SelectedIndex);
                Assert.Equal(0, window.RowDuplexModeCombo.SelectedIndex);
                Assert.Equal(0, window.RowEngineCombo.SelectedIndex);
                Assert.Equal(0, window.RowDpiCombo.SelectedIndex);
                Assert.Equal(0, window.RowImageOrientationCombo.SelectedIndex);
                // 顶栏第二行对齐 Python：地点来自配置表并默认选中 delivery_location，百分比是只读展示。
                Assert.Equal("TEST-A", (window.DeliveryLocationBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Tag);
                Assert.Equal("25%", window.DeliveryPercentText.Text);
                // 空标签页首次添加时间显示「—」，直到真正加入第一个文件（对齐 Python）；打印发起同样默认「—」。
                Assert.Equal("首次添加：—　打印发起：—", window.ActiveTab.TimeText);
                Assert.False(window.EditGroup.IsEnabled);
                Assert.Equal(Visibility.Collapsed, window.SimplexPagesRow.Visibility);

                // 缩放行与 print_config 同源：即使无选区也展示配置值（禁用灰显），没有选区不可调。
                Assert.Equal(2, window.PanelScaleModeBox.SelectedIndex);
                Assert.Equal("150%", window.PanelScalePercentBox.Text);
                Assert.False(window.PanelScaleModeBox.IsEnabled);
                Assert.False(window.PanelScalePercentBox.IsEnabled);

                // 选中 PDF：逐文件 DPI 回显；缩放行可调；封面单独打印开关按文件值显隐，勾选预填 1。
                var row = new FileRow("TEST-panel.pdf") { PageCountText = "5", AgentDuplex = "on", AgentDpi = 300 };
                window.Files.Add(row);
                window.FileList.SelectedItem = row;
                PumpIdle();
                Assert.True(window.EditGroup.IsEnabled);
                Assert.Equal(2, window.RowDpiCombo.SelectedIndex);
                Assert.True(window.PanelScaleModeBox.IsEnabled);
                Assert.True(window.PanelScalePercentBox.IsEnabled);
                Assert.Equal(Visibility.Collapsed, window.SimplexPagesRow.Visibility);

                window.SimplexEnabledCheck.IsChecked = true;
                PumpIdle();
                Assert.Equal("1", row.SimplexPages);
                Assert.Equal(Visibility.Visible, window.SimplexPagesRow.Visibility);
                window.SimplexEnabledCheck.IsChecked = false;
                PumpIdle();
                Assert.Equal("", row.SimplexPages);
                Assert.Equal(Visibility.Collapsed, window.SimplexPagesRow.Visibility);

                // 切到非自定义缩放：只写 scale_mode，灰掉的百分比不回写（原 150 保留）。
                window.PanelScaleModeBox.SelectedIndex = 0;
                PumpIdle();
                var afterFit = JsonNode.Parse(File.ReadAllText(configPath))!;
                Assert.Equal("fit", afterFit["scale_mode"]!.GetValue<string>());
                Assert.Equal(150, afterFit["scale_percent"]!.GetValue<int>());
                Assert.False(window.PanelScalePercentBox.IsEnabled);

                // 自定义百分比：失焦提交并写盘。
                window.PanelScaleModeBox.SelectedIndex = 2;
                PumpIdle();
                Assert.True(window.PanelScalePercentBox.IsEnabled);
                window.PanelScalePercentBox.Text = "250%";
                window.PanelScalePercentBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                PumpIdle();
                var afterPercent = JsonNode.Parse(File.ReadAllText(configPath))!;
                Assert.Equal("percent", afterPercent["scale_mode"]!.GetValue<string>());
                Assert.Equal(250, afterPercent["scale_percent"]!.GetValue<int>());
                Assert.Equal("250%", window.PanelScalePercentBox.Text);

                // 非文件名列自适应内容宽度（对齐 Python ResizeToContents）：费用长文本加宽，清空后缩回表头宽度。
                var costWidth = window.FileList.Columns[7].Width.Value;
                Assert.True(costWidth > 100, $"费用列未按内容加宽：{costWidth}");
                window.Files.Clear();
                PumpIdle();
                var costWidthEmpty = window.FileList.Columns[7].Width.Value;
                Assert.True(costWidthEmpty < costWidth, $"清空后费用列未缩回：有数据 {costWidth}，空表 {costWidthEmpty}");
            }
            finally
            {
                window.DisposeForSelfTest();
            }
        }
        catch (Exception exception)
        {
            failure = exception;
        }
    }

    private static void PumpIdle() =>
        Dispatcher.CurrentDispatcher.Invoke(new Action(() => { }), DispatcherPriority.ApplicationIdle);

    [Fact]
    public void Task_panel_defaults_placeholders_simplex_and_scale_follow_display_rules()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-task-panel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            Exception? inner = null;
            try { RunScenario(dir, ref inner); }
            finally { try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            failure = inner;
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "任务参数面板显示规则 STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}
