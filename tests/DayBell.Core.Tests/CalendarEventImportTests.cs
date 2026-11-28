using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Windows.Persistence;
using DayBell.Windows.Sync;
using Microsoft.Data.Sqlite;

namespace DayBell.Core.Tests;

public sealed class CalendarEventImportTests
{
    private const string CalendarId = "primary";

    [Fact]
    public async Task Imports_only_events_with_matching_marker_and_stable_event_id()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var validId = Guid.NewGuid();
            var wrongIdentityId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            var provider = new FakeCalendarProvider(
            [
                Event(validId, CalendarProjectionSync.StableEventId(validId), CalendarProjectionSync.Marker(validId), now),
                Event(Guid.NewGuid(), "foreign-event-id", "ordinary calendar event", now),
                Event(wrongIdentityId, "not-the-stable-id", CalendarProjectionSync.Marker(wrongIdentityId), now),
                Event(Guid.NewGuid(), CalendarProjectionSync.StableEventId(Guid.NewGuid()), "daybell://meeting/not-a-guid", now),
                Event(Guid.NewGuid(), CalendarProjectionSync.StableEventId(Guid.NewGuid()), CalendarProjectionSync.Marker(Guid.NewGuid()), now, duration: TimeSpan.FromHours(1))
            ]);

            var result = await new CalendarEventImport(store, provider, CalendarId).ImportAsync(now);

            Assert.Equal(1, result.Imported);
            Assert.Equal(0, result.AlreadyPresent);
            Assert.Equal(4, result.Rejected);
            var imported = Assert.IsType<Meeting>(await store.GetMeetingAsync(validId));
            Assert.Equal("Imported DayBell meeting", imported.Title);
            Assert.Equal("Google Calendar", imported.Source);
            Assert.Equal(5, imported.LeadMinutes);
            Assert.Single(await store.GetPendingMutationsAsync());
            Assert.Equal(now, provider.LastTimeMin + CalendarEventImport.PastWindow);
            Assert.Equal(now, provider.LastTimeMax - CalendarEventImport.FutureWindow);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Does_not_resurrect_a_server_tombstone()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = new Meeting
            {
                Id = Guid.NewGuid(),
                MeetingAt = DateTimeOffset.UtcNow.AddHours(1),
                Title = "Deleted on server"
            };
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 4, DateTimeOffset.UtcNow)], []));
            var provider = new FakeCalendarProvider([Event(
                meeting.Id, CalendarProjectionSync.StableEventId(meeting.Id),
                CalendarProjectionSync.Marker(meeting.Id), meeting.MeetingAt)]);

            var result = await new CalendarEventImport(store, provider, CalendarId).ImportAsync();

            Assert.Equal(0, result.Imported);
            Assert.Equal(1, result.AlreadyPresent);
            Assert.Empty(await store.GetPendingMutationsAsync());
            Assert.Null(await store.GetMeetingAsync(meeting.Id));
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Skips_an_event_when_the_meeting_already_exists_locally()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = new Meeting
            {
                Id = Guid.NewGuid(),
                MeetingAt = DateTimeOffset.UtcNow.AddHours(1),
                Title = "Already local"
            };
            await store.SaveMeetingAsync(meeting);
            var provider = new FakeCalendarProvider([Event(
                meeting.Id, CalendarProjectionSync.StableEventId(meeting.Id),
                CalendarProjectionSync.Marker(meeting.Id), meeting.MeetingAt)]);

            var result = await new CalendarEventImport(store, provider, CalendarId).ImportAsync();

            Assert.Equal(0, result.Imported);
            Assert.Equal(1, result.AlreadyPresent);
            Assert.Single(await store.GetPendingMutationsAsync());
        }
        finally { DeleteDatabase(path); }
    }

    private static CalendarEventSnapshot Event(
        Guid markerId, string eventId, string marker, DateTimeOffset startsAt,
        TimeSpan? duration = null) =>
        new(eventId, marker, "Imported DayBell meeting", "Imported description",
            startsAt, startsAt + (duration ?? CalendarEventImport.ExpectedDayBellDuration), "\"etag\"");

    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"daybell-import-{Guid.NewGuid():N}.db");

    private static void DeleteDatabase(string path)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(path)) File.Delete(path);
        if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
    }

    private sealed class FakeCalendarProvider(IReadOnlyList<CalendarEventSnapshot> events) : ICalendarEventProvider
    {
        public DateTimeOffset LastTimeMin { get; private set; }
        public DateTimeOffset LastTimeMax { get; private set; }

        public Task<IReadOnlyList<CalendarEventSnapshot>> ListEventsAsync(
            string calendarId, DateTimeOffset timeMin, DateTimeOffset timeMax,
            CancellationToken cancellationToken = default)
        {
            LastTimeMin = timeMin;
            LastTimeMax = timeMax;
            return Task.FromResult(events);
        }

        public Task<CalendarEventSnapshot?> GetEventAsync(
            string calendarId, string eventId, CancellationToken cancellationToken = default) =>
            Task.FromResult<CalendarEventSnapshot?>(events.FirstOrDefault(item => item.EventId == eventId));

        public Task<CalendarEventSnapshot> CreateEventAsync(
            string calendarId, CalendarEventDraft draft, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CalendarEventSnapshot> UpdateEventAsync(
            string calendarId, CalendarEventSnapshot existing, CalendarEventDraft draft,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task DeleteEventAsync(
            string calendarId, CalendarEventSnapshot existing, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
