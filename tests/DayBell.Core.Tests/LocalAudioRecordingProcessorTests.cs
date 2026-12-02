using DayBell.Windows.Runtime;
using Xunit;

namespace DayBell.Core.Tests;

public sealed class LocalAudioRecordingProcessorTests
{
    [Fact]
    public async Task DisabledLocalModeDoesNotCreateQueueOrUploadAnything()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-local-route-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var source = Path.Combine(directory, "meeting.wav");
        var database = Path.Combine(directory, "jobs.db");
        var settings = new LocalAudioProcessingSettingsStore(Path.Combine(directory, "settings.json"));
        await File.WriteAllBytesAsync(source, [1, 2, 3]);
        await settings.SaveAsync(LocalAudioProcessingSettings.Default);

        try
        {
            var processor = new LocalAudioRecordingProcessor(settings, new LocalAudioJobStore(database));
            await Assert.ThrowsAsync<LocalAudioFallbackAllowedException>(() =>
                processor.ProcessAsync(Guid.NewGuid(), source, null!));

            Assert.False(File.Exists(database));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
