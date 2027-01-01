using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Hn.Desktop.Interaction;

/// <summary>
/// 全窗口平滑滚轮滚动（对齐 Python <c>_enable_smooth_scroll</c>）：
///   · 窗口级 PreviewMouseWheel 找到指针下最近的可纵向滚动 ScrollViewer（DataGrid/ListBox 模板内、设置页、日志区、内嵌表单）；
///   · 拦截默认整段跳行，按 Python 口径每 120 单位滚轮 = 3 倍步长（这里 60px/格）并限制在 0..ScrollableHeight；
///   · 180ms OutCubic 缓动，窗口内每个 ScrollViewer 独立状态；连续滚轮从当前位置重新起动画（不叠加跳变）；
///   · 仅纵向滚轮；无纵向可滚动量时不拦截，交给默认行为/外层滚动。
/// </summary>
internal static class SmoothScroll
{
    private const double StepPerNotch = 60.0;
    private const double DurationMs = 180.0;

    private static readonly ConditionalWeakTable<Window, object> AttachedWindows = new();
    private static readonly ConditionalWeakTable<FrameworkElement, object> AttachedElements = new();
    private static readonly ConditionalWeakTable<ScrollViewer, SmoothState> States = new();
    private static bool _globalInstalled;

    /// <summary>正常启动时安装一次：所有已存在与之后 Loaded 的 Window 都接入平滑滚轮。</summary>
    public static void InstallGlobal()
    {
        if (_globalInstalled) return;
        _globalInstalled = true;
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnAnyWindowLoaded));
        if (Application.Current is { } app)
        {
            foreach (Window window in app.Windows) Attach(window);
        }
    }

    private static void OnAnyWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window) Attach(window);
    }

    /// <summary>给指定窗口挂上冒泡前的 PreviewMouseWheel 处理器（幂等）。</summary>
    internal static void Attach(Window window)
    {
        if (AttachedWindows.TryGetValue(window, out _)) return;
        AttachedWindows.Add(window, new object());
        window.PreviewMouseWheel += OnWindowPreviewMouseWheel;
    }

    private static void OnWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0) return;
        if (e.OriginalSource is not DependencyObject source) return;
        // 多行文本框（日志正文等）用原生滚轮：即时、逐行、带焦点跟随，避免平滑动画在位移文本上迟滞/丢步。
        if (IsInsideTextBox(source)) return;
        var target = FindScrollableAncestor(source);
        // 滚动面板内的下拉框/数值控件：鼠标滚轮只允许滚动外层，绝不改动控件当前值
        // （对齐 Python _disable_combo_wheel / verify_default_task_and_scroll_ux.py）。
        if (IsInsideClosedCombo(source))
        {
            if (target is not null) SmoothWheel(target, e.Delta);
            e.Handled = true;
            return;
        }
        if (target is null) return;
        if (SmoothWheel(target, e.Delta))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// 给日志列表/日志正文等控件显式接入平滑滚轮：直接从该控件模板内找可纵向滚动 ScrollViewer，
    /// 不依赖 OriginalSource 的父链（TextBlock Inline / TextBoxView / 虚拟化列表也能稳定命中）。
    /// </summary>
    internal static void Enable(FrameworkElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (AttachedElements.TryGetValue(element, out _)) return;
        AttachedElements.Add(element, new object());
        element.PreviewMouseWheel += OnElementPreviewMouseWheel;
        if (element is Window window) Attach(window);
    }

    private static void OnElementPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || sender is not DependencyObject root) return;
        var target = FindScrollableDescendant(root);
        if (target is null && e.OriginalSource is DependencyObject source) target = FindScrollableAncestor(source);
        if (e.OriginalSource is DependencyObject wheelSource && IsInsideClosedCombo(wheelSource))
        {
            if (target is not null) SmoothWheel(target, e.Delta);
            e.Handled = true;
            return;
        }
        if (target is not null && SmoothWheel(target, e.Delta))
        {
            e.Handled = true;
        }
    }

    /// <summary>滚轮落点是否位于一个未展开的 ComboBox 内（展开时滚动下拉项应归控件自身）。</summary>
    private static bool IsInsideClosedCombo(DependencyObject source)
    {
        for (var node = source; node is not null; node = ParentOf(node))
        {
            if (node is ComboBox combo) return !combo.IsDropDownOpen;
        }
        return false;
    }

    private static bool IsInsideTextBox(DependencyObject source)
    {
        for (var node = source; node is not null; node = ParentOf(node))
        {
            if (node is TextBoxBase) return true;
        }
        return false;
    }

    internal static bool DefersToNativeTextBox(DependencyObject source) => IsInsideTextBox(source);

    private static ScrollViewer? FindScrollableDescendant(DependencyObject root)
    {
        if (root is ScrollViewer self && self.ScrollableHeight > 0) return self;
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            var count = VisualTreeHelper.GetChildrenCount(node);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(node, i);
                if (child is null) continue;
                if (child is ScrollViewer sv && sv.ScrollableHeight > 0) return sv;
                queue.Enqueue(child);
            }
        }

        return null;
    }

    private static ScrollViewer? FindScrollableAncestor(DependencyObject source)
    {
        for (var node = source; node is not null; node = ParentOf(node))
        {
            if (node is ScrollViewer sv && sv.ScrollableHeight > 0 && sv.IsVisible) return sv;
        }

        return null;
    }

    private static DependencyObject? ParentOf(DependencyObject node)
    {
        if (node is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            return VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node);
        }

        if (node is FrameworkContentElement content) return content.Parent;
        return LogicalTreeHelper.GetParent(node);
    }

    /// <summary>按滚轮 delta 启动/续接缓动；返回是否已接管（可滚动时）。</summary>
    internal static bool SmoothWheel(ScrollViewer sv, int delta)
    {
        if (delta == 0 || sv.ScrollableHeight <= 0) return false;
        var current = sv.VerticalOffset;
        // 列表（ListBox/DataGrid 虚拟化）的 ScrollViewer.CanContentScroll=true 时偏移单位是「项」而非像素：
        // 每格 3 项（对齐 Python vbar.singleStep()×3），否则固定 60px 会把一整段日志直接拉到底/顶，看似没有平滑。
        var step = sv.CanContentScroll ? 3.0 : StepPerNotch;
        var target = Math.Clamp(current - delta / 120.0 * step, 0, sv.ScrollableHeight);
        var state = States.GetValue(sv, viewer => new SmoothState(viewer));
        if (Math.Abs(target - current) < 0.01)
        {
            // 已到顶/底：吞掉事件避开系统整段滚动，但不启动空动画。
            state.Stop();
            return true;
        }

        state.Start(current, target);
        return true;
    }

    private sealed class SmoothState
    {
        private readonly ScrollViewer _target;
        private readonly DispatcherTimer _timer;
        private readonly Stopwatch _clock = new();
        private double _from;
        private double _to;

        public SmoothState(ScrollViewer target)
        {
            _target = target;
            _timer = new DispatcherTimer(DispatcherPriority.Input, target.Dispatcher) { Interval = TimeSpan.FromMilliseconds(15) };
            _timer.Tick += OnTick;
        }

        public void Start(double from, double to)
        {
            _from = from;
            _to = to;
            _timer.Stop();
            _clock.Restart();
            _timer.Start();
        }

        public void Stop()
        {
            _timer.Stop();
            _clock.Stop();
        }

        private void OnTick(object? sender, EventArgs e)
        {
            var progress = _clock.Elapsed.TotalMilliseconds / DurationMs;
            if (progress >= 1.0)
            {
                Stop();
                _target.ScrollToVerticalOffset(_to);
                return;
            }

            // OutCubic：先快后慢，与 Python QEasingCurve.OutCubic 同曲线。
            var eased = 1.0 - Math.Pow(1.0 - progress, 3);
            _target.ScrollToVerticalOffset(_from + (_to - _from) * eased);
        }
    }
}
