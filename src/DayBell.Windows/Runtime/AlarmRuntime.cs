using DayBell.Core.Meetings;

namespace DayBell.Windows.Runtime;

/// <summary>Coordinates the durable local schedule with Windows Task Scheduler.</summary>
public sealed class AlarmRuntime(WindowsAlarmScheduler scheduler)
{
    /// <summary>
    /// A delayed wake/login may deliver an alarm late. Ring for up to 15 minutes after its
    /// trigger; older occurrences are treated as missed rather than unexpectedly ringing.
    /// </summary>
    public static TimeSpan MaximumLateness { get; } = TimeSpan.FromMinutes(15);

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

    public bool IsDue(Meeting meeting, DateTimeOffset now)
    {
        if (meeting.Cancelled || meeting.Completed) return false;
        var triggerAt = meeting.SnoozeUntil ?? meeting.TriggerAt;
        return triggerAt <= now.AddSeconds(30) && triggerAt >= now.Subtract(MaximumLateness);
    }
}
