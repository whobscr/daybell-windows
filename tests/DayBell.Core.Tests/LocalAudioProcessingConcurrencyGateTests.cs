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
        var secondTask = LocalAudioProcessingConcurrencyGate.AcquireAsync(1);

        Assert.False(secondTask.IsCompleted);

        first.Dispose();
        using var second = await secondTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task ConfiguredLimitAboveTwo_AllowsEveryConfiguredJob()
    {
        var leases = new List<IDisposable>();
        try
        {
            for (var i = 0; i < 5; i++)
                leases.Add(await LocalAudioProcessingConcurrencyGate.AcquireAsync(5));

            var sixthTask = LocalAudioProcessingConcurrencyGate.AcquireAsync(5);
            Assert.False(sixthTask.IsCompleted);

            leases[0].Dispose();
            leases[0] = await sixthTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            foreach (var lease in leases)
                lease.Dispose();
        }
    }

    [Fact]
    public async Task ZeroLimit_AllowsUnlimitedConcurrentJobs()
    {
        using var first = await LocalAudioProcessingConcurrencyGate.AcquireAsync(0);
        using var second = await LocalAudioProcessingConcurrencyGate.AcquireAsync(0);
        using var third = await LocalAudioProcessingConcurrencyGate.AcquireAsync(0);
        using var fourth = await LocalAudioProcessingConcurrencyGate.AcquireAsync(0);
    }
}
