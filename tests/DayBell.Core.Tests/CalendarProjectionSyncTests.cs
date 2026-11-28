using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Windows.Persistence;
using DayBell.Windows.Sync;
using Microsoft.Data.Sqlite;

namespace DayBell.Core.Tests;

public sealed class CalendarProjectionSyncTests
{
    private const string CalendarId = "primary";

    [Fact]
    public async Task Creates_only_server_confirmed_meetings_with_stable_identity()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Confirmed");
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 3, null)], []));
            var provider = new FakeCalendarProvider();

            var result = await new CalendarProjectionSync(store, provider, CalendarId).SyncAsync();

            Assert.Equal(1, result.Created);
            Assert.Equal(0, result.Conflicts);
            var created = Assert.Single(provider.Events);
            Assert.Equal(CalendarProjectionSync.StableEventId(meeting.Id), created.EventId);
            Assert.Equal(CalendarProjectionSync.Marker(meeting.Id), created.Marker);
            Assert.Matches("^[a-v0-9]{5,1024}$", created.EventId);
            var state = Assert.Single(await store.GetCalendarProjectionStatesAsync(CalendarId));
            Assert.Equal(3, state.ServerRevision);
            Assert.Equal("synced", state.Status);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Does_not_project_local_or_pending_mutations()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Pending");
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 2, null)], []));
            await store.SaveMeetingAsync(meeting with { Title = "Unconfirmed local edit" });

            var provider = new FakeCalendarProvider();
            var result = await new CalendarProjectionSync(store, provider, CalendarId).SyncAsync();

            Assert.Equal(0, result.Created);
            Assert.Empty(provider.Events);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Updates_calendar_when_it_still_matches_last_projection()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Before");
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 1, null)], []));
            var provider = new FakeCalendarProvider();
            var sync = new CalendarProjectionSync(store, provider, CalendarId);
            await sync.SyncAsync();

            var updated = meeting with { Title = "After" };
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(updated, 2, null)], []));
            var result = await sync.SyncAsync();

            Assert.Equal(1, result.Updated);
            Assert.Equal("After", Assert.Single(provider.Events).Title);
            Assert.Equal(2, Assert.Single(await store.GetCalendarProjectionStatesAsync(CalendarId)).ServerRevision);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Preserves_external_calendar_edits_instead_of_overwriting_them()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Original");
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 1, null)], []));
            var provider = new FakeCalendarProvider();
            var sync = new CalendarProjectionSync(store, provider, CalendarId);
            await sync.SyncAsync();

            provider.EditExternally(CalendarProjectionSync.StableEventId(meeting.Id), title: "External edit");
            var updated = meeting with { Title = "Server edit" };
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(updated, 2, null)], []));
            var result = await sync.SyncAsync();

            Assert.Equal(1, result.Conflicts);
            Assert.Equal("External edit", Assert.Single(provider.Events).Title);
            Assert.Equal("conflict", Assert.Single(await store.GetCalendarProjectionStatesAsync(CalendarId)).Status);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Persists_conflict_when_conditional_update_loses_an_etag_race()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Before");
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 1, null)], []));
            var provider = new FakeCalendarProvider();
            var sync = new CalendarProjectionSync(store, provider, CalendarId);
            await sync.SyncAsync();

            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting with { Title = "Server update" }, 2, null)], []));
            provider.ThrowOnUpdate = true;

            var result = await sync.SyncAsync();

            Assert.Equal(1, result.Conflicts);
            Assert.Equal("Before", Assert.Single(provider.Events).Title);
            var state = Assert.Single(await store.GetCalendarProjectionStatesAsync(CalendarId));
            Assert.Equal("conflict", state.Status);
            Assert.Contains("etag", state.ConflictDetail!, StringComparison.OrdinalIgnoreCase);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Persists_conflict_when_conditional_delete_loses_an_etag_race()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Keep until verified");
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 1, null)], []));
            var provider = new FakeCalendarProvider();
            var sync = new CalendarProjectionSync(store, provider, CalendarId);
            await sync.SyncAsync();

            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 2, DateTimeOffset.UtcNow)], []));
            provider.ThrowOnDelete = true;

            var result = await sync.SyncAsync();

            Assert.Equal(1, result.Conflicts);
            Assert.Single(provider.Events);
            Assert.Equal("conflict", Assert.Single(await store.GetCalendarProjectionStatesAsync(CalendarId)).Status);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Deletes_unchanged_calendar_event_after_server_tombstone()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Delete me");
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 1, null)], []));
            var provider = new FakeCalendarProvider();
            var sync = new CalendarProjectionSync(store, provider, CalendarId);
            await sync.SyncAsync();

            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 2, DateTimeOffset.UtcNow)], []));
            var result = await sync.SyncAsync();

            Assert.Equal(1, result.Deleted);
            Assert.Empty(provider.Events);
            Assert.Empty(await store.GetCalendarProjectionStatesAsync(CalendarId));
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Does_not_delete_calendar_event_that_was_edited_externally()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Delete me");
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 1, null)], []));
            var provider = new FakeCalendarProvider();
            var sync = new CalendarProjectionSync(store, provider, CalendarId);
            await sync.SyncAsync();

            provider.EditExternally(CalendarProjectionSync.StableEventId(meeting.Id), title: "Keep me");
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 2, DateTimeOffset.UtcNow)], []));
            var result = await sync.SyncAsync();

            Assert.Equal(1, result.Conflicts);
            Assert.Single(provider.Events);
            Assert.Equal("Keep me", Assert.Single(provider.Events).Title);
        }
        finally { DeleteDatabase(path); }
    }

    private static Meeting NewMeeting(string title) => new()
    {
        Id = Guid.NewGuid(), MeetingAt = DateTimeOffset.UtcNow.AddHours(2), Title = title
    };

    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"daybell-calendar-{Guid.NewGuid():N}.db");

    private static void DeleteDatabase(string path)
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(path)) File.Delete(path);
        if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
        if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
    }

    private sealed class FakeCalendarProvider : ICalendarEventProvider
    {
        private readonly Dictionary<string, CalendarEventSnapshot> _events = [];
        public IReadOnlyCollection<CalendarEventSnapshot> Events => _events.Values;
        public bool ThrowOnUpdate { get; set; }
        public bool ThrowOnDelete { get; set; }

        public Task<CalendarEventSnapshot?> GetEventAsync(string calendarId, string eventId, CancellationToken cancellationToken = default)
        {
            _events.TryGetValue(eventId, out var result);
            return Task.FromResult(result);
        }

        public Task<IReadOnlyList<CalendarEventSnapshot>> ListEventsAsync(
            string calendarId, DateTimeOffset timeMin, DateTimeOffset timeMax,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CalendarEventSnapshot>>(_events.Values
                .Where(item => item.StartsAt >= timeMin && item.StartsAt <= timeMax).ToArray());

        public Task<CalendarEventSnapshot> CreateEventAsync(string calendarId, CalendarEventDraft draft, CancellationToken cancellationToken = default)
        {
            var created = new CalendarEventSnapshot(draft.EventId, draft.Marker, draft.Title, draft.Description,
                draft.StartsAt, draft.EndsAt, "\"1\"");
            _events.Add(created.EventId, created);
            return Task.FromResult(created);
        }

        public Task<CalendarEventSnapshot> UpdateEventAsync(string calendarId, CalendarEventSnapshot existing, CalendarEventDraft draft, CancellationToken cancellationToken = default)
        {
            if (ThrowOnUpdate)
                throw new CalendarProviderConcurrencyException("ETag mismatch during update.", new InvalidOperationException());
            var updated = new CalendarEventSnapshot(draft.EventId, draft.Marker, draft.Title, draft.Description,
                draft.StartsAt, draft.EndsAt, "\"2\"");
            _events[updated.EventId] = updated;
            return Task.FromResult(updated);
        }

        public Task DeleteEventAsync(string calendarId, CalendarEventSnapshot existing, CancellationToken cancellationToken = default)
        {
            if (ThrowOnDelete)
                throw new CalendarProviderConcurrencyException("ETag mismatch during delete.", new InvalidOperationException());
            _events.Remove(existing.EventId);
            return Task.CompletedTask;
        }

        public void EditExternally(string eventId, string title)
        {
            var current = _events[eventId];
            _events[eventId] = current with { Title = title, ETag = "\"external\""};
        }
    }
}
