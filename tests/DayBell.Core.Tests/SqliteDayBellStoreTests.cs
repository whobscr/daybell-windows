using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Core.Recurrence;
using DayBell.Windows.Persistence;

namespace DayBell.Core.Tests;

public sealed class SqliteDayBellStoreTests
{
    [Fact]
    public async Task Meeting_round_trips_and_can_be_updated_and_deleted()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = new Meeting
            {
                Id = Guid.NewGuid(),
                MeetingAt = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.FromHours(1)),
                Title = "Planning",
                Source = "Work",
                Description = "Quarterly planning",
                LeadMinutes = 15,
                SnoozeUntil = new DateTimeOffset(2026, 11, 30, 9, 50, 0, TimeSpan.Zero),
                SnoozeCount = 1
            };

            await store.SaveMeetingAsync(meeting);
            var loaded = await store.GetMeetingAsync(meeting.Id);
            Assert.NotNull(loaded);
            Assert.Equal(meeting.Id, loaded.Id);
            Assert.Equal(meeting.MeetingAt.ToUniversalTime(), loaded.MeetingAt.ToUniversalTime());
            Assert.Equal(meeting.Title, loaded.Title);
            Assert.Equal(meeting.SnoozeUntil, loaded.SnoozeUntil);
            Assert.Single(await store.GetMeetingsAsync());

            await store.SaveMeetingAsync(meeting with { Title = "Updated", Completed = true });
            Assert.Equal("Updated", (await store.GetMeetingAsync(meeting.Id))!.Title);
            await store.DeleteMeetingAsync(meeting.Id);
            Assert.Null(await store.GetMeetingAsync(meeting.Id));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Recurrence_round_trips_and_delete_cascades_occurrences()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var series = new WeeklyRecurrence
            {
                Id = Guid.NewGuid(),
                Title = "Gym",
                DaysOfWeekMask = WeeklyRecurrence.DaysMask([DayOfWeek.Monday, DayOfWeek.Wednesday]),
                LocalTimeMinutes = 7 * 60 + 30,
                TimeZoneId = "Europe/Berlin",
                StartDate = new DateOnly(2026, 11, 30)
            };
            await store.SaveRecurrenceAsync(series);
            var occurrence = new Meeting
            {
                Id = Guid.NewGuid(),
                MeetingAt = new DateTimeOffset(2026, 11, 30, 7, 30, 0, TimeSpan.FromHours(1)),
                Title = "Gym",
                RecurrenceSeriesId = series.Id,
                OccurrenceDate = series.StartDate
            };
            await store.SaveMeetingAsync(occurrence);

            var loaded = await store.GetRecurrenceAsync(series.Id);
            Assert.NotNull(loaded);
            Assert.Equal(series.DaysOfWeekMask, loaded.DaysOfWeekMask);
            Assert.Equal(series.TimeZoneId, loaded.TimeZoneId);
            Assert.Single(await store.GetMeetingsAsync());

            await store.DeleteRecurrenceAsync(series.Id);
            Assert.Empty(await store.GetMeetingsAsync());
            Assert.Null(await store.GetRecurrenceAsync(series.Id));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
    [Fact]
    public async Task Meeting_write_and_outbox_entry_are_durable_and_retryable_after_restart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-{Guid.NewGuid():N}.db");
        try
        {
            var meeting = new Meeting { Id = Guid.NewGuid(), MeetingAt = DateTimeOffset.UtcNow.AddHours(2), Title = "Outbox test" };
            Guid mutationId;
            string payload;
            await using (var store = new SqliteDayBellStore(path))
            {
                await store.InitializeAsync();
                await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                    [new ServerMeetingSnapshot(meeting, 3, null)], []));
                await store.SaveMeetingAsync(meeting with { Title = "Outbox update" });
                var queued = Assert.Single(await store.GetPendingMutationsAsync());
                mutationId = queued.MutationId;
                payload = queued.PayloadJson;
                Assert.Equal("meeting", queued.AggregateType);
                Assert.Equal(meeting.Id, queued.AggregateId);
                Assert.Equal("upsert", queued.Operation);
                await store.MarkMutationAttemptedAsync(mutationId, 3);
            }

            await using (var restarted = new SqliteDayBellStore(path))
            {
                await restarted.InitializeAsync();
                var recovered = Assert.Single(await restarted.GetPendingMutationsAsync());
                Assert.Equal(mutationId, recovered.MutationId);
                Assert.Equal(payload, recovered.PayloadJson);
                Assert.Equal("attempted", recovered.Status);
                Assert.Equal(3, recovered.ExpectedRevision);
                await restarted.RecordMutationFailureAsync(mutationId, "network unavailable");
                Assert.Equal("network unavailable", Assert.Single(await restarted.GetPendingMutationsAsync()).LastError);
                await restarted.MarkMutationCommittedAsync(mutationId);
                Assert.Empty(await restarted.GetPendingMutationsAsync());
            }
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
