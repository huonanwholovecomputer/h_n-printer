using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using Hn.Desktop.Interaction;
using Hn.Desktop.Themes;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 统一自绘消息/确认框：替换原生 MessageBox.Show；按钮文字、默认/取消键、图标与长文本滚动行为，
/// 以及产品源码中不再残留原生 MessageBox.Show 调用。
/// </summary>
public sealed class AppMessageDialogTests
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

    private static void EnsureWpfResources()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (app.Resources.MergedDictionaries.Count == 0)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml") });
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml") });
        }
        ThemeManager.ApplyDark(app, false);
    }

    [Fact]
    public void Product_sources_no_longer_call_native_MessageBox_Show()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "desktop_dotnet", "src")))
        {
            root = root.Parent;
        }
        Assert.NotNull(root);
        var sourceRoot = Path.Combine(root!.FullName, "desktop_dotnet", "src");
        var native = new Regex(@"(?<!App)MessageBox\.Show\s*\(");
        var offenders = Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .SelectMany(path => File.ReadLines(path).Select((line, index) => (path, line, number: index + 1)))
            .Where(item => native.IsMatch(item.line))
            .Select(item => $"{item.path}:{item.number}")
            .ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void Ok_dialog_uses_themed_single_button_and_information_icon()
    {
        RunSta(() =>
        {
            EnsureWpfResources();
            var dialog = new AppMessageDialog("一段提示正文。", "关于", MessageBoxButton.OK, MessageBoxImage.Information, MessageBoxResult.None);
            Assert.Equal("关于", dialog.Title);
            Assert.Equal("关于", dialog.HeadingText.Text);
            Assert.Equal("一段提示正文。", dialog.MessageText.Text);
            Assert.Equal("确定", dialog.ConfirmButton.Content);
            Assert.Equal(Visibility.Collapsed, dialog.CancelButton.Visibility);
            Assert.True(dialog.ConfirmButton.IsDefault);
            Assert.True(dialog.ConfirmButton.IsCancel);
            Assert.False(dialog.CancelButton.IsDefault);
            Assert.Equal("i", dialog.IconGlyph.Text);
            Assert.Equal(ResizeMode.NoResize, dialog.ResizeMode);
            Assert.Equal(MessageBoxResult.OK, dialog.Result);

            Click(dialog.ConfirmButton);
            Assert.Equal(MessageBoxResult.OK, dialog.Result);
        });
    }

    [Fact]
    public void YesNo_dialog_uses_confirm_cancel_labels_and_safe_default_result()
    {
        RunSta(() =>
        {
            EnsureWpfResources();
            var dialog = new AppMessageDialog("确定放弃吗？", "确认放弃整叠", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            Assert.Equal("确定", dialog.ConfirmButton.Content);
            Assert.Equal("取消", dialog.CancelButton.Content);
            Assert.Equal(Visibility.Visible, dialog.ConfirmButton.Visibility);
            Assert.Equal(Visibility.Visible, dialog.CancelButton.Visibility);
            Assert.False(dialog.ConfirmButton.IsDefault);
            Assert.True(dialog.CancelButton.IsDefault);
            Assert.True(dialog.CancelButton.IsCancel);
            Assert.Equal("!", dialog.IconGlyph.Text);
            Assert.Equal(MessageBoxResult.No, dialog.Result);

            // 点 X / 取消：保持安全默认 No。
            dialog.Close();
            Assert.Equal(MessageBoxResult.No, dialog.Result);

            var yesDialog = new AppMessageDialog("继续吗？", "确认继续", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.Yes);
            Assert.True(yesDialog.ConfirmButton.IsDefault);
            Assert.True(yesDialog.CancelButton.IsCancel);
            Assert.False(yesDialog.CancelButton.IsDefault);
            Assert.Equal("?", yesDialog.IconGlyph.Text);
            Click(yesDialog.ConfirmButton);
            Assert.Equal(MessageBoxResult.Yes, yesDialog.Result);

            var okCancel = new AppMessageDialog("确认打印？", "请确认打印", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            Assert.False(okCancel.ConfirmButton.IsDefault);
            Assert.True(okCancel.CancelButton.IsDefault);
            Assert.Equal(MessageBoxResult.Cancel, okCancel.Result);
            Click(okCancel.CancelButton);
            Assert.Equal(MessageBoxResult.Cancel, okCancel.Result);

            var okCancelConfirm = new AppMessageDialog("确认打印？", "请确认打印", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
            Click(okCancelConfirm.ConfirmButton);
            Assert.Equal(MessageBoxResult.OK, okCancelConfirm.Result);
        });
    }

    [Fact]
    public void Long_message_scrolls_inside_dialog_and_buttons_stay_visible()
    {
        RunSta(() =>
        {
            EnsureWpfResources();
            var longText = string.Join("\n", Enumerable.Range(1, 80).Select(i => $"第 {i} 行：打印机返回了很长的诊断信息 TEST-DIAGNOSTIC-{i}"));
            var dialog = new AppMessageDialog(longText, "半成品补救", MessageBoxButton.OK, MessageBoxImage.Error, MessageBoxResult.None)
            {
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -20000,
                Top = -20000,
            };
            try
            {
                Assert.Equal("×", dialog.IconGlyph.Text);
                dialog.Show();
                PumpIdle();
                dialog.UpdateLayout();
                Assert.True(dialog.MessageScroll.ScrollableHeight > 0, "长文本应在消息区内滚动");
                Assert.True(dialog.ActualHeight < 560, $"长文本不应把窗口撑出屏幕：{dialog.ActualHeight}");
                Assert.True(dialog.ConfirmButton.IsVisible);
                Assert.Equal(Visibility.Collapsed, dialog.CancelButton.Visibility);
            }
            finally
            {
                dialog.Close();
            }
        });
    }
}
