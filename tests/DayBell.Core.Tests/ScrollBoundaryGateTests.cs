using System.Windows;
using DayBell.Windows;

namespace DayBell.Core.Tests;

public sealed class ScrollBoundaryGateTests
{
    [Fact]
    public void Boundary_remains_locked_until_pointer_moves()
    {
        var boundary = new object();
        var gate = new ScrollBoundaryGate();
        var originalPoint = new Point(100, 80);

        gate.Lock(boundary, direction: 1, originalPoint);

        Assert.True(gate.IsLocked);
        Assert.False(gate.TryUnlock(originalPoint));
        Assert.True(gate.IsLocked);

        Assert.True(gate.TryUnlock(new Point(100.1, 80)));

        Assert.False(gate.IsLocked);
        Assert.True(gate.IsBypassing);
    }

    [Fact]
    public void Unlocked_boundary_is_bypassed_while_pointer_stays_inside_and_direction_matches()
    {
        var boundary = new object();
        var gate = new ScrollBoundaryGate();
        gate.Lock(boundary, direction: -1, new Point(10, 10));
        gate.TryUnlock(new Point(11, 10));

        Assert.True(gate.ShouldBypass(boundary, direction: -1, pointerInsideBoundary: true));
        Assert.True(gate.IsBypassing);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    public void Bypass_is_cleared_when_direction_changes_or_pointer_leaves(
        int nextDirection,
        bool pointerInsideBoundary)
    {
        var boundary = new object();
        var gate = new ScrollBoundaryGate();
        gate.Lock(boundary, direction: -1, new Point(10, 10));
        gate.TryUnlock(new Point(11, 10));

        Assert.False(gate.ShouldBypass(boundary, nextDirection, pointerInsideBoundary));
        Assert.False(gate.IsBypassing);
        Assert.Null(gate.Boundary);
    }

    [Fact]
    public void A_new_boundary_lock_replaces_the_previous_bypass()
    {
        var firstBoundary = new object();
        var secondBoundary = new object();
        var gate = new ScrollBoundaryGate();
        gate.Lock(firstBoundary, direction: 1, new Point(0, 0));
        gate.TryUnlock(new Point(1, 0));

        gate.Lock(secondBoundary, direction: -1, new Point(5, 5));

        Assert.True(gate.IsLocked);
        Assert.False(gate.IsBypassing);
        Assert.Same(secondBoundary, gate.Boundary);
        Assert.Equal(-1, gate.LockedDirection);
    }
}
