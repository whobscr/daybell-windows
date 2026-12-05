using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Core.Recurrence;

namespace DayBell.Windows.Sync;

public sealed record OutboxSyncResult(int Committed, int Conflicts, int Retried, bool StoppedByNetworkFailure, int Failed = 0);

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
        var failed = 0;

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
                    var updatedAt = ReadMutationUpdatedAt(next);
                    if (deleted)
                    {
                        if (revision is null)
                        {
                            // A create that was locally deleted before first sync is still
                            // sent first (FIFO); this branch is only a defensive guard.
                            await store.MarkMutationCommittedAsync(next.MutationId, cancellationToken);
                            committed++;
                            continue;
                        }
                        var result = await client.DeleteMeetingAsync(next.AggregateId, next.MutationId, revision.Value, updatedAt, cancellationToken);
                        serverRevision = ReadRevision(result);
                    }
                    else
                    {
                        var response = revision is null
                            ? await client.CreateMeetingAsync(meeting, next.MutationId, updatedAt, cancellationToken)
                            : await client.UpdateMeetingAsync(meeting, next.MutationId, revision.Value, updatedAt, cancellationToken);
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
                    var updatedAt = ReadMutationUpdatedAt(next);
                    if (deleted)
                    {
                        if (revision is null)
                        {
                            await store.MarkMutationCommittedAsync(next.MutationId, cancellationToken);
                            committed++;
                            continue;
                        }
                        var result = await client.DeleteSeriesAsync(next.AggregateId, next.MutationId, revision.Value, updatedAt, cancellationToken);
                        serverRevision = ReadRevision(result);
                    }
                    else
                    {
                        var response = revision is null
                            ? await client.CreateSeriesAsync(series, next.MutationId, updatedAt, cancellationToken)
                            : await client.UpdateSeriesAsync(series, next.MutationId, revision.Value, updatedAt, cancellationToken);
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
                    await store.MarkMutationFailedAsync(next.MutationId, $"Unsupported aggregate type: {next.AggregateType}", cancellationToken);
                    failed++;
                    continue;
                }

                await store.CompleteMutationAsync(next.MutationId, serverRevision, deleted: true, cancellationToken);
                committed++;
            }
            catch (HttpRequestException exception) when ((int?)exception.StatusCode is 409 or 404 or 410)
            {
                try
                {
                    var latestSnapshot = await client.GetSnapshotAsync(cancellationToken);
                    await store.MarkMutationConflictAsync(next.MutationId, exception.Message, cancellationToken);
                    var latestLocal = (await store.GetConflictedMutationsAsync(cancellationToken))
                        .FirstOrDefault(item => item.AggregateType == next.AggregateType && item.AggregateId == next.AggregateId);
                    if (latestLocal is null)
                        throw new InvalidOperationException("The conflicted local mutation could not be found.");

                    var serverRecordExists = next.AggregateType == "meeting"
                        ? latestSnapshot.Meetings.Any(item => item.Id == next.AggregateId)
                        : latestSnapshot.RecurrenceSeries.Any(item => item.Id == next.AggregateId);
                    var serverUpdatedAt = next.AggregateType == "meeting"
                        ? latestSnapshot.Meetings.FirstOrDefault(item => item.Id == next.AggregateId)?.UpdatedAt
                        : latestSnapshot.RecurrenceSeries.FirstOrDefault(item => item.Id == next.AggregateId)?.UpdatedAt;
                    var serverHasDeletedParent = false;
                    if (next.AggregateType == "meeting")
                    {
                        using var localPayload = JsonDocument.Parse(latestLocal.PayloadJson);
                        if ((localPayload.RootElement.TryGetProperty("recurrenceSeriesId", out var parentId) ||
                             localPayload.RootElement.TryGetProperty("RecurrenceSeriesId", out parentId)) &&
                            parentId.ValueKind == JsonValueKind.String)
                        {
                            serverHasDeletedParent = latestSnapshot.RecurrenceSeries.All(item =>
                                item.Id.ToString() != parentId.GetString() || item.DeletedAt is not null);
                        }
                    }

                    var localIsNewer = !serverRecordExists ||
                        (serverUpdatedAt is { } timestamp && latestLocal.CreatedAt > timestamp);
                    if (localIsNewer && !serverHasDeletedParent)
                        await store.ResolveConflictKeepLocalAsync(next.MutationId, latestSnapshot.ToDomainSnapshot(), cancellationToken);
                    else
                        await store.ResolveConflictKeepServerAsync(next.MutationId, latestSnapshot.ToDomainSnapshot(), cancellationToken);
                    conflicts++;
                }
                catch (HttpRequestException snapshotError)
                {
                    await store.RecordMutationFailureAsync(next.MutationId, snapshotError.Message, cancellationToken);
                    retried++;
                    stoppedByNetworkFailure = true;
                    break;
                }
            }
            catch (HttpRequestException exception) when (exception.StatusCode is not null &&
                (int)exception.StatusCode is 400 or 422)
            {
                // Validation errors are not concurrent edits. Keep the failed mutation for diagnostics,
                // but do not block later user edits or expose a manual conflict-resolution workflow.
                await store.MarkMutationFailedAsync(next.MutationId, exception.Message, cancellationToken);
                failed++;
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

        return new OutboxSyncResult(committed, conflicts, retried, stoppedByNetworkFailure, failed);
    }

    private static DateTimeOffset? ReadMutationUpdatedAt(OutboxMutation mutation)
    {
        try
        {
            using var document = JsonDocument.Parse(mutation.PayloadJson);
            if (document.RootElement.TryGetProperty("updated_at", out var value) &&
                value.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(value.GetString(), out var parsed))
                return parsed;
        }
        catch (JsonException) { }

        // Old attempted mutations must be retried byte-for-byte to preserve their idempotency receipt.
        return mutation.AttemptCount == 0 ? mutation.CreatedAt : null;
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
