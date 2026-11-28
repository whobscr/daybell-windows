using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Windows.Persistence;
using DayBell.Windows.Sync;
using Microsoft.Data.Sqlite;

namespace DayBell.Core.Tests;

public sealed class OutageCalendarExchangeTests
{
    private const string CalendarId = "primary";

    [Fact]
    public async Task Publishes_unconfirmed_meeting_only_when_personalhub_is_unavailable()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Offline meeting");
            await store.SaveMeetingAsync(meeting);
            var pendingBefore = await store.GetPendingMutationsAsync();
            var provider = new FakeCalendarProvider();

            var onlineResult = await new OutageCalendarExchange(store, provider, CalendarId)
                .SyncAsync(personalHubUnavailable: false);
            Assert.Equal(0, onlineResult.Created);
            Assert.Empty(provider.Events);

            var result = await new OutageCalendarExchange(store, provider, CalendarId)
                .SyncAsync(personalHubUnavailable: true);

            Assert.Equal(1, result.Created);
            var calendarEvent = Assert.Single(provider.Events);
            Assert.Equal(OutageCalendarExchange.StableEventId(meeting.Id), calendarEvent.EventId);
            Assert.Equal(OutageCalendarExchange.Marker(meeting.Id, pendingBefore[0].MutationId), calendarEvent.Marker);
            Assert.Contains("не подтверждено", calendarEvent.Title, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, (await store.GetPendingMutationsAsync()).Count);
            Assert.Single(await store.GetOutageCalendarExchangeStatesAsync(CalendarId));
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Updates_existing_emergency_copy_to_latest_pending_snapshot()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Initial offline title");
            await store.SaveMeetingAsync(meeting);
            var provider = new FakeCalendarProvider();
            var exchange = new OutageCalendarExchange(store, provider, CalendarId);
            await exchange.SyncAsync(personalHubUnavailable: true);
            var originalMutation = Assert.Single(await store.GetPendingMutationsAsync());

            var updatedMeeting = meeting with { Title = "Latest offline title" };
            await store.SaveMeetingAsync(updatedMeeting);
            var pending = await store.GetPendingMutationsAsync();
            var latestMutation = pending.OrderBy(item => item.Sequence).Last();

            var result = await exchange.SyncAsync(personalHubUnavailable: true);

            Assert.Equal(1, result.Updated);
            var calendarEvent = Assert.Single(provider.Events);
            Assert.Contains("Latest offline title", calendarEvent.Title);
            Assert.Equal(OutageCalendarExchange.Marker(meeting.Id, latestMutation.MutationId), calendarEvent.Marker);
            Assert.NotEqual(originalMutation.MutationId, latestMutation.MutationId);
            Assert.Equal(2, pending.Count);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Removes_emergency_copy_only_after_server_receipt()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Confirmed later");
            await store.SaveMeetingAsync(meeting);
            var mutation = Assert.Single(await store.GetPendingMutationsAsync());
            var provider = new FakeCalendarProvider();
            var exchange = new OutageCalendarExchange(store, provider, CalendarId);
            await exchange.SyncAsync(personalHubUnavailable: true);
            Assert.Single(provider.Events);

            await store.CompleteMutationAsync(mutation.MutationId, 1);
            var result = await exchange.SyncAsync(personalHubUnavailable: false);

            Assert.Equal(1, result.Deleted);
            Assert.Empty(provider.Events);
            Assert.Empty(await store.GetOutageCalendarExchangeStatesAsync(CalendarId));
            Assert.Empty(await store.GetPendingMutationsAsync());
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Preserves_calendar_edit_when_cleaning_up_after_recovery()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Do not overwrite");
            await store.SaveMeetingAsync(meeting);
            var mutation = Assert.Single(await store.GetPendingMutationsAsync());
            var provider = new FakeCalendarProvider();
            var exchange = new OutageCalendarExchange(store, provider, CalendarId);
            await exchange.SyncAsync(personalHubUnavailable: true);
            provider.EditExternally(OutageCalendarExchange.StableEventId(meeting.Id), "Edited while offline");
            await store.CompleteMutationAsync(mutation.MutationId, 1);

            var result = await exchange.SyncAsync(personalHubUnavailable: false);

            Assert.Equal(1, result.Conflicts);
            Assert.Equal("Edited while offline", Assert.Single(provider.Events).Title);
            Assert.Equal("conflict", Assert.Single(await store.GetOutageCalendarExchangeStatesAsync(CalendarId)).Status);
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Represents_delete_of_confirmed_meeting_without_removing_confirmed_calendar_event()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Confirmed meeting");
            await store.ApplyServerSnapshotAsync(new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(meeting, 3, null)], []));
            var provider = new FakeCalendarProvider();
            var confirmedDraft = new CalendarEventDraft(
                CalendarProjectionSync.StableEventId(meeting.Id),
                CalendarProjectionSync.Marker(meeting.Id),
                meeting.Title, meeting.Description, meeting.MeetingAt,
                meeting.MeetingAt + TimeSpan.FromMinutes(30));
            await provider.CreateEventAsync(CalendarId, confirmedDraft);
            await store.DeleteMeetingAsync(meeting.Id);

            var result = await new OutageCalendarExchange(store, provider, CalendarId)
                .SyncAsync(personalHubUnavailable: true);

            Assert.Equal(1, result.Created);
            Assert.Equal(2, provider.Events.Count);
            Assert.Contains(provider.Events, item => item.EventId == confirmedDraft.EventId &&
                item.Marker == CalendarProjectionSync.Marker(meeting.Id));
            var overlay = Assert.Single(provider.Events.Where(item =>
                item.EventId == OutageCalendarExchange.StableEventId(meeting.Id)));
            Assert.Contains("удаление не подтверждено", overlay.Title, StringComparison.OrdinalIgnoreCase);
            var repeated = await new OutageCalendarExchange(store, provider, CalendarId)
                .SyncAsync(personalHubUnavailable: true);
            Assert.Equal(1, repeated.Unchanged);
            Assert.Equal(2, provider.Events.Count);
            Assert.Single(await store.GetPendingMutationsAsync());
        }
        finally { DeleteDatabase(path); }
    }

    [Fact]
    public async Task Deletes_its_emergency_event_when_local_meeting_is_deleted_during_outage()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = NewMeeting("Delete during outage");
            await store.SaveMeetingAsync(meeting);
            var provider = new FakeCalendarProvider();
            var exchange = new OutageCalendarExchange(store, provider, CalendarId);
            await exchange.SyncAsync(personalHubUnavailable: true);
            Assert.Single(provider.Events);

            await store.DeleteMeetingAsync(meeting.Id);
            var result = await exchange.SyncAsync(personalHubUnavailable: true);

            Assert.Equal(1, result.Deleted);
            Assert.Empty(provider.Events);
            Assert.Empty(await store.GetOutageCalendarExchangeStatesAsync(CalendarId));
            Assert.Equal(2, (await store.GetPendingMutationsAsync()).Count);
        }
        finally { DeleteDatabase(path); }
    }

    private static Meeting NewMeeting(string title) => new()
    {
        Id = Guid.NewGuid(),
        MeetingAt = DateTimeOffset.UtcNow.AddHours(2),
        Title = title,
        Source = "DayBell",
        Description = "Outage exchange test",
        LeadMinutes = 5
    };

    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"daybell-outage-{Guid.NewGuid():N}.db");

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

        public Task<CalendarEventSnapshot?> GetEventAsync(
            string calendarId, string eventId, CancellationToken cancellationToken = default)
        {
            _events.TryGetValue(eventId, out var item);
            return Task.FromResult(item);
        }

        public Task<IReadOnlyList<CalendarEventSnapshot>> ListEventsAsync(
            string calendarId, DateTimeOffset timeMin, DateTimeOffset timeMax,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CalendarEventSnapshot>>(_events.Values.ToArray());

        public Task<CalendarEventSnapshot> CreateEventAsync(
            string calendarId, CalendarEventDraft draft, CancellationToken cancellationToken = default)
        {
            var item = new CalendarEventSnapshot(draft.EventId, draft.Marker, draft.Title, draft.Description,
                draft.StartsAt, draft.EndsAt, "\"1\"");
            _events.Add(item.EventId, item);
            return Task.FromResult(item);
        }

        public Task<CalendarEventSnapshot> UpdateEventAsync(
            string calendarId, CalendarEventSnapshot existing, CalendarEventDraft draft,
            CancellationToken cancellationToken = default)
        {
            var item = new CalendarEventSnapshot(draft.EventId, draft.Marker, draft.Title, draft.Description,
                draft.StartsAt, draft.EndsAt, "\"2\"");
            _events[item.EventId] = item;
            return Task.FromResult(item);
        }

        public Task DeleteEventAsync(
            string calendarId, CalendarEventSnapshot existing, CancellationToken cancellationToken = default)
        {
            _events.Remove(existing.EventId);
            return Task.CompletedTask;
        }

        public void EditExternally(string eventId, string title)
        {
            var item = _events[eventId];
            _events[eventId] = item with { Title = title, ETag = "\"external\"" };
        }
    }
}
