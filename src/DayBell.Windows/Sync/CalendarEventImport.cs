using DayBell.Core.Meetings;
using DayBell.Core.Persistence;

namespace DayBell.Windows.Sync;

public sealed record CalendarEventImportResult(int Imported, int AlreadyPresent, int Ignored, int Rejected);

/// <summary>
/// Imports only timed events whose private DayBell marker and deterministic Google event ID
/// agree. Import is explicit and bounded to a rolling window to avoid scanning an entire calendar.
/// </summary>
public sealed class CalendarEventImport(
    IDayBellStore store,
    ICalendarEventProvider provider,
    string calendarId)
{
    public static readonly TimeSpan ExpectedDayBellDuration = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan PastWindow = TimeSpan.FromDays(90);
    public static readonly TimeSpan FutureWindow = TimeSpan.FromDays(365);

    public async Task<CalendarEventImportResult> ImportAsync(
        DateTimeOffset? now = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(calendarId))
            throw new ArgumentException("A target calendar ID is required.", nameof(calendarId));

        var referenceTime = (now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var events = await provider.ListEventsAsync(
            calendarId, referenceTime - PastWindow, referenceTime + FutureWindow, cancellationToken);

        var imported = 0;
        var alreadyPresent = 0;
        var ignored = 0;
        var rejected = 0;

        foreach (var calendarEvent in events)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!calendarEvent.Marker.StartsWith("daybell://meeting/", StringComparison.Ordinal))
            {
                ignored++;
                continue;
            }

            if (!TryGetMeetingId(calendarEvent, out var meetingId) ||
                string.IsNullOrWhiteSpace(calendarEvent.Title) ||
                calendarEvent.EndsAt <= calendarEvent.StartsAt ||
                calendarEvent.EndsAt - calendarEvent.StartsAt != ExpectedDayBellDuration)
            {
                rejected++;
                continue;
            }

            if (await store.GetMeetingAsync(meetingId, cancellationToken) is not null ||
                await store.GetServerRevisionAsync("meeting", meetingId, cancellationToken) is not null)
            {
                // Includes existing local items and server tombstones. Never resurrect a deleted ID.
                alreadyPresent++;
                continue;
            }

            var meeting = new Meeting
            {
                Id = meetingId,
                MeetingAt = calendarEvent.StartsAt,
                Title = calendarEvent.Title.Trim(),
                Source = "Google Calendar",
                Description = calendarEvent.Description,
                LeadMinutes = 5
            };

            await store.SaveMeetingAsync(meeting, cancellationToken);
            imported++;
        }

        return new CalendarEventImportResult(imported, alreadyPresent, ignored, rejected);
    }

    public static bool TryGetMeetingId(CalendarEventSnapshot calendarEvent, out Guid meetingId)
    {
        meetingId = Guid.Empty;
        const string prefix = "daybell://meeting/";
        if (!calendarEvent.Marker.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(calendarEvent.Marker[prefix.Length..], "D", out var parsed) ||
            parsed == Guid.Empty)
            return false;

        if (!string.Equals(calendarEvent.Marker, CalendarProjectionSync.Marker(parsed), StringComparison.Ordinal) ||
            !string.Equals(calendarEvent.EventId, CalendarProjectionSync.StableEventId(parsed), StringComparison.Ordinal))
            return false;

        meetingId = parsed;
        return true;
    }
}
