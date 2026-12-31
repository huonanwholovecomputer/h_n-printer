using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Hn.Station.Console;

/// <summary>
/// 平滑滚轮滚动（复用 M1 口径）：每格 3 倍步长（列表按项 3 项 / 普通区域 60px），
/// 180ms OutCubic 缓动；未展开的 ComboBox 上用滚轮只滚外层、绝不改动选中值。
/// </summary>
public static class SmoothScroll
{
    private const double StepPerNotch = 60.0;
    private const double DurationMs = 180.0;

    private static readonly ConditionalWeakTable<Window, object> AttachedWindows = new();
    private static readonly ConditionalWeakTable<FrameworkElement, object> AttachedElements = new();
    private static readonly ConditionalWeakTable<ScrollViewer, SmoothState> States = new();
    private static bool _globalInstalled;

    public static void InstallGlobal()
    {
        if (_globalInstalled) return;
        _globalInstalled = true;
        EventManager.RegisterClassHandler(
            typeof(Window),
            FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window window) Attach(window);
            }));
        if (Application.Current is { } app)
        {
            foreach (Window window in app.Windows) Attach(window);
        }
    }

    public static void Attach(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        if (AttachedWindows.TryGetValue(window, out _)) return;
        AttachedWindows.Add(window, new object());
        window.PreviewMouseWheel += OnWindowPreviewMouseWheel;
    }

    public static void Enable(FrameworkElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (AttachedElements.TryGetValue(element, out _)) return;
        AttachedElements.Add(element, new object());
        element.PreviewMouseWheel += OnElementPreviewMouseWheel;
        if (element is Window window) Attach(window);
    }

    private static void OnWindowPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || e.OriginalSource is not DependencyObject source) return;
        var target = FindScrollableAncestor(source);
        if (IsInsideClosedCombo(source))
        {
            if (target is not null) SmoothWheel(target, e.Delta);
            e.Handled = true;
            return;
        }

        if (target is not null && SmoothWheel(target, e.Delta)) e.Handled = true;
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

        if (target is not null && SmoothWheel(target, e.Delta)) e.Handled = true;
    }

    internal static bool IsInsideClosedCombo(DependencyObject source)
    {
        for (var node = source; node is not null; node = ParentOf(node))
        {
            if (node is ComboBox combo) return !combo.IsDropDownOpen;
        }
        return false;
    }

    internal static bool SmoothWheel(ScrollViewer sv, int delta)
    {
        if (delta == 0 || sv.ScrollableHeight <= 0) return false;
        var current = sv.VerticalOffset;
        var step = sv.CanContentScroll ? 3.0 : StepPerNotch;
        var target = Math.Clamp(current - delta / 120.0 * step, 0, sv.ScrollableHeight);
        var state = States.GetValue(sv, viewer => new SmoothState(viewer));
        if (Math.Abs(target - current) < 0.01)
        {
            state.Stop();
            return true;
        }

        state.Start(current, target);
        return true;
    }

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
            _timer = new DispatcherTimer(DispatcherPriority.Input, target.Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(15),
            };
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

            var eased = 1.0 - Math.Pow(1.0 - progress, 3);
            _target.ScrollToVerticalOffset(_from + (_to - _from) * eased);
        }
    }
}
