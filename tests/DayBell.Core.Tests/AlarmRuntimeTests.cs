using System.Xml.Linq;
using DayBell.Core.Meetings;
using DayBell.Windows.Runtime;

namespace DayBell.Core.Tests;

public sealed class AlarmRuntimeTests
{
    private readonly AlarmRuntime _runtime = new(new WindowsAlarmScheduler());

    [Fact]
    public void IsDue_AcceptsAlarmWithinLateDeliveryWindow()
    {
        var now = DateTimeOffset.Parse("2026-11-28T12:00:00+00:00");
        var meeting = CreateMeeting(now.AddMinutes(-10));

        Assert.True(_runtime.IsDue(meeting, now));
    }

    [Fact]
    public void IsDue_RejectsAlarmOlderThanLateDeliveryWindow()
    {
        var now = DateTimeOffset.Parse("2026-11-28T12:00:00+00:00");
        var meeting = CreateMeeting(now.Subtract(AlarmRuntime.MaximumLateness).AddSeconds(-1));

        Assert.False(_runtime.IsDue(meeting, now));
    }

    [Fact]
    public void IsDue_AllowsSmallSchedulerDeliveryDrift()
    {
        var now = DateTimeOffset.Parse("2026-11-28T12:00:00+00:00");
        var meeting = CreateMeeting(now.AddSeconds(20));

        Assert.True(_runtime.IsDue(meeting, now));
    }

    [Fact]
    public void IsDue_UsesSnoozeTimeAndRejectsInactiveMeetings()
    {
        var now = DateTimeOffset.Parse("2026-11-28T12:00:00+00:00");
        var snoozed = CreateMeeting(now.AddHours(-1)) with { SnoozeUntil = now.AddMinutes(-2) };
        var cancelled = CreateMeeting(now.AddMinutes(-1)) with { Cancelled = true };
        var completed = CreateMeeting(now.AddMinutes(-1)) with { Completed = true };

        Assert.True(_runtime.IsDue(snoozed, now));
        Assert.False(_runtime.IsDue(cancelled, now));
        Assert.False(_runtime.IsDue(completed, now));
    }

    [Fact]
    public void BuildTaskXml_EnablesWakeAndMissedRunForInteractiveUser()
    {
        var meetingId = Guid.NewGuid();
        var triggerAt = DateTimeOffset.Parse("2026-11-28T12:30:00+00:00");
        var xml = WindowsAlarmScheduler.BuildTaskXml(
            @"C:\Program Files\DayBell & Tools\DayBell.exe",
            "S-1-5-21-123-456-789-1001",
            meetingId,
            triggerAt);
        var document = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Equal("true", document.Root!.Element(ns + "Settings")!.Element(ns + "WakeToRun")!.Value);
        Assert.Equal("true", document.Root.Element(ns + "Settings")!.Element(ns + "StartWhenAvailable")!.Value);
        Assert.Equal("false", document.Root.Element(ns + "Settings")!.Element(ns + "DisallowStartIfOnBatteries")!.Value);
        Assert.Equal("InteractiveToken", document.Root.Element(ns + "Principals")!.Element(ns + "Principal")!.Element(ns + "LogonType")!.Value);
        Assert.Equal(@"C:\Program Files\DayBell & Tools\DayBell.exe", document.Root.Element(ns + "Actions")!.Element(ns + "Exec")!.Element(ns + "Command")!.Value);
        Assert.Equal($"--fire {meetingId:D}", document.Root.Element(ns + "Actions")!.Element(ns + "Exec")!.Element(ns + "Arguments")!.Value);
    }

    private static Meeting CreateMeeting(DateTimeOffset triggerAt) => new()
    {
        Id = Guid.NewGuid(),
        MeetingAt = triggerAt,
        LeadMinutes = 0,
        Title = "Test alarm"
    };
}
