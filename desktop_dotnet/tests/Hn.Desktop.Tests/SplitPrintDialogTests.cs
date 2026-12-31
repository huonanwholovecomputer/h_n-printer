using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Hn.Desktop.Interaction;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>
/// 拆单常驻窗状态机验收（2026-12-31 同步 Python verify_split_print_window.py）：
///   · 空白页拆单四阶段同一窗口：询问 → 打印单面组 → 取走确认 → 打印双面组；
///   · 大作业分块两阶段：正在打印第 k/N 块 → 第 k 块出完等确认开始下一块；
///   · 按钮回执/防重复、「以后不再问」、进度同步、关窗语义（询问=仍一次打完；取纸=照打；
///     打印中/等待下一块关窗无效）。
/// </summary>
public class SplitPrintDialogTests
{
    private static readonly SplitBlankAskPayload Ask = new(
        Hint: "共 268 张纸，其中 60 张有一面是空白（空白页率 22%，触发阈值：比例 ≥40% 或 张数 ≥30 张）。",
        Percent: 22.388059701492537,
        Sheets: 268,
        Blanks: 60,
        Singles: 1,
        Duplex: 1,
        ManualDuplex: true);

    private static void RunOnSta(Action scenario)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                if (app.Resources.MergedDictionaries.Count == 0)
                {
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Tokens.xaml"),
                    });
                    app.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/Hn.Desktop;component/Themes/Styles.xaml"),
                    });
                }

                scenario();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "SplitPrintDialog STA 测试超时");
        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException(failure.ToString());
        }
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static SplitPrintDialog NewDialog()
    {
        var dialog = new SplitPrintDialog
        {
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
        };
        dialog.Show();
        Pump();
        return dialog;
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Fact]
    public void Blank_flow_uses_same_window_and_emits_choices_with_close_semantics()
    {
        RunOnSta(() =>
        {
            var dialog = NewDialog();
            try
            {
                var splitChoices = new List<(string Choice, bool Remember)>();
                var pickupChoices = new List<bool>();
                dialog.SplitChoice += (choice, remember) => splitChoices.Add((choice, remember));
                dialog.PickupChoice += taken => pickupChoices.Add(taken);

                // 1) 询问
                dialog.ShowBlankAsk(Ask);
                Pump();
                Assert.Equal("blank", dialog.CurrentMode);
                Assert.Equal("ask", dialog.CurrentStage);
                Assert.Equal("这一单要拆成两次打印吗？", dialog.StatusTextValue);
                Assert.Contains("268", dialog.DetailTextValue);
                Assert.Contains("60", dialog.DetailTextValue);
                Assert.Contains("22%", dialog.DetailTextValue);
                Assert.Contains("张数 ≥30 张", dialog.DetailTextValue);
                Assert.Contains("只需单面的文件 1 个，需要双面的文件 1 个", dialog.DetailTextValue);
                Assert.Contains("确认拆单", dialog.StepsText);
                Assert.True(dialog.PrimaryButton.IsEnabled);
                Assert.Equal("拆成两次（推荐）", dialog.PrimaryText);
                Assert.Equal("仍一次打完", dialog.SecondaryText);
                Assert.Equal(Visibility.Visible, dialog.RememberCheck.Visibility);
                Assert.Equal(Visibility.Collapsed, dialog.ProgressBox.Visibility);

                // 拆成两次 + 记住
                dialog.RememberCheck.IsChecked = true;
                Click(dialog.PrimaryButton);
                Assert.Equal(new[] { ("split", true) }, splitChoices.ToArray());
                Assert.False(dialog.PrimaryButton.IsEnabled);
                Assert.True(dialog.IsBusy);
                Assert.Equal(Visibility.Collapsed, dialog.SecondaryButton.Visibility);
                Click(dialog.PrimaryButton); // 防重复回执
                Assert.Single(splitChoices);

                // 2) 正在打印第 1/2 批
                dialog.ShowBlankPrinting("simplex", new SplitBlankPrintingPayload(1, 60), TimeSpan.FromSeconds(18));
                Pump();
                Assert.Equal("printing_simplex", dialog.CurrentStage);
                Assert.Contains("正在打印第 1/2 批：只需单面的文件", dialog.StatusTextValue);
                Assert.Contains("1 个文件 · 共 60 张纸", dialog.DetailTextValue);
                Assert.Equal(Visibility.Visible, dialog.ProgressBox.Visibility);
                Assert.Contains("已用 00:18", dialog.ElapsedText.Text);
                dialog.SetProgress(34, 476);
                Assert.Equal(476, dialog.ProgressBar.Maximum);
                Assert.Equal(34, dialog.ProgressBar.Value);
                Assert.Equal("已送 34 / 476 面", dialog.ProgressText.Text);
                Assert.False(dialog.PrimaryButton.IsEnabled);
                Assert.Contains("正在打印", dialog.PrimaryText);

                // 打印中关窗无效：窗口还在、阶段不变、不发任何回执
                dialog.Close();
                Pump();
                Assert.True(dialog.IsVisible);
                Assert.Equal("printing_simplex", dialog.CurrentStage);
                Assert.Single(splitChoices);
                Assert.Empty(pickupChoices);

                // 3) 取纸确认（同一窗口，进度条收起）
                dialog.ShowBlankPickup(new SplitBlankPickupPayload(1, 60, ManualDuplex: true));
                Pump();
                Assert.Equal("pickup", dialog.CurrentStage);
                Assert.Equal(Visibility.Collapsed, dialog.ProgressBox.Visibility);
                Assert.Equal("已取走，开始打印双面文件", dialog.PrimaryText);
                Assert.Equal("还没取走，照打", dialog.SecondaryText);
                Assert.True(dialog.PrimaryButton.IsEnabled);
                Assert.Contains("单面组已打完", dialog.StatusTextValue);
                Click(dialog.PrimaryButton);
                Assert.Equal(new[] { true }, pickupChoices.ToArray());
                Click(dialog.PrimaryButton); // 防重复
                Assert.Single(pickupChoices);

                // 4) 正在打印第 2/2 批
                dialog.ShowBlankPrinting("rest", new SplitBlankPrintingPayload(1, 208), TimeSpan.FromSeconds(102));
                dialog.SetProgress(196, 476);
                Pump();
                Assert.Equal("printing_rest", dialog.CurrentStage);
                Assert.Contains("正在打印第 2/2 批：需要双面的文件", dialog.StatusTextValue);
                Assert.Contains("1 个文件 · 共 208 张纸", dialog.DetailTextValue);
                Assert.Equal("已送 196 / 476 面", dialog.ProgressText.Text);
                Assert.Contains("手动双面打印", dialog.HintTextValue);
            }
            finally
            {
                dialog.CloseForShutdown();
                Pump();
            }

            // 新窗口：副按钮「仍一次打完」与关窗 = still whole
            var d2 = NewDialog();
            try
            {
                var choices = new List<(string, bool)>();
                d2.SplitChoice += (choice, remember) => choices.Add((choice, remember));
                d2.ShowBlankAsk(Ask);
                Pump();
                Click(d2.SecondaryButton);
                Assert.Equal(new[] { ("whole", false) }, choices.ToArray());
                Assert.False(d2.IsVisible);
            }
            finally
            {
                d2.CloseForShutdown();
                Pump();
            }

            var d3 = NewDialog();
            try
            {
                var choices = new List<(string, bool)>();
                d3.SplitChoice += (choice, remember) => choices.Add((choice, remember));
                d3.ShowBlankAsk(Ask);
                Pump();
                d3.Close(); // X / Esc
                Pump();
                Assert.Equal(new[] { ("whole", false) }, choices.ToArray());
                Assert.False(d3.IsVisible);
            }
            finally
            {
                d3.CloseForShutdown();
                Pump();
            }

            // 取纸副按钮「还没取走，照打」与关窗 = taken false（继续打印、不扣台账）
            var d4 = NewDialog();
            try
            {
                var picks = new List<bool>();
                d4.PickupChoice += taken => picks.Add(taken);
                d4.ShowBlankPickup(new SplitBlankPickupPayload(1, 60, ManualDuplex: true));
                Pump();
                Click(d4.SecondaryButton);
                Assert.Equal(new[] { false }, picks.ToArray());
                Assert.Contains("未取走", d4.PrimaryText);
            }
            finally
            {
                d4.CloseForShutdown();
                Pump();
            }

            var d5 = NewDialog();
            try
            {
                var picks = new List<bool>();
                d5.PickupChoice += taken => picks.Add(taken);
                d5.ShowBlankPickup(new SplitBlankPickupPayload(1, 60, ManualDuplex: true));
                Pump();
                d5.Close();
                Pump();
                Assert.Equal(new[] { false }, picks.ToArray());
                Assert.False(d5.IsVisible);
            }
            finally
            {
                d5.CloseForShutdown();
                Pump();
            }
        });
    }

    [Fact]
    public void Big_job_flow_waits_for_click_and_reuses_same_window()
    {
        RunOnSta(() =>
        {
            var dialog = NewDialog();
            try
            {
                var chunks = new List<bool>();
                dialog.ChunkContinue += go => chunks.Add(go);

                dialog.ShowBigJobPrinting(new SplitBigJobPrintingPayload(1, 6, 40, 220), TimeSpan.FromSeconds(12));
                dialog.SetProgress(18, 220);
                Pump();
                Assert.Equal("big_job", dialog.CurrentMode);
                Assert.Equal("big_printing", dialog.CurrentStage);
                Assert.Equal("大作业分块打印", dialog.TitleText.Text);
                Assert.Contains("● 第1块", dialog.StepsText);
                Assert.Contains("○ 第6块", dialog.StepsText);
                Assert.Contains("正在打印第 1 / 6 块（本块 40 面）", dialog.StatusTextValue);
                Assert.Contains("整单共 220 面，超过阈值后自动分为 6 块", dialog.DetailTextValue);
                Assert.Contains("已用 00:12", dialog.ElapsedText.Text);
                Assert.Equal("已送 18 / 220 面", dialog.ProgressText.Text);
                Assert.False(dialog.PrimaryButton.IsEnabled);
                Assert.Equal(Visibility.Visible, dialog.ProgressBox.Visibility);

                dialog.Close();
                Pump();
                Assert.True(dialog.IsVisible);
                Assert.Equal("big_printing", dialog.CurrentStage);

                dialog.ShowBigJobWait(new SplitBigJobWaitPayload(1, 6, 2, 40, 40, 220, Drained: true));
                dialog.SetProgress(40, 220);
                Pump();
                Assert.Equal("big_wait", dialog.CurrentStage);
                Assert.Contains("√ 第1块", dialog.StepsText);
                Assert.Contains("◆ 第2块", dialog.StepsText);
                Assert.Equal("第 1 / 6 块已出完（40 面）", dialog.StatusTextValue);
                Assert.Contains("第 2 / 6 块，40 面", dialog.DetailTextValue);
                Assert.Equal("开始打印第 2 / 6 块", dialog.PrimaryText);
                Assert.Equal(Visibility.Collapsed, dialog.SecondaryButton.Visibility);
                Assert.Equal(Visibility.Collapsed, dialog.ElapsedText.Visibility);
                Assert.Equal(Visibility.Visible, dialog.ProgressBox.Visibility);
                Assert.True(dialog.PrimaryButton.IsEnabled);

                // 等确认下一块时关窗无效
                dialog.Close();
                Pump();
                Assert.True(dialog.IsVisible);
                Assert.Equal("big_wait", dialog.CurrentStage);
                Assert.Empty(chunks);

                Click(dialog.PrimaryButton);
                Assert.Equal(new[] { true }, chunks.ToArray());
                Assert.False(dialog.PrimaryButton.IsEnabled);
                Assert.Contains("正在开始打印第 2 块", dialog.PrimaryText);

                dialog.Finish();
                Assert.False(dialog.IsVisible);
                Assert.Equal("done", dialog.CurrentStage);
                Assert.Equal("idle", dialog.CurrentMode);

                // 复用同一对象：再开空白拆单询问
                dialog.ShowBlankAsk(Ask);
                Assert.Equal("ask", dialog.CurrentStage);
                Assert.Equal("blank", dialog.CurrentMode);
            }
            finally
            {
                dialog.CloseForShutdown();
                Pump();
            }
        });
    }
}
