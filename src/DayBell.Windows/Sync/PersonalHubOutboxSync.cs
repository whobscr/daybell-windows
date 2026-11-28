using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Core.Recurrence;

namespace DayBell.Windows.Sync;

public sealed record OutboxSyncResult(int Committed, int Conflicts, int Retried, bool StoppedByNetworkFailure);

/// <summary>Dispatches durable local mutations to PersonalHub in per-aggregate FIFO order.</summary>
public sealed class PersonalHubOutboxSync(IDayBellStore store, PersonalHubClient client)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<OutboxSyncResult> SyncAsync(CancellationToken cancellationToken = default)
    {
        var committed = 0;
        var conflicts = 0;
        var retried = 0;
        var stoppedByNetworkFailure = false;

        // Re-read after each commit: the next mutation for this aggregate can now
        // safely use the revision returned by the server.
        for (var processed = 0; processed < 100; processed++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pending = await store.GetPendingMutationsAsync(100, cancellationToken);
            if (pending.Count == 0) break;

            OutboxMutation? next = null;
            foreach (var candidate in pending)
            {
                if (await store.HasConflictedMutationAsync(candidate.AggregateType, candidate.AggregateId, cancellationToken))
                    continue;

                // Only the oldest outstanding mutation for an aggregate may be sent.
                var hasEarlier = pending.Any(other =>
                    other.AggregateType == candidate.AggregateType &&
                    other.AggregateId == candidate.AggregateId &&
                    other.Sequence < candidate.Sequence);
                if (hasEarlier) continue;

                if (candidate.AggregateType == "meeting")
                {
                    var meeting = Deserialize<Meeting>(candidate.PayloadJson);
                    if (meeting.RecurrenceSeriesId is { } seriesId &&
                        await store.HasConflictedMutationAsync("series", seriesId, cancellationToken))
                        continue;
                }

                next = candidate;
                break;
            }

            if (next is null) break;

            var currentRevision = await store.GetServerRevisionAsync(next.AggregateType, next.AggregateId, cancellationToken);
            await store.MarkMutationAttemptedAsync(next.MutationId, currentRevision, cancellationToken);
            try
            {
                // A retry must retain the exact optimistic-concurrency baseline from
                // its first attempt, even if a later snapshot observes newer server state.
                var revision = next.ExpectedRevision ?? currentRevision;
                var deleted = next.Operation == "delete";
                int serverRevision;

                if (next.AggregateType == "meeting")
                {
                    var meeting = Deserialize<Meeting>(next.PayloadJson);
                    if (deleted)
                    {
                        if (revision is null)
                        {
                            // A create that was locally deleted before first sync is still
                            // sent first (FIFO); this branch is only a defensive guard.
                            await store.MarkMutationConflictAsync(next.MutationId, "Cannot delete a meeting that has never been committed by PersonalHub.", cancellationToken);
                            conflicts++;
                            continue;
                        }
                        var result = await client.DeleteMeetingAsync(next.AggregateId, next.MutationId, revision.Value, cancellationToken);
                        serverRevision = ReadRevision(result);
                    }
                    else
                    {
                        var response = revision is null
                            ? await client.CreateMeetingAsync(meeting, next.MutationId, cancellationToken)
                            : await client.UpdateMeetingAsync(meeting, next.MutationId, revision.Value, cancellationToken);
                        serverRevision = response.Revision;
                        await store.CompleteMutationAsync(next.MutationId, serverRevision, cancellationToken: cancellationToken);
                        var snapshot = new PersonalHubSnapshot([response], []).ToDomainSnapshot();
                        await store.ApplyServerSnapshotAsync(snapshot, cancellationToken);
                        committed++;
                        continue;
                    }
                }
                else if (next.AggregateType == "series")
                {
                    var series = Deserialize<WeeklyRecurrence>(next.PayloadJson);
                    if (deleted)
                    {
                        if (revision is null)
                        {
                            await store.MarkMutationConflictAsync(next.MutationId, "Cannot delete a recurrence series that has never been committed by PersonalHub.", cancellationToken);
                            conflicts++;
                            continue;
                        }
                        var result = await client.DeleteSeriesAsync(next.AggregateId, next.MutationId, revision.Value, cancellationToken);
                        serverRevision = ReadRevision(result);
                    }
                    else
                    {
                        var response = revision is null
                            ? await client.CreateSeriesAsync(series, next.MutationId, cancellationToken)
                            : await client.UpdateSeriesAsync(series, next.MutationId, revision.Value, cancellationToken);
                        serverRevision = response.Revision;
                        await store.CompleteMutationAsync(next.MutationId, serverRevision, cancellationToken: cancellationToken);
                        var snapshot = new PersonalHubSnapshot([], [response]).ToDomainSnapshot();
                        await store.ApplyServerSnapshotAsync(snapshot, cancellationToken);
                        committed++;
                        continue;
                    }
                }
                else
                {
                    await store.MarkMutationConflictAsync(next.MutationId, $"Unsupported aggregate type: {next.AggregateType}", cancellationToken);
                    conflicts++;
                    continue;
                }

                await store.CompleteMutationAsync(next.MutationId, serverRevision, deleted: true, cancellationToken);
                committed++;
            }
            catch (HttpRequestException exception) when ((int?)exception.StatusCode == 409)
            {
                await store.MarkMutationConflictAsync(next.MutationId, exception.Message, cancellationToken);
                conflicts++;
            }
            catch (HttpRequestException exception) when (exception.StatusCode is not null &&
                (int)exception.StatusCode is 400 or 404 or 410 or 422)
            {
                // Invalid payload or a missing/deleted parent requires explicit repair.
                await store.MarkMutationConflictAsync(next.MutationId, exception.Message, cancellationToken);
                conflicts++;
            }
            catch (HttpRequestException exception) when (exception.StatusCode is not null)
            {
                // Authentication, rate limits and server errors are recoverable after
                // credentials/service availability are restored.
                await store.RecordMutationFailureAsync(next.MutationId, exception.Message, cancellationToken);
                retried++;
                // Authentication/permission failures are not outages: publishing unconfirmed
                // events to Calendar in that state would hide a credentials problem.
                stoppedByNetworkFailure = exception.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                    || (int)exception.StatusCode >= 500;
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException)
            {
                await store.RecordMutationFailureAsync(next.MutationId, exception.Message, cancellationToken);
                retried++;
                stoppedByNetworkFailure = true;
                break;
            }
        }

        return new OutboxSyncResult(committed, conflicts, retried, stoppedByNetworkFailure);
    }

    private static T Deserialize<T>(string json) =>
        JsonSerializer.Deserialize<T>(json, JsonOptions) ??
        throw new InvalidOperationException($"Could not deserialize queued {typeof(T).Name} payload.");

    private static int ReadRevision(JsonElement response)
    {
        if (response.TryGetProperty("revision", out var revision) && revision.TryGetInt32(out var value))
            return value;
        throw new InvalidOperationException("PersonalHub delete response did not contain a valid revision.");
    }
}
