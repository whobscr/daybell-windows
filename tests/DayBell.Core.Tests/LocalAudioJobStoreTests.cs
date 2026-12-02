using DayBell.Windows.Runtime;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DayBell.Core.Tests;

public sealed class LocalAudioJobStoreTests
{
    [Fact]
    public async Task Enqueue_IsIdempotentAndRejectsKeyReuseForAnotherOccurrence()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-jobs-{Guid.NewGuid():N}");
        var store = new LocalAudioJobStore(Path.Combine(directory, "jobs.db"));
        try
        {
            var occurrence = Guid.NewGuid();
            var first = await store.EnqueueAsync(occurrence, @"C:\recordings\meeting.wav", "local", "request-1");
            var duplicate = await store.EnqueueAsync(occurrence, @"C:\recordings\meeting.wav", "local", "request-1");

            Assert.Equal(first.Id, duplicate.Id);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.EnqueueAsync(Guid.NewGuid(), @"C:\recordings\other.wav", "local", "request-1"));
        }
        finally
        {
            ClearDatabasePool(directory);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task StartupRecoveryMovesInterruptedJobsToRetry()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"daybell-jobs-{Guid.NewGuid():N}");
        var store = new LocalAudioJobStore(Path.Combine(directory, "jobs.db"));
        try
        {
            var job = await store.EnqueueAsync(Guid.NewGuid(), @"C:\recordings\meeting.wav", "local", "request-2");
            await store.UpdateAsync(job.Id, "transcription", LocalAudioJobStatus.Running);
            Assert.Empty(await store.GetRecoverableAsync());

            await store.RecoverInterruptedJobsAsync();
            var recoverable = await store.GetRecoverableAsync();

            var recovered = Assert.Single(recoverable);
            Assert.Equal(job.Id, recovered.Id);
            Assert.Equal(LocalAudioJobStatus.Retry, recovered.Status);
            Assert.Equal(1, recovered.AttemptCount);
            Assert.Equal("transcription", recovered.Stage);
        }
        finally
        {
            ClearDatabasePool(directory);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static void ClearDatabasePool(string directory)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "jobs.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        SqliteConnection.ClearPool(connection);
    }
}
