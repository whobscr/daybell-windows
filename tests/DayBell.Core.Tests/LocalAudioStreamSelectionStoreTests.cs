using DayBell.Windows.Runtime;
using Xunit;

namespace DayBell.Core.Tests;

public sealed class LocalAudioStreamSelectionStoreTests
{
    [Fact]
    public async Task Selection_IsPersistedPerMeetingAndFileRevision()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-streams-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var source = Path.Combine(directory, "recording.mkv");
        var store = new LocalAudioStreamSelectionStore(Path.Combine(directory, "selections.json"));
        try
        {
            await File.WriteAllBytesAsync(source, [1, 2, 3]);
            var occurrenceId = Guid.NewGuid();
            var firstKey = LocalAudioStreamSelectionStore.CreateKey(occurrenceId, source);

            Assert.Null(await store.LoadAsync(firstKey));
            await store.SaveAsync(firstKey, [1, 2]);
            Assert.Equal(new[] { 1, 2 }, await store.LoadAsync(firstKey));

            await using (var append = new FileStream(source, FileMode.Append, FileAccess.Write, FileShare.None))
                await append.WriteAsync(new byte[] { 4 });
            var changedFileKey = LocalAudioStreamSelectionStore.CreateKey(occurrenceId, source);
            Assert.NotEqual(firstKey, changedFileKey);
            Assert.Null(await store.LoadAsync(changedFileKey));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Save_RejectsEmptySelection()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-streams-{Guid.NewGuid():N}.json");
        var store = new LocalAudioStreamSelectionStore(path);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync("recording", []));
    }
}
