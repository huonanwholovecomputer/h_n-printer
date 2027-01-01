using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Hn.Desktop.Interaction;
using Hn.Desktop.Themes;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 可编辑下拉框（校准向导「选择要验证的打印队列」）：下拉选中项必须回显到输入框，直接输入也能写回 ComboBox.Text。
/// </summary>
public sealed class EditableComboBoxAndWizardTests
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

    [Fact]
    public void Calibration_wizard_queue_box_shows_selected_queue_and_accepts_typed_name()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hn-calib-queue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var configPath = Path.Combine(dir, "print_config.json");
        File.WriteAllText(configPath, "{\"printer_name\":\"TEST-Queue-A\"}", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(dir, "printer_profiles.json"),
            "{\"version\":1,\"profiles\":{\"TEST-Queue-B\":{}}}", new UTF8Encoding(false));
        try
        {
            RunSta(() =>
            {
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                EnsureWpfResources(app);
                var dialog = new PrinterCalibrationWizardDialog(configPath)
                {
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000,
                    Top = -20000,
                };
                try
                {
                    dialog.Show();
                    PumpIdle();
                    var queueBox = dialog.QueueBox;
                    Assert.True(queueBox.IsEditable);
                    Assert.Equal(new[] { "TEST-Queue-A", "TEST-Queue-B" }, queueBox.Items.Cast<object>().Select(i => i?.ToString() ?? "").ToArray());
                    // 初始默认选中第一个队列：必须回显到输入框（之前模板缺 PART_EditableTextBox，始终空白）。
                    Assert.Equal("TEST-Queue-A", queueBox.Text);

                    // 下拉选第二项：输入框文字跟随变化。
                    queueBox.SelectedIndex = 1;
                    PumpIdle();
                    Assert.Equal("TEST-Queue-B", queueBox.Text);

                    var editable = Assert.IsType<TextBox>(queueBox.Template.FindName("PART_EditableTextBox", queueBox));
                    Assert.Equal("TEST-Queue-B", editable.Text);

                    // 直接在输入框键入列表外的新队列名：ComboBox.Text 同步（向导后续读取 QueueBox.Text）。
                    editable.Text = "TEST-Queue-C";
                    PumpIdle();
                    Assert.Equal("TEST-Queue-C", queueBox.Text);
                }
                finally
                {
                    dialog.Close();
                }
            });
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
