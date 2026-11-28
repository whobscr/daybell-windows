using System.Net;
using System.Text;
using System.Text.Json;
using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Windows.Persistence;
using DayBell.Windows.Sync;
using Microsoft.Data.Sqlite;

namespace DayBell.Core.Tests;

public sealed class PersonalHubOutboxSyncTests
{
    [Fact]
    public async Task Mutations_are_dispatched_in_order_and_next_update_uses_committed_revision()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = new Meeting
            {
                Id = Guid.NewGuid(),
                MeetingAt = DateTimeOffset.UtcNow.AddHours(2),
                Title = "First version"
            };
            await store.SaveMeetingAsync(meeting);
            await store.SaveMeetingAsync(meeting with { Title = "Latest local version" });

            var requests = new List<(HttpMethod Method, string Path, JsonDocument Body)>();
            var handler = new StubHandler(async (request, cancellationToken) =>
            {
                var bodyText = await request.Content!.ReadAsStringAsync(cancellationToken);
                requests.Add((request.Method, request.RequestUri!.AbsolutePath, JsonDocument.Parse(bodyText)));
                var revision = request.Method == HttpMethod.Post ? 1 : 2;
                var title = request.Method == HttpMethod.Post ? "First version" : "Latest local version";
                var responseJson = JsonSerializer.Serialize(new
                {
                    id = meeting.Id,
                    starts_at = meeting.MeetingAt,
                    title,
                    source = "",
                    description = "",
                    lead_minutes = 5,
                    cancelled = false,
                    completed = false,
                    snooze_until = (DateTimeOffset?)null,
                    snooze_count = 0,
                    recurrence_series_id = (Guid?)null,
                    occurrence_date = (DateOnly?)null,
                    recurrence_exception = false,
                    revision,
                    deleted_at = (DateTimeOffset?)null,
                    updated_at = DateTimeOffset.UtcNow
                });
                return new HttpResponseMessage(request.Method == HttpMethod.Post ? HttpStatusCode.Created : HttpStatusCode.OK)
                {
                    Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
                };
            });
            using var client = new PersonalHubClient(new PersonalHubCredentials("http://localhost:8000", "test-token"), handler);

            var result = await new PersonalHubOutboxSync(store, client).SyncAsync();

            Assert.Equal(new OutboxSyncResult(2, 0, 0, false), result);
            Assert.Equal(2, requests.Count);
            Assert.Equal(HttpMethod.Post, requests[0].Method);
            Assert.Equal(HttpMethod.Patch, requests[1].Method);
            Assert.Equal("/v1/daybell/meetings", requests[0].Path);
            Assert.Equal($"/v1/daybell/meetings/{meeting.Id}", requests[1].Path);
            Assert.Equal(1, requests[1].Body.RootElement.GetProperty("expected_revision").GetInt32());
            Assert.Equal("Latest local version", requests[1].Body.RootElement.GetProperty("title").GetString());
            Assert.Equal(2, await store.GetServerRevisionAsync("meeting", meeting.Id));
            Assert.Equal("Latest local version", (await store.GetMeetingAsync(meeting.Id))!.Title);
            Assert.Empty(await store.GetPendingMutationsAsync());
            foreach (var request in requests) request.Body.Dispose();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
        }
    }

    [Fact]
    public async Task Ambiguous_network_failure_retries_the_same_mutation_id_and_payload()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = new Meeting { Id = Guid.NewGuid(), MeetingAt = DateTimeOffset.UtcNow.AddHours(1), Title = "Retry me" };
            await store.SaveMeetingAsync(meeting);
            var firstMutation = Assert.Single(await store.GetPendingMutationsAsync());

            var attempts = 0;
            var sentBodies = new List<string>();
            var handler = new StubHandler(async (request, cancellationToken) =>
            {
                sentBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                if (Interlocked.Increment(ref attempts) == 1)
                    throw new HttpRequestException("Response was lost after sending.");
                var responseJson = JsonSerializer.Serialize(new
                {
                    id = meeting.Id, starts_at = meeting.MeetingAt, title = meeting.Title,
                    source = "", description = "", lead_minutes = 5, cancelled = false,
                    completed = false, snooze_until = (DateTimeOffset?)null, snooze_count = 0,
                    recurrence_series_id = (Guid?)null, occurrence_date = (DateOnly?)null,
                    recurrence_exception = false, revision = 1, deleted_at = (DateTimeOffset?)null,
                    updated_at = DateTimeOffset.UtcNow
                });
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
                };
            });
            using var client = new PersonalHubClient(new PersonalHubCredentials("http://localhost:8000", "test-token"), handler);
            var sync = new PersonalHubOutboxSync(store, client);

            var failed = await sync.SyncAsync();
            Assert.Equal(1, failed.Retried);
            Assert.True(failed.StoppedByNetworkFailure);
            var retry = Assert.Single(await store.GetPendingMutationsAsync());
            Assert.Equal(firstMutation.MutationId, retry.MutationId);
            Assert.Equal(firstMutation.PayloadJson, retry.PayloadJson);
            Assert.Equal("retry", retry.Status);

            var recovered = await sync.SyncAsync();
            Assert.Equal(1, recovered.Committed);
            Assert.Equal(2, sentBodies.Count);
            using var firstBody = JsonDocument.Parse(sentBodies[0]);
            using var secondBody = JsonDocument.Parse(sentBodies[1]);
            Assert.Equal(
                firstBody.RootElement.GetProperty("mutation_id").GetString(),
                secondBody.RootElement.GetProperty("mutation_id").GetString());
            Assert.Equal(sentBodies[0], sentBodies[1]);
            Assert.Empty(await store.GetPendingMutationsAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
        }
    }

    [Fact]
    public async Task Authentication_failure_does_not_trigger_outage_mode()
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
                Title = "Auth failure"
            };
            await store.SaveMeetingAsync(meeting);
            var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("{\"detail\":\"invalid token\"}", Encoding.UTF8, "application/json")
            }));
            using var client = new PersonalHubClient(
                new PersonalHubCredentials("http://localhost:8000", "expired-token"), handler);

            var result = await new PersonalHubOutboxSync(store, client).SyncAsync();

            Assert.Equal(1, result.Retried);
            Assert.False(result.StoppedByNetworkFailure);
            Assert.Equal("retry", Assert.Single(await store.GetPendingMutationsAsync()).Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
        }
    }

    [Fact]
    public async Task Revision_conflict_blocks_later_mutations_for_the_same_aggregate()
    {
        var path = NewPath();
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var meeting = new Meeting { Id = Guid.NewGuid(), MeetingAt = DateTimeOffset.UtcNow.AddHours(1), Title = "Conflict" };
            await store.SaveMeetingAsync(meeting);
            await store.SaveMeetingAsync(meeting with { Title = "Later edit" });

            var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent("{\"detail\":{\"code\":\"revision_conflict\",\"current_revision\":3}}", Encoding.UTF8, "application/json")
            }));
            using var client = new PersonalHubClient(new PersonalHubCredentials("http://localhost:8000", "test-token"), handler);

            var result = await new PersonalHubOutboxSync(store, client).SyncAsync();

            Assert.Equal(1, result.Conflicts);
            Assert.True(await store.HasConflictedMutationAsync("meeting", meeting.Id));
            var remaining = Assert.Single(await store.GetPendingMutationsAsync());
            Assert.Equal("pending", remaining.Status);
            Assert.Equal("Later edit", JsonDocument.Parse(remaining.PayloadJson).RootElement.GetProperty("Title").GetString());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + "-shm")) File.Delete(path + "-shm");
            if (File.Exists(path + "-wal")) File.Delete(path + "-wal");
        }
    }

    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"daybell-outbox-{Guid.NewGuid():N}.db");

    private sealed class StubHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
