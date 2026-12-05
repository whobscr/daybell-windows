using DayBell.Windows.Runtime;
using Xunit;

namespace DayBell.Core.Tests;

public sealed class LiveTranscriptionPreferencesStoreTests
{
    [Fact]
    public void MissingPreference_DefaultsToEchoCancellationDisabled()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-live-{Guid.NewGuid():N}", "echo.txt");
        var store = new LiveTranscriptionPreferencesStore(path);

        Assert.False(store.LoadEchoCancellationEnabled());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EchoCancellationPreference_RoundTripsAcrossStoreInstances(bool enabled)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-live-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "echo.txt");
        try
        {
            new LiveTranscriptionPreferencesStore(path).SaveEchoCancellationEnabled(enabled);

            var loaded = new LiveTranscriptionPreferencesStore(path).LoadEchoCancellationEnabled();

            Assert.Equal(enabled, loaded);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
