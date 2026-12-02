using Xunit;
using DayBell.Windows.Runtime;

namespace DayBell.Core.Tests;

public sealed class LocalAudioProcessingSettingsTests
{
    [Fact]
    public async Task MissingSettings_DefaultToServerProcessing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-audio-{Guid.NewGuid():N}", "settings.json");
        var store = new LocalAudioProcessingSettingsStore(path);

        var settings = await store.LoadAsync();

        Assert.False(settings.Enabled);
        Assert.Null(settings.PythonExecutable);
    }

    [Fact]
    public async Task Settings_RoundTripWithoutChangingOptInState()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-audio-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "settings.json");
        try
        {
            var store = new LocalAudioProcessingSettingsStore(path);
            await store.SaveAsync(new LocalAudioProcessingSettings(true, @"C:\DayBell\runtime\python.exe"));

            var loaded = await store.LoadAsync();

            Assert.True(loaded.Enabled);
            Assert.Equal(@"C:\DayBell\runtime\python.exe", loaded.PythonExecutable);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RuntimeHealth_FailsClearlyWhenPrivatePythonIsMissing()
    {
        var client = new LocalAudioRuntimeClient(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "python.exe"),
            Path.Combine(AppContext.BaseDirectory, "missing-worker.py"));

        await Assert.ThrowsAsync<FileNotFoundException>(() => client.GetHealthAsync());
    }
}
