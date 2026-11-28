using System.Security.Cryptography;
using System.Text;
using DayBell.Core.Persistence;

namespace DayBell.Windows.Sync;

public sealed record CalendarProjectionResult(int Created, int Updated, int Deleted, int Unchanged, int Conflicts);

/// <summary>
/// Projects only server-confirmed meeting aggregates. Provider edits are treated as
/// candidates: if they differ from the last DayBell projection, this class never
/// overwrites or deletes them automatically.
/// </summary>
public sealed class CalendarProjectionSync(
    IDayBellStore store,
    ICalendarEventProvider provider,
    string calendarId)
{
    private static readonly TimeSpan DefaultDuration = TimeSpan.FromMinutes(30);

    public async Task<CalendarProjectionResult> SyncAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(calendarId))
            throw new ArgumentException("A target calendar ID is required.", nameof(calendarId));

        var records = await store.GetCalendarProjectionRecordsAsync(cancellationToken);
        var states = (await store.GetCalendarProjectionStatesAsync(calendarId, cancellationToken))
            .ToDictionary(x => x.MeetingId);

        var created = 0;
        var updated = 0;
        var deleted = 0;
        var unchanged = 0;
        var conflicts = 0;

        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            states.TryGetValue(record.MeetingId, out var state);
            if (state?.Status == "conflict")
            {
                conflicts++;
                continue;
            }

            // A stale snapshot must never roll a Calendar mapping back to an older
            // server revision. Wait for the next authoritative snapshot instead.
            if (state is not null && record.ServerRevision < state.ServerRevision)
            {
                unchanged++;
                continue;
            }

            var eventId = state?.EventId ?? StableEventId(record.MeetingId);
            var existing = await provider.GetEventAsync(calendarId, eventId, cancellationToken);
            var meeting = record.DeletedAt is null && record.Meeting is { Cancelled: false }
                ? record.Meeting
                : null;

            if (meeting is null)
            {
                if (state is null) continue;
                if (existing is null)
                {
                    // A missing event may be an intentional Calendar-side deletion.
                    await SaveConflictAsync(record, state, "The mapped Calendar event is missing; preserving this as an external-change candidate.", cancellationToken);
                    conflicts++;
                    continue;
                }
                if (!HasOurMarker(existing, record.MeetingId) ||
                    Fingerprint(existing) != state.Fingerprint)
                {
                    await SaveConflictAsync(record, state, "The Calendar event changed outside DayBell; it was not deleted.", cancellationToken, existing);
                    conflicts++;
                    continue;
                }

                try
                {
                    await provider.DeleteEventAsync(calendarId, existing, cancellationToken);
                    await store.DeleteCalendarProjectionStateAsync(record.MeetingId, calendarId, cancellationToken);
                    deleted++;
                }
                catch (CalendarProviderConcurrencyException exception)
                {
                    await SaveConflictAsync(record, state, exception.Message, cancellationToken, existing);
                    conflicts++;
                }
                continue;
            }

            var draft = ToDraft(meeting);
            var desiredFingerprint = Fingerprint(draft);
            if (existing is null)
            {
                if (state is not null)
                {
                    await SaveConflictAsync(record, state, "The mapped Calendar event disappeared; it was not recreated automatically.", cancellationToken);
                    conflicts++;
                    continue;
                }

                var createdEvent = await provider.CreateEventAsync(calendarId, draft, cancellationToken);
                EnsureProviderIdentity(createdEvent, record.MeetingId, eventId);
                await SaveSyncedStateAsync(record, createdEvent, desiredFingerprint, cancellationToken);
                created++;
                continue;
            }

            if (!HasOurMarker(existing, record.MeetingId))
            {
                await SaveConflictAsync(record, state, "The stable Calendar event ID is occupied by an event not owned by DayBell.", cancellationToken, existing);
                conflicts++;
                continue;
            }

            var currentFingerprint = Fingerprint(existing);
            if (currentFingerprint == desiredFingerprint)
            {
                await SaveSyncedStateAsync(record, existing, desiredFingerprint, cancellationToken);
                unchanged++;
                continue;
            }

            if (state is null || currentFingerprint != state.Fingerprint)
            {
                await SaveConflictAsync(record, state, "The Calendar event has changes not present in the last confirmed DayBell projection.", cancellationToken, existing);
                conflicts++;
                continue;
            }

            try
            {
                var updatedEvent = await provider.UpdateEventAsync(calendarId, existing, draft, cancellationToken);
                EnsureProviderIdentity(updatedEvent, record.MeetingId, eventId);
                await SaveSyncedStateAsync(record, updatedEvent, desiredFingerprint, cancellationToken);
                updated++;
            }
            catch (CalendarProviderConcurrencyException exception)
            {
                await SaveConflictAsync(record, state, exception.Message, cancellationToken, existing);
                conflicts++;
            }
        }

        return new CalendarProjectionResult(created, updated, deleted, unchanged, conflicts);
    }

    public static string StableEventId(Guid meetingId)
    {
        // Google Calendar event IDs accept only base32hex characters (0-9, a-v).
        // Encode the stable GUID bytes instead of using Guid.ToString("N"), which
        // contains characters outside Google's event-ID alphabet.
        const string alphabet = "0123456789abcdefghijklmnopqrstuv";
        var bytes = meetingId.ToByteArray();
        var result = new StringBuilder("db");
        var buffer = 0;
        var bits = 0;
        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                result.Append(alphabet[(buffer >> bits) & 31]);
            }
        }
        if (bits > 0) result.Append(alphabet[(buffer << (5 - bits)) & 31]);
        return result.ToString();
    }

    public static string Marker(Guid meetingId) => $"daybell://meeting/{meetingId:D}";

    public static string Fingerprint(CalendarEventDraft draft)
    {
        var canonical = string.Join("\n",
            draft.Title,
            draft.Description,
            draft.StartsAt.ToUniversalTime().ToString("O"),
            draft.EndsAt.ToUniversalTime().ToString("O"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static string Fingerprint(CalendarEventSnapshot snapshot) =>
        Fingerprint(new CalendarEventDraft(snapshot.EventId, snapshot.Marker, snapshot.Title,
            snapshot.Description, snapshot.StartsAt, snapshot.EndsAt));

    private static CalendarEventDraft ToDraft(DayBell.Core.Meetings.Meeting meeting) =>
        new(StableEventId(meeting.Id), Marker(meeting.Id), meeting.Title, meeting.Description,
            meeting.MeetingAt, meeting.MeetingAt + DefaultDuration);

    private async Task SaveSyncedStateAsync(
        CalendarProjectionRecord record, CalendarEventSnapshot calendarEvent, string fingerprint,
        CancellationToken cancellationToken)
    {
        await store.SaveCalendarProjectionStateAsync(new CalendarProjectionState(
            record.MeetingId, calendarId, calendarEvent.EventId, fingerprint, record.ServerRevision,
            calendarEvent.ETag, "synced", null, DateTimeOffset.UtcNow), cancellationToken);
    }

    private async Task SaveConflictAsync(
        CalendarProjectionRecord record, CalendarProjectionState? state, string detail,
        CancellationToken cancellationToken, CalendarEventSnapshot? observed = null)
    {
        var fallbackFingerprint = state?.Fingerprint ?? (observed is null ? "missing" : Fingerprint(observed));
        var fallbackEventId = state?.EventId ?? observed?.EventId ?? StableEventId(record.MeetingId);
        await store.SaveCalendarProjectionStateAsync(new CalendarProjectionState(
            record.MeetingId, calendarId, fallbackEventId, fallbackFingerprint,
            record.ServerRevision, observed?.ETag ?? state?.ETag, "conflict", detail, DateTimeOffset.UtcNow), cancellationToken);
    }

    private static bool HasOurMarker(CalendarEventSnapshot calendarEvent, Guid meetingId) =>
        string.Equals(calendarEvent.Marker, Marker(meetingId), StringComparison.Ordinal);

    private static void EnsureProviderIdentity(CalendarEventSnapshot calendarEvent, Guid meetingId, string expectedEventId)
    {
        if (!string.Equals(calendarEvent.EventId, expectedEventId, StringComparison.Ordinal) ||
            !HasOurMarker(calendarEvent, meetingId))
            throw new InvalidOperationException("Calendar provider returned an event with an unexpected ID or ownership marker.");
    }
}
