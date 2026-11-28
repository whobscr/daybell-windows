using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Windows.Persistence;

namespace DayBell.Core.Tests;

public sealed class RealtimeSyncStoreTests
{
    [Fact]
    public async Task Snapshot_and_event_commit_domain_state_with_cursor_atomically_and_deduplicate_replay()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-realtime-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var first = new Meeting
            {
                Id = Guid.NewGuid(),
                MeetingAt = DateTimeOffset.UtcNow.AddHours(1),
                Title = "From snapshot",
                Source = "PersonalHub"
            };
            var snapshot = new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(first, 4, null)], []);

            await store.ApplyRealtimeSnapshotAsync(snapshot, "user-1", "credential-a", 10);
            var cursor = await store.GetRealtimeSyncStateAsync("user-1");
            Assert.NotNull(cursor);
            Assert.Equal(10, cursor.LastSequence);
            Assert.Equal("credential-a", cursor.CredentialFingerprint);
            Assert.Equal("From snapshot", (await store.GetMeetingAsync(first.Id))!.Title);

            var staleEvent = new DayBellServerSnapshot(
                [new ServerMeetingSnapshot(first with { Title = "Stale replay" }, 3, null)], []);
            await store.ApplyRealtimeEventAsync(staleEvent, "user-1", "credential-a", 9);
            Assert.Equal("From snapshot", (await store.GetMeetingAsync(first.Id))!.Title);
            Assert.Equal(10, (await store.GetRealtimeSyncStateAsync("user-1"))!.LastSequence);

            var second = new Meeting
            {
                Id = Guid.NewGuid(),
                MeetingAt = DateTimeOffset.UtcNow.AddHours(2),
                Title = "Realtime event",
                Source = "PersonalHub"
            };
            await store.ApplyRealtimeEventAsync(
                new DayBellServerSnapshot([new ServerMeetingSnapshot(second, 1, null)], []),
                "user-1", "credential-a", 11);

            Assert.Equal("Realtime event", (await store.GetMeetingAsync(second.Id))!.Title);
            Assert.Equal(11, (await store.GetRealtimeSyncStateAsync("user-1"))!.LastSequence);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task New_credential_identity_can_replace_cursor_without_reusing_old_high_water_mark()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-realtime-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = new Meeting
            {
                Id = Guid.NewGuid(),
                MeetingAt = DateTimeOffset.UtcNow.AddHours(1),
                Title = "Current",
                Source = "PersonalHub"
            };
            await store.ApplyRealtimeSnapshotAsync(
                new DayBellServerSnapshot([new ServerMeetingSnapshot(meeting, 1, null)], []),
                "user-1", "credential-a", 100);

            await store.ApplyRealtimeSnapshotAsync(
                new DayBellServerSnapshot([new ServerMeetingSnapshot(meeting with { Title = "Reauthenticated" }, 2, null)], []),
                "user-1", "credential-b", 2);

            Assert.Equal("Reauthenticated", (await store.GetMeetingAsync(meeting.Id))!.Title);
            var state = await store.GetRealtimeSyncStateAsync("user-1");
            Assert.NotNull(state);
            Assert.Equal("credential-b", state.CredentialFingerprint);
            Assert.Equal(2, state.LastSequence);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
