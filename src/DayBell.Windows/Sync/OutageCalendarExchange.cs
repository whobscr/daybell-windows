using System.Text.Json;
using DayBell.Core.Meetings;
using DayBell.Core.Persistence;

namespace DayBell.Windows.Sync;

public sealed record OutageCalendarExchangeResult(int Created, int Updated, int Deleted, int Unchanged, int Conflicts, int Skipped);

/// <summary>
/// Publishes unconfirmed local meeting mutations to a separate, clearly marked Calendar
/// event namespace only after PersonalHub has failed. Calendar never confirms the outbox.
/// </summary>
public sealed class OutageCalendarExchange(
    IDayBellStore store,
    ICalendarEventProvider provider,
    string calendarId)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan EventDuration = TimeSpan.FromMinutes(30);

    public async Task<OutageCalendarExchangeResult> SyncAsync(
        bool personalHubUnavailable,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(calendarId))
            throw new ArgumentException("A target calendar ID is required.", nameof(calendarId));

        var created = 0;
        var updated = 0;
        var deleted = 0;
        var unchanged = 0;
        var conflicts = 0;
        var skipped = 0;
        var pending = await store.GetPendingMutationsAsync(1000, cancellationToken);

        // Only the newest immutable mutation snapshot for each meeting is shown in Calendar.
        var latest = pending
            .Where(item => item.AggregateType == "meeting")
            .GroupBy(item => item.AggregateId)
            .Select(group => group.OrderByDescending(item => item.Sequence).First())
            .ToDictionary(item => item.AggregateId);

        var states = await store.GetOutageCalendarExchangeStatesAsync(calendarId, cancellationToken);
        var statesByMeeting = states.ToDictionary(item => item.MeetingId);

        if (personalHubUnavailable)
        {
            foreach (var mutation in latest.Values.OrderBy(item => item.Sequence))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (await store.HasConflictedMutationAsync("meeting", mutation.AggregateId, cancellationToken))
                {
                    skipped++;
                    continue;
                }

                statesByMeeting.TryGetValue(mutation.AggregateId, out var state);
                if (mutation.Operation == "delete")
                {
                    if (state is null)
                    {
                        var tombstoneResult = await PublishEmergencyDeleteAsync(
                            mutation.AggregateId, mutation.MutationId, state, cancellationToken);
                        switch (tombstoneResult)
                        {
                            case "created": created++; break;
                            case "updated": updated++; break;
                            case "deleted": deleted++; break;
                            case "unchanged": unchanged++; break;
                            case "conflict": conflicts++; break;
                            default: skipped++; break;
                        }
                    }
                    else
                    {
                        var deleteResult = await DeleteEmergencyEventAsync(state, cancellationToken);
                        if (deleteResult == "deleted") deleted++;
                        else if (deleteResult == "conflict") conflicts++;
                        else unchanged++;
                    }
                    continue;
                }

                Meeting meeting;
                try
                {
                    meeting = JsonSerializer.Deserialize<Meeting>(mutation.PayloadJson, JsonOptions)
                        ?? throw new JsonException("Empty meeting payload.");
                }
                catch (JsonException)
                {
                    skipped++;
                    continue;
                }

                var draft = CreateDraft(meeting, mutation.MutationId);
                var result = await PublishEmergencyEventAsync(meeting.Id, mutation.MutationId, draft, state, cancellationToken);
                switch (result)
                {
                    case "created": created++; break;
                    case "updated": updated++; break;
                    case "unchanged": unchanged++; break;
                    case "conflict": conflicts++; break;
                    default: skipped++; break;
                }
            }
        }

        // During an outage, do not infer that a mutation is confirmed from a truncated
        // pending page or from local state. Cleanup is recovery-only after REST receipts.
        if (personalHubUnavailable)
            return new OutageCalendarExchangeResult(created, updated, deleted, unchanged, conflicts, skipped);

        // Once the outbox mutation is no longer pending, its server receipt has been
        // persisted. Remove only the unchanged emergency copy; never delete Calendar edits.
        foreach (var state in states)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (latest.ContainsKey(state.MeetingId) || state.Status == "conflict")
                continue;
            if (await store.HasConflictedMutationAsync("meeting", state.MeetingId, cancellationToken))
                continue;
            if (await store.GetServerRevisionAsync("meeting", state.MeetingId, cancellationToken) is null)
                continue;

            var cleanup = await DeleteEmergencyEventAsync(state, cancellationToken);
            if (cleanup == "deleted") deleted++;
            else if (cleanup == "conflict") conflicts++;
            else unchanged++;
        }

        return new OutageCalendarExchangeResult(created, updated, deleted, unchanged, conflicts, skipped);
    }

    public static string StableEventId(Guid meetingId)
    {
        var projected = CalendarProjectionSync.StableEventId(meetingId);
        return "do" + projected[2..];
    }

    public static string Marker(Guid meetingId, Guid mutationId) =>
        $"daybell://outage/meeting/{meetingId:D}/{mutationId:D}";

    private async Task<string> PublishEmergencyDeleteAsync(
        Guid meetingId,
        Guid mutationId,
        OutageCalendarExchangeState? state,
        CancellationToken cancellationToken)
    {
        // Keep the last server-confirmed Calendar event intact while the delete is
        // unconfirmed. A separate overlay communicates the pending deletion.
        var confirmed = await provider.GetEventAsync(
            calendarId, CalendarProjectionSync.StableEventId(meetingId), cancellationToken);
        if (confirmed is null || confirmed.Marker != CalendarProjectionSync.Marker(meetingId))
        {
            // A never-confirmed local create has no canonical Calendar event to mask;
            // remove only the emergency copy that DayBell itself previously created.
            return state is null ? "skipped" : await DeleteEmergencyEventAsync(state, cancellationToken);
        }

        var marker = Marker(meetingId, mutationId);
        var draft = new CalendarEventDraft(
            StableEventId(meetingId),
            marker,
            $"⏳ [DayBell — удаление не подтверждено] {confirmed.Title}",
            (string.IsNullOrWhiteSpace(confirmed.Description) ? "" : confirmed.Description + Environment.NewLine + Environment.NewLine) +
            "⏳ DayBell: встреча удалена локально, но PersonalHub ещё не подтвердил удаление. Исходное событие оставлено без изменений.",
            confirmed.StartsAt,
            confirmed.EndsAt);
        return await PublishEmergencyEventAsync(meetingId, mutationId, draft, state, cancellationToken);
    }

    private async Task<string> PublishEmergencyEventAsync(
        Guid meetingId,
        Guid mutationId,
        CalendarEventDraft draft,
        OutageCalendarExchangeState? state,
        CancellationToken cancellationToken)
    {
        var existing = await provider.GetEventAsync(calendarId, draft.EventId, cancellationToken);
        var desiredFingerprint = CalendarProjectionSync.Fingerprint(draft);
        var desiredMarker = Marker(meetingId, mutationId);

        if (existing is null)
        {
            if (state is not null)
            {
                await SaveConflictAsync(state, "Emergency Calendar event disappeared while its local mutation is still unconfirmed.", cancellationToken);
                return "conflict";
            }

            var created = await provider.CreateEventAsync(calendarId, draft, cancellationToken);
            if (created.EventId != draft.EventId || created.Marker != desiredMarker)
                throw new InvalidOperationException("Calendar provider returned an unexpected emergency event identity.");
            await SaveStateAsync(meetingId, mutationId, created, desiredFingerprint, "pending", null, cancellationToken);
            return "created";
        }

        // A create/update may have reached Google just before the process stopped. Adopt
        // that exact marker+payload pair after restart instead of duplicating or overwriting.
        if (existing.Marker == desiredMarker && CalendarProjectionSync.Fingerprint(existing) == desiredFingerprint)
        {
            await SaveStateAsync(meetingId, mutationId, existing, desiredFingerprint, "pending", null, cancellationToken);
            return "unchanged";
        }

        if (state is null || state.Status == "conflict" ||
            existing.Marker != Marker(meetingId, state.MutationId) ||
            CalendarProjectionSync.Fingerprint(existing) != state.Fingerprint)
        {
            var conflictState = state ?? new OutageCalendarExchangeState(
                meetingId, calendarId, draft.EventId, mutationId, desiredFingerprint,
                existing.ETag, "conflict", "Emergency event ID is occupied by an event not matching the last DayBell state.", DateTimeOffset.UtcNow);
            await SaveConflictAsync(conflictState,
                "Emergency Calendar event was changed outside DayBell or its identity does not match; it was not overwritten.", cancellationToken);
            return "conflict";
        }

        CalendarEventSnapshot updated;
        try
        {
            updated = await provider.UpdateEventAsync(calendarId, existing, draft, cancellationToken);
        }
        catch (CalendarProviderConcurrencyException exception)
        {
            await SaveConflictAsync(state, exception.Message, cancellationToken);
            return "conflict";
        }
        if (updated.EventId != draft.EventId || updated.Marker != desiredMarker)
            throw new InvalidOperationException("Calendar provider returned an unexpected emergency event identity.");
        await SaveStateAsync(meetingId, mutationId, updated, desiredFingerprint, "pending", null, cancellationToken);
        return "updated";
    }

    private async Task<string> DeleteEmergencyEventAsync(
        OutageCalendarExchangeState state,
        CancellationToken cancellationToken)
    {
        if (state.Status == "conflict") return "conflict";
        var existing = await provider.GetEventAsync(calendarId, state.EventId, cancellationToken);
        if (existing is null)
        {
            await store.DeleteOutageCalendarExchangeStateAsync(state.MeetingId, calendarId, cancellationToken);
            return "unchanged";
        }

        if (existing.Marker != Marker(state.MeetingId, state.MutationId) ||
            CalendarProjectionSync.Fingerprint(existing) != state.Fingerprint)
        {
            await SaveConflictAsync(state,
                "Emergency Calendar event was changed outside DayBell; automatic deletion was skipped.", cancellationToken);
            return "conflict";
        }

        try
        {
            await provider.DeleteEventAsync(calendarId, existing, cancellationToken);
        }
        catch (CalendarProviderConcurrencyException exception)
        {
            await SaveConflictAsync(state, exception.Message, cancellationToken);
            return "conflict";
        }
        await store.DeleteOutageCalendarExchangeStateAsync(state.MeetingId, calendarId, cancellationToken);
        return "deleted";
    }

    private CalendarEventDraft CreateDraft(Meeting meeting, Guid mutationId)
    {
        var marker = Marker(meeting.Id, mutationId);
        return new CalendarEventDraft(
            StableEventId(meeting.Id),
            marker,
            $"⏳ [DayBell — не подтверждено] {meeting.Title}",
            string.IsNullOrWhiteSpace(meeting.Description)
                ? "Изменение сохранено локально. PersonalHub пока недоступен; событие не подтверждено сервером."
                : meeting.Description + Environment.NewLine + Environment.NewLine +
                  "⏳ DayBell: изменение сохранено локально и ещё не подтверждено PersonalHub.",
            meeting.MeetingAt,
            meeting.MeetingAt + EventDuration);
    }

    private async Task SaveStateAsync(
        Guid meetingId, Guid mutationId, CalendarEventSnapshot calendarEvent,
        string fingerprint, string status, string? detail, CancellationToken cancellationToken)
    {
        await store.SaveOutageCalendarExchangeStateAsync(new OutageCalendarExchangeState(
            meetingId, calendarId, calendarEvent.EventId, mutationId, fingerprint,
            calendarEvent.ETag, status, detail, DateTimeOffset.UtcNow), cancellationToken);
    }

    private Task SaveConflictAsync(
        OutageCalendarExchangeState state, string detail, CancellationToken cancellationToken) =>
        store.SaveOutageCalendarExchangeStateAsync(state with
        {
            Status = "conflict",
            ConflictDetail = detail,
            UpdatedAt = DateTimeOffset.UtcNow
        }, cancellationToken);
}
