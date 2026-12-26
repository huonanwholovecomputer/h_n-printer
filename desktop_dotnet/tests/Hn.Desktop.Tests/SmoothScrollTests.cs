using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Hn.Desktop.Interaction;
using Xunit;

namespace Hn.Desktop.Tests;

/// <summary>平滑滚轮行为回归：缓存动画步进、180ms 内到达目标、每格 60px、边界钳制。</summary>
public class SmoothScrollTests
{
    private static void PumpFor(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    [Fact]
    public void Wheel_scroll_animates_with_ease_out_cubic_and_clamps_to_bounds()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var content = new Border { Height = 2000 };
                var viewer = new ScrollViewer
                {
                    Width = 300,
                    Height = 200,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Content = content,
                };
                viewer.Measure(new Size(300, 200));
                viewer.Arrange(new Rect(0, 0, 300, 200));
                viewer.UpdateLayout();
                Assert.True(viewer.ScrollableHeight > 1000, $"ScrollableHeight={viewer.ScrollableHeight}");

                // 一格滚轮：目标 = 3 倍步长 = 60px；动画应在 180ms 内到达且中间值位于 (0, 60) 表示缓动而非瞬跳。
                Assert.True(SmoothScroll.SmoothWheel(viewer, -120));
                Assert.True(viewer.VerticalOffset < 1.0, $"起步不应瞬跳，实际 {viewer.VerticalOffset}");
                PumpFor(70);
                var mid = viewer.VerticalOffset;
                Assert.InRange(mid, 1.0, 59.9);
                PumpFor(220);
                Assert.Equal(60.0, viewer.VerticalOffset, 1);

                // 连续大滚动到底：钳制到 ScrollableHeight。
                Assert.True(SmoothScroll.SmoothWheel(viewer, -120 * 1000));
                PumpFor(260);
                Assert.Equal(viewer.ScrollableHeight, viewer.VerticalOffset, 1);

                // 再向上大幅滚动：回到顶部，不出现负偏移。
                Assert.True(SmoothScroll.SmoothWheel(viewer, 120 * 1000));
                PumpFor(260);
                Assert.Equal(0.0, viewer.VerticalOffset, 1);

                // 不可滚动区域不接管（交回默认处理）。
                var fixedViewer = new ScrollViewer { Width = 100, Height = 100, Content = new Border { Height = 20 } };
                fixedViewer.Measure(new Size(100, 100));
                fixedViewer.Arrange(new Rect(0, 0, 100, 100));
                fixedViewer.UpdateLayout();
                Assert.Equal(0, fixedViewer.ScrollableHeight);
                Assert.False(SmoothScroll.SmoothWheel(fixedViewer, -120));
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "平滑滚动 STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }

        return null;
    }

    [Fact]
    public void Log_list_and_log_textbox_consume_wheel_and_animate_their_own_scroll_viewer()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var host = new Grid { Width = 320, Height = 140 };
                var list = new ListBox { Width = 300, Height = 120 };
                for (var i = 0; i < 40; i++) list.Items.Add("log line " + i);
                host.Children.Add(list);
                host.Measure(new Size(320, 140));
                host.Arrange(new Rect(0, 0, 320, 140));
                host.UpdateLayout();
                list.ApplyTemplate();
                list.UpdateLayout();
                var listViewer = FindDescendant<ScrollViewer>(list);
                Assert.NotNull(listViewer);
                Assert.True(listViewer!.ScrollableHeight > 0, $"ListBox ScrollableHeight={listViewer.ScrollableHeight}");
                SmoothScroll.Enable(list);
                var listWheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = list,
                };
                list.RaiseEvent(listWheel);
                Assert.True(listWheel.Handled);
                PumpFor(260);
                Assert.InRange(listViewer.VerticalOffset, 2.9, 3.1);

                // 日志管理窗右侧只读 TextBox：滚轮应由 TextBox 内部 ScrollViewer 平滑消费，而不是落到别处。
                var textBox = new TextBox
                {
                    Width = 300,
                    Height = 120,
                    AcceptsReturn = true,
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.NoWrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    Text = string.Join(Environment.NewLine, Enumerable.Range(0, 120).Select(i => "log line " + i)),
                };
                host.Children.Clear();
                host.Children.Add(textBox);
                host.Measure(new Size(320, 140));
                host.Arrange(new Rect(0, 0, 320, 140));
                textBox.ApplyTemplate();
                textBox.UpdateLayout();
                var textViewer = FindDescendant<ScrollViewer>(textBox);
                Assert.NotNull(textViewer);
                Assert.True(textViewer!.ScrollableHeight > 0, $"TextBox ScrollableHeight={textViewer.ScrollableHeight}");
                SmoothScroll.Enable(textBox);
                var textWheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = textBox,
                };
                textBox.RaiseEvent(textWheel);
                Assert.True(textWheel.Handled);
                PumpFor(260);
                // TextBox 内部 ScrollViewer 同样是 CanContentScroll=true（按行计），每格平滑滚 3 行。
                Assert.InRange(textViewer.VerticalOffset, 2.9, 3.1);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "日志平滑滚动 STA 测试超时");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}
