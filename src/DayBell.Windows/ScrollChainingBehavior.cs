using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using MouseEventHandler = System.Windows.Input.MouseEventHandler;

namespace DayBell.Windows;

/// <summary>
/// Keeps nested WPF scroll viewers from stealing wheel input when they cannot
/// scroll, while preventing one continuous wheel gesture from spilling into
/// an outer viewer when an inner viewer reaches its boundary.
/// </summary>
internal static class ScrollChainingBehavior
{
    private const double ScrollEpsilon = 0.5;
    private const int WheelDeltaPerNotch = 120;

    private static readonly ConditionalWeakTable<Window, WindowState> States = new();
    private static bool _registered;

    public static void Register()
    {
        if (_registered)
            return;

        EventManager.RegisterClassHandler(
            typeof(Window),
            Mouse.PreviewMouseWheelEvent,
            new MouseWheelEventHandler(OnPreviewMouseWheel),
            handledEventsToo: true);
        EventManager.RegisterClassHandler(
            typeof(Window),
            Mouse.PreviewMouseMoveEvent,
            new MouseEventHandler(OnPreviewMouseMove),
            handledEventsToo: true);

        _registered = true;
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not Window window || e.Delta == 0 || e.Handled)
            return;

        var source = e.OriginalSource as DependencyObject;
        if (source is null)
            return;

        var state = States.GetValue(window, static _ => new WindowState());
        var direction = Math.Sign(e.Delta);

        // A reverse wheel gesture should always be able to move the inner
        // viewer away from the boundary, even without moving the pointer.
        if (state.BoundaryGate.IsLocked)
        {
            if (state.BoundaryGate.LockedDirection == direction)
            {
                e.Handled = true;
                return;
            }

            state.BoundaryGate.Reset();
            state.ResetWheelRemainder();
        }

        ScrollViewer? bypassedBoundary = null;
        if (state.BoundaryGate.IsBypassing)
        {
            if (state.BoundaryGate.Boundary is ScrollViewer boundaryViewer &&
                state.BoundaryGate.ShouldBypass(
                    boundaryViewer,
                    direction,
                    IsDescendantOrSelf(source, boundaryViewer)))
            {
                bypassedBoundary = boundaryViewer;
            }
            else
            {
                // Leaving the boundary viewer or reversing direction restores
                // normal inner-first scrolling.
                state.BoundaryGate.Reset();
                state.ResetWheelRemainder();
            }
        }

        var skippedInnerViewer = false;
        foreach (var viewer in EnumerateScrollViewers(source))
        {
            if (ReferenceEquals(viewer, bypassedBoundary))
            {
                skippedInnerViewer = true;
                continue;
            }

            // Disabled viewers (notably ListBox templates with
            // VerticalScrollBarVisibility=Disabled) must not consume the wheel.
            if (!viewer.IsEnabled ||
                viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled ||
                viewer.ScrollableHeight <= ScrollEpsilon)
            {
                skippedInnerViewer = true;
                continue;
            }

            if (CanScroll(viewer, direction))
            {
                if (!skippedInnerViewer)
                {
                    // Let WPF handle the nearest usable viewer. This preserves
                    // native TextBox/ListBox/ScrollViewer wheel semantics.
                    state.ResetWheelRemainder();
                    return;
                }

                // An inner viewer cannot scroll at all (or was deliberately
                // bypassed after a pointer movement). Route to this ancestor.
                ScrollAncestor(viewer, direction, e, window, state);
                return;
            }

            // A viewer with scrollable content has reached the edge in this
            // direction. Do not pass this same wheel gesture to its parent.
            LockAtBoundary(viewer, direction, e, window, state);
            e.Handled = true;
            return;
        }

        // If we deliberately bypassed an inner boundary but no ancestor can
        // scroll, keep the event from being re-consumed by that inner viewer.
        if (bypassedBoundary is not null)
            e.Handled = true;
    }

    private static void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Window window)
            return;

        var state = States.GetValue(window, static _ => new WindowState());
        var point = e.GetPosition(window);

        // No exit from the control is required: any actual pointer movement
        // after the boundary lock unlocks the outer scroll chain.
        state.BoundaryGate.TryUnlock(point.X, point.Y);

        if (state.BoundaryGate.IsBypassing &&
            state.BoundaryGate.Boundary is ScrollViewer boundaryViewer &&
            !IsDescendantOrSelf(e.OriginalSource as DependencyObject, boundaryViewer))
        {
            state.BoundaryGate.Reset();
            state.ResetWheelRemainder();
        }
    }

    private static void ScrollAncestor(
        ScrollViewer viewer,
        int direction,
        MouseWheelEventArgs e,
        Window window,
        WindowState state)
    {
        if (!ReferenceEquals(state.WheelTarget, viewer))
        {
            state.WheelTarget = viewer;
            state.WheelDeltaRemainder = 0;
        }

        state.WheelDeltaRemainder += e.Delta;
        var notches = state.WheelDeltaRemainder / WheelDeltaPerNotch;
        state.WheelDeltaRemainder %= WheelDeltaPerNotch;
        e.Handled = true;

        if (notches == 0)
            return;

        var linesPerNotch = SystemParameters.WheelScrollLines;
        var notchCount = Math.Abs(notches);
        for (var notch = 0; notch < notchCount; notch++)
        {
            if (!CanScroll(viewer, direction))
            {
                LockAtBoundary(viewer, direction, e, window, state);
                return;
            }

            if (linesPerNotch == -1)
            {
                if (direction > 0)
                    viewer.PageUp();
                else
                    viewer.PageDown();

                // A page scroll is intentionally treated as one wheel notch.
                continue;
            }

            for (var line = 0; line < linesPerNotch; line++)
            {
                if (!CanScroll(viewer, direction))
                {
                    LockAtBoundary(viewer, direction, e, window, state);
                    return;
                }

                if (direction > 0)
                    viewer.LineUp();
                else
                    viewer.LineDown();
            }
        }
    }

    private static void LockAtBoundary(
        ScrollViewer viewer,
        int direction,
        MouseWheelEventArgs e,
        Window window,
        WindowState state)
    {
        var point = e.GetPosition(window);
        state.BoundaryGate.Lock(viewer, direction, point.X, point.Y);
        state.ResetWheelRemainder();
    }

    private static bool CanScroll(ScrollViewer viewer, int direction) =>
        direction > 0
            ? viewer.VerticalOffset > ScrollEpsilon
            : viewer.VerticalOffset < viewer.ScrollableHeight - ScrollEpsilon;

    private static IEnumerable<ScrollViewer> EnumerateScrollViewers(DependencyObject source)
    {
        var visited = new HashSet<DependencyObject>();
        DependencyObject? current = source;

        while (current is not null && visited.Add(current))
        {
            if (current is ScrollViewer viewer)
                yield return viewer;

            current = GetParent(current);
        }
    }

    private static bool IsDescendantOrSelf(DependencyObject? element, DependencyObject ancestor)
    {
        var visited = new HashSet<DependencyObject>();
        var current = element;

        while (current is not null && visited.Add(current))
        {
            if (ReferenceEquals(current, ancestor))
                return true;

            current = GetParent(current);
        }

        return false;
    }

    private static DependencyObject? GetParent(DependencyObject element)
    {
        if (element is Visual or Visual3D)
        {
            var visualParent = VisualTreeHelper.GetParent(element);
            if (visualParent is not null)
                return visualParent;
        }

        if (element is FrameworkContentElement frameworkContentElement)
        {
            if (frameworkContentElement.Parent is { } parent)
                return parent;

            return ContentOperations.GetParent(frameworkContentElement);
        }

        if (element is ContentElement contentElement)
            return ContentOperations.GetParent(contentElement);

        return LogicalTreeHelper.GetParent(element);
    }

    private sealed class WindowState
    {
        public ScrollBoundaryGate BoundaryGate { get; } = new();
        public ScrollViewer? WheelTarget { get; set; }
        public int WheelDeltaRemainder { get; set; }

        public void ResetWheelRemainder()
        {
            WheelTarget = null;
            WheelDeltaRemainder = 0;
        }
    }
}

/// <summary>
/// Small state machine for the boundary hand-off. Kept separate so its
/// lock/unlock semantics can be tested without constructing a WPF visual tree.
/// </summary>
internal sealed class ScrollBoundaryGate
{
    public object? Boundary { get; private set; }
    public int LockedDirection { get; private set; }
    public double LockX { get; private set; }
    public double LockY { get; private set; }
    public bool IsLocked { get; private set; }
    public bool IsBypassing { get; private set; }

    public void Lock(object boundary, int direction, double x, double y)
    {
        Boundary = boundary;
        LockedDirection = direction;
        LockX = x;
        LockY = y;
        IsLocked = true;
        IsBypassing = false;
    }

    public bool TryUnlock(double x, double y)
    {
        if (!IsLocked || (x == LockX && y == LockY))
            return false;

        IsLocked = false;
        IsBypassing = true;
        return true;
    }

    public bool ShouldBypass(object boundary, int direction, bool pointerInsideBoundary)
    {
        if (!IsBypassing)
            return false;

        if (!pointerInsideBoundary ||
            !ReferenceEquals(Boundary, boundary) ||
            LockedDirection != direction)
        {
            Reset();
            return false;
        }

        return true;
    }

    public void Reset()
    {
        Boundary = null;
        LockedDirection = 0;
        LockX = 0;
        LockY = 0;
        IsLocked = false;
        IsBypassing = false;
    }
}
