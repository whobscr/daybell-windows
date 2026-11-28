using DayBell.Core.Meetings;
using DayBell.Core.Recurrence;

namespace DayBell.Core.Persistence;

/// <summary>Canonical server state with its concurrency metadata.</summary>
public sealed record ServerMeetingSnapshot(Meeting Meeting, int Revision, DateTimeOffset? DeletedAt);
public sealed record ServerSeriesSnapshot(WeeklyRecurrence Series, int Revision, DateTimeOffset? DeletedAt);
public sealed record DayBellServerSnapshot(
    IReadOnlyList<ServerMeetingSnapshot> Meetings,
    IReadOnlyList<ServerSeriesSnapshot> RecurrenceSeries);
