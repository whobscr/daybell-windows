using DayBell.Windows.Runtime;
using Xunit;

namespace DayBell.Core.Tests;

public sealed class LocalAudioHuggingFaceTokenStoreTests
{
    [Fact]
    public async Task TokenIsProtectedAtRestAndCanBeDeleted()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-hf-token-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "token.dpapi");
        const string token = "hf-test-secret-token";
        var store = new LocalAudioHuggingFaceTokenStore(path);
        try
        {
            await store.SaveAsync(token);
            var bytes = await File.ReadAllBytesAsync(path);
            Assert.DoesNotContain(System.Text.Encoding.UTF8.GetBytes(token), bytes);
            Assert.Equal(token, await store.LoadAsync());
            store.Delete();
            Assert.Null(await store.LoadAsync());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
