namespace DayBell.Windows.Sync;

/// <summary>
/// Provider boundary for Calendar projection. Implementations must use the provider's
/// conditional-write token (ETag) for updates and deletes.
/// </summary>
public interface ICalendarEventProvider
{
    Task<CalendarEventSnapshot?> GetEventAsync(string calendarId, string eventId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CalendarEventSnapshot>> ListEventsAsync(string calendarId, DateTimeOffset timeMin, DateTimeOffset timeMax, CancellationToken cancellationToken = default);
    Task<CalendarEventSnapshot> CreateEventAsync(string calendarId, CalendarEventDraft draft, CancellationToken cancellationToken = default);
    Task<CalendarEventSnapshot> UpdateEventAsync(string calendarId, CalendarEventSnapshot existing, CalendarEventDraft draft, CancellationToken cancellationToken = default);
    Task DeleteEventAsync(string calendarId, CalendarEventSnapshot existing, CancellationToken cancellationToken = default);
}

public sealed record CalendarEventDraft(
    string EventId,
    string Marker,
    string Title,
    string Description,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt);

public sealed record CalendarEventSnapshot(
    string EventId,
    string Marker,
    string Title,
    string Description,
    DateTimeOffset StartsAt,
    DateTimeOffset EndsAt,
    string? ETag);
