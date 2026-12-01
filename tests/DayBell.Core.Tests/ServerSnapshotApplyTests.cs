using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Core.Recurrence;
using DayBell.Windows.Persistence;
using Microsoft.Data.Sqlite;

namespace DayBell.Core.Tests;

public sealed class ServerSnapshotApplyTests
{
    [Fact]
    public async Task Snapshot_applies_server_records_and_persists_revision_metadata()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Server meeting");
            var series = NewSeries();
            var result = await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 4, null)],
                [new ServerSeriesSnapshot(series, 2, null)]));

            Assert.Equal(new SnapshotApplyResult(1, 0, 1, 0), result);
            Assert.Equal(meeting, await store.GetMeetingAsync(meeting.Id));
            var persistedSeries = await store.GetRecurrenceAsync(series.Id);
            Assert.NotNull(persistedSeries);
            Assert.Equal(series.Id, persistedSeries.Id);
            Assert.Equal(series.Title, persistedSeries.Title);
            Assert.Equal(series.Source, persistedSeries.Source);
            Assert.Equal(series.Description, persistedSeries.Description);
            Assert.Equal(series.LeadMinutes, persistedSeries.LeadMinutes);
            Assert.Equal(series.DaysOfWeekMask, persistedSeries.DaysOfWeekMask);
            Assert.Equal(series.LocalTimeMinutes, persistedSeries.LocalTimeMinutes);
            Assert.Equal(series.TimeZoneId, persistedSeries.TimeZoneId);
            Assert.Equal(series.StartDate, persistedSeries.StartDate);
            Assert.Equal(series.EndDate, persistedSeries.EndDate);
            Assert.Equal(series.IsActive, persistedSeries.IsActive);
            Assert.Equal(series.WeekdayTimes, persistedSeries.WeekdayTimes);
            Assert.Equal(series.MeetingTypeId, persistedSeries.MeetingTypeId);

            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "SELECT revision FROM server_aggregate_state WHERE aggregate_type='meeting' AND aggregate_id=$id;";
            command.Parameters.AddWithValue("$id", meeting.Id.ToString("D"));
            Assert.Equal(4L, (long)(await command.ExecuteScalarAsync())!);
            await connection.CloseAsync();
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Snapshot_does_not_overwrite_aggregates_with_pending_local_mutations()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var local = NewMeeting("Local pending edit");
            await store.SaveMeetingAsync(local);
            var server = local with { Title = "Server version" };

            var result = await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(server, 8, null)], []));

            Assert.Equal(0, result.MeetingsApplied);
            Assert.Equal(1, result.MeetingsSkippedWithPendingMutations);
            Assert.Equal("Local pending edit", (await store.GetMeetingAsync(local.Id))!.Title);
            Assert.Equal(8, await store.GetServerRevisionAsync("meeting", local.Id));
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Server_tombstone_removes_local_record_but_keeps_revision_state()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Deleted on server");
            var deletedAt = DateTimeOffset.UtcNow;
            var result = await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 9, deletedAt)], []));

            Assert.Equal(1, result.MeetingsApplied);
            Assert.Null(await store.GetMeetingAsync(meeting.Id));

            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
            await connection.OpenAsync();
            var command = connection.CreateCommand();
            command.CommandText = "SELECT revision, deleted_at FROM server_aggregate_state WHERE aggregate_type='meeting' AND aggregate_id=$id;";
            command.Parameters.AddWithValue("$id", meeting.Id.ToString("D"));
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(9L, reader.GetInt64(0));
            Assert.False(reader.IsDBNull(1));
            await reader.DisposeAsync();
            await connection.CloseAsync();
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Snapshot_series_tombstone_does_not_delete_occurrences_with_pending_mutations()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var series = NewSeries();
            await store.SaveRecurrenceAsync(series);
            var seriesMutation = Assert.Single(await store.GetPendingMutationsAsync());
            await store.MarkMutationCommittedAsync(seriesMutation.MutationId);
            var occurrence = NewMeeting("Pending exception") with
            {
                RecurrenceSeriesId = series.Id,
                OccurrenceDate = series.StartDate,
                IsRecurrenceException = true
            };
            await store.SaveMeetingAsync(occurrence);

            var result = await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [], [new ServerSeriesSnapshot(series with { IsActive = false }, 5, DateTimeOffset.UtcNow)]));

            Assert.Equal(0, result.SeriesApplied);
            Assert.Equal(1, result.SeriesSkippedWithPendingMutations);
            Assert.NotNull(await store.GetRecurrenceAsync(series.Id));
            Assert.NotNull(await store.GetMeetingAsync(occurrence.Id));
        }
        finally { DeleteDatabase(path); }
    }

    private static Meeting NewMeeting(string title) => new()
    {
        Id = Guid.NewGuid(), MeetingAt = DateTimeOffset.UtcNow.AddHours(3), Title = title
    };

    private static WeeklyRecurrence NewSeries() => new()
    {
        Id = Guid.NewGuid(), Title = "Daily", DaysOfWeekMask = 127,
        LocalTimeMinutes = 600, TimeZoneId = "UTC", StartDate = new DateOnly(2026, 11, 1)
    };

    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"daybell-snapshot-{Guid.NewGuid():N}.db");

    private static void DeleteDatabase(string path)
    {
        // Microsoft.Data.Sqlite pools connections by default; clear pooled handles before deleting the file on Windows.
        SqliteConnection.ClearAllPools();
        if (File.Exists(path)) File.Delete(path);
        if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
    }
}
