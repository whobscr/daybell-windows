using DayBell.Core.Meetings;

namespace DayBell.Core.Persistence;

public sealed record CalendarProjectionRecord(
    Guid MeetingId,
    Meeting? Meeting,
    int ServerRevision,
    DateTimeOffset? DeletedAt);
