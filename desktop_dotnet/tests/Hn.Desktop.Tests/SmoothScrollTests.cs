using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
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
}
