using DayBell.Windows.Runtime;
using Xunit;

namespace DayBell.Core.Tests;

public sealed class AudioClockDriftCorrectorTests
{
    [Fact]
    public void ConsumesMoreSamplesWhenQueueIsAboveTarget()
    {
        var clock = new AudioClockDriftCorrector();
        var input = clock.GetInputSampleCount(1600, 4800, 3200);
        Assert.True(input > 1600);
        Assert.InRange(clock.CurrentCorrection, 0, AudioClockDriftCorrector.MaximumCorrection);
    }

    [Fact]
    public void ConsumesFewerSamplesWhenQueueIsBelowTarget()
    {
        var clock = new AudioClockDriftCorrector();
        var input = clock.GetInputSampleCount(1600, 1600, 3200);
        Assert.True(input < 1600);
        Assert.InRange(clock.CurrentCorrection, -AudioClockDriftCorrector.MaximumCorrection, 0);
    }

    [Fact]
    public void CorrectionIsSmoothedAndBounded()
    {
        var clock = new AudioClockDriftCorrector();
        for (var i = 0; i < 1000; i++) clock.GetInputSampleCount(1600, 100000, 3200);
        Assert.InRange(clock.CurrentCorrection, 0, AudioClockDriftCorrector.MaximumCorrection);
        Assert.Equal(1608, clock.GetInputSampleCount(1600, 100000, 3200));
    }
}
