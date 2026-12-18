using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Vesper;

// ScrollViewer consumes the bubbling wheel event even at its limits. Decide which
// viewport can move before the event reaches a nested list or horizontal strip.
internal sealed class ScrollMotion
{
    private static readonly ConditionalWeakTable<ScrollViewer, ScrollMotion> States = new();
    private readonly ScrollViewer _view;
    private bool _moving, _horizontal;
    private double _to, _requested;
    private long _lastFrame, _lastInput;

    private ScrollMotion(ScrollViewer view)
    {
        _view = view;
        view.Unloaded += (_, _) => Stop();
        view.PreviewMouseDown += (_, _) => Stop();
        view.PreviewKeyDown += (_, _) => Stop();
        view.ScrollChanged += (_, e) =>
        {
            if (!_moving || e.OriginalSource != view) return;
            // A focus change, navigation or scrollbar drag supersedes the animation.
            if (Math.Abs(Offset - _requested) > 1) Stop();
        };
    }

    private double Offset => _horizontal ? _view.HorizontalOffset : _view.VerticalOffset;
    private double Limit => _horizontal ? _view.ScrollableWidth : _view.ScrollableHeight;

    internal static void Attach(ScrollViewer page) => page.PreviewMouseWheel += OnWheel;

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.Delta == 0 || sender is not ScrollViewer page) return;
        var node = e.OriginalSource as DependencyObject;
        ScrollViewer? inner = null;
        bool sideways = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        while (node != page)
        {
            // Popups have their own visual tree and handle their own scrolling.
            if (node == null || node is ComboBox { IsDropDownOpen: true }) return;
            if (node is ScrollViewer viewer && (viewer.ScrollableHeight > 0 ||
                (sideways && viewer.ScrollableWidth > 0)))
                inner ??= viewer;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        }

        e.Handled = true;
        int lines = SystemParameters.WheelScrollLines;
        if (lines == 0) return;
        var ticks = -e.Delta / (double)Mouse.MouseWheelDeltaForOneLine;
        double Step(double viewport) => ticks * (lines < 0 ? viewport : Math.Min(viewport, 24d * lines));
        if (inner != null)
        {
            bool horizontal = sideways && inner.ScrollableWidth > 0;
            if (Move(inner, Step(horizontal ? inner.ViewportWidth : inner.ViewportHeight), horizontal))
                return;
        }
        Move(page, Step(page.ViewportHeight), false);
    }

    internal static void Slide(ScrollViewer strip, double distance) => Move(strip, distance, true);

    private static bool Move(ScrollViewer view, double distance, bool horizontal) =>
        States.GetValue(view, static v => new ScrollMotion(v)).MoveBy(distance, horizontal);

    private bool MoveBy(double distance, bool horizontal)
    {
        if (_horizontal != horizontal) Stop();
        _horizontal = horizontal;
        var current = Offset;
        // Accumulate fast wheel ticks, but reverse immediately from the displayed position.
        if (_moving && (_to - current) * distance < 0) Stop();
        var origin = _moving ? _to : current;
        var target = Math.Clamp(origin + distance, 0, Limit);
        if (target == origin) return false;
        if (!Motion.Enabled)
        {
            Stop();
            ScrollTo(target);
            return true;
        }
        _to = target;
        _lastInput = Stopwatch.GetTimestamp();
        if (!_moving)
        {
            _lastFrame = _lastInput;
            _requested = current;
            _moving = true;
            CompositionTarget.Rendering += OnFrame;
        }
        return true;
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        if (!_view.IsVisible || !_view.IsEnabled || !_view.IsHitTestVisible)
        {
            Stop();
            return;
        }
        // Integrate over frame time, not time since the newest wheel event: a
        // high-resolution touchpad can send several deltas between two frames.
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_lastFrame, now).TotalMilliseconds;
        _lastFrame = now;
        var remaining = (_to - _requested) * Math.Exp(-elapsed / 40);
        if (Math.Abs(remaining) < 0.5 || Stopwatch.GetElapsedTime(_lastInput, now).TotalMilliseconds >= 180)
        {
            ScrollTo(_to);
            Stop();
        }
        else
            ScrollTo(_to - remaining);
    }

    private void ScrollTo(double value)
    {
        _requested = Math.Clamp(value, 0, Limit);
        if (_horizontal) _view.ScrollToHorizontalOffset(_requested);
        else _view.ScrollToVerticalOffset(_requested);
    }

    private void Stop()
    {
        if (!_moving) return;
        _moving = false;
        CompositionTarget.Rendering -= OnFrame;
    }
}
