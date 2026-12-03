using DayBell.Windows.Runtime;
using Xunit;

namespace DayBell.Core.Tests;

[CollectionDefinition("Local audio processing concurrency gate", DisableParallelization = true)]
public sealed class LocalAudioProcessingConcurrencyGateCollection { }

[Collection("Local audio processing concurrency gate")]
public sealed class LocalAudioProcessingConcurrencyGateTests
{
    [Fact]
    public async Task LimitOne_ExcludesAnotherProcessingJob()
    {
        using var first = await LocalAudioProcessingConcurrencyGate.AcquireAsync(1);
        var secondTask = LocalAudioProcessingConcurrencyGate.AcquireAsync(2);

        Assert.False(secondTask.IsCompleted);

        first.Dispose();
        using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task LimitTwo_AllowsTwoJobsAndBlocksThird()
    {
        using var first = await LocalAudioProcessingConcurrencyGate.AcquireAsync(2);
        using var second = await LocalAudioProcessingConcurrencyGate.AcquireAsync(2);
        var thirdTask = LocalAudioProcessingConcurrencyGate.AcquireAsync(2);

        Assert.False(thirdTask.IsCompleted);

        first.Dispose();
        using var third = await thirdTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task LimitOne_WaitsUntilBothExistingJobsFinish()
    {
        using var first = await LocalAudioProcessingConcurrencyGate.AcquireAsync(2);
        using var second = await LocalAudioProcessingConcurrencyGate.AcquireAsync(2);
        var exclusiveTask = LocalAudioProcessingConcurrencyGate.AcquireAsync(1);

        Assert.False(exclusiveTask.IsCompleted);

        first.Dispose();
        Assert.False(exclusiveTask.IsCompleted);

        second.Dispose();
        using var exclusive = await exclusiveTask.WaitAsync(TimeSpan.FromSeconds(2));
    }
}
