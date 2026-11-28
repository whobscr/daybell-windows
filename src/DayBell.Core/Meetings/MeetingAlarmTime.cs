namespace DayBell.Core.Meetings;

public static class MeetingAlarmTime
{
    public static DateTimeOffset TriggerAt(DateTimeOffset meetingAt, int leadMinutes)
    {
        if (leadMinutes is < 0 or > 1440)
            throw new ArgumentOutOfRangeException(nameof(leadMinutes));
        return meetingAt.AddMinutes(-leadMinutes);
    }
}
