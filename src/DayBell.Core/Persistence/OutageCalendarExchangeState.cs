namespace DayBell.Core.Persistence;

public sealed record OutageCalendarExchangeState(
    Guid MeetingId,
    string CalendarId,
    string EventId,
    Guid MutationId,
    string Fingerprint,
    string? ETag,
    string Status,
    string? ConflictDetail,
    DateTimeOffset UpdatedAt);
