namespace DayBell.Core.Persistence;

public sealed record CalendarProjectionState(
    Guid MeetingId,
    string CalendarId,
    string EventId,
    string Fingerprint,
    int ServerRevision,
    string? ETag,
    string Status,
    string? ConflictDetail,
    DateTimeOffset UpdatedAt);
