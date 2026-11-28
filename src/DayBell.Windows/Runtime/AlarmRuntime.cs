using DayBell.Core.Meetings;

namespace DayBell.Windows.Runtime;

/// <summary>Coordinates the durable local schedule with Windows Task Scheduler.</summary>
public sealed class AlarmRuntime(WindowsAlarmScheduler scheduler)
{
    public Task ReconcileAsync(IEnumerable<Meeting> meetings, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.Now;
        var next = meetings
            .Where(x => !x.Cancelled && !x.Completed)
            .Select(x => (Meeting: x, At: x.SnoozeUntil ?? x.TriggerAt))
            .Where(x => x.At > now)
            .OrderBy(x => x.At)
            .Select(x => x.Meeting)
            .FirstOrDefault();
        return scheduler.ScheduleNextAsync(next, cancellationToken);
    }

    public bool IsDue(Meeting meeting, DateTimeOffset now) =>
        !meeting.Cancelled && !meeting.Completed &&
        (meeting.SnoozeUntil ?? meeting.TriggerAt) <= now.AddSeconds(30);
}
