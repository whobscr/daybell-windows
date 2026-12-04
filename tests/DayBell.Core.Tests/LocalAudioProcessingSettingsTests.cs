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

    [Fact]
    public async Task Settings_RoundTripPerStageRoutingAndMachineLimits()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-audio-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "settings.json");
        try
        {
            var store = new LocalAudioProcessingSettingsStore(path);
            var expected = LocalAudioProcessingSettings.Default with
            {
                Enabled = true,
                LiveAsrEnabled = true,
                LiveDiarizationEnabled = false,
                FinalAsrEnabled = true,
                FinalDiarizationEnabled = false,
                SpeakerEmbeddingEnabled = false,
                FinalAsrModel = "faster-whisper-medium",
                FinalAsrDevice = "cuda",
                DiarizationDevice = "cpu",
                SpeakerEmbeddingDevice = "cuda",
                CpuThreads = 6,
                GpuMemoryReservePercent = 5,
                WhisperBatchSize = 2,
                MaxConcurrentModels = 0,
                WhisperBeamSize = 12,
                WhisperWorkers = 3,
                WhisperComputeType = "int8_float16",
                AllowCpuFallback = false
            };

            await store.SaveAsync(expected);
            var actual = await store.LoadAsync();

            Assert.Equal(expected, actual);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LegacySettings_LoadWithNewStageDefaults()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-audio-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "settings.json");
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(path, """{"Enabled":true}""");
            var actual = await new LocalAudioProcessingSettingsStore(path).LoadAsync();

            Assert.True(actual.Enabled);
            Assert.True(actual.LiveAsrEnabled);
            Assert.True(actual.LiveDiarizationEnabled);
            Assert.Equal("cpu", actual.LiveAsrDevice);
            Assert.Equal("auto", actual.FinalAsrDevice);
            Assert.Equal(5, actual.GpuMemoryReservePercent);
            Assert.Equal(1, actual.MaxConcurrentModels);
            Assert.Equal(5, actual.WhisperBeamSize);
            Assert.Equal(1, actual.WhisperWorkers);
            Assert.True(actual.AllowCpuFallback);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

}
