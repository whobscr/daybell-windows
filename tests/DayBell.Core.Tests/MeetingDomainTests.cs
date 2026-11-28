using DayBell.Core.Meetings;
using DayBell.Core.Recurrence;

namespace DayBell.Core.Tests;

public sealed class MeetingDomainTests
{
    [Fact]
    public void Trigger_time_uses_per_meeting_lead_time()
    {
        var meetingAt = new DateTimeOffset(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(meetingAt.AddMinutes(-15), MeetingAlarmTime.TriggerAt(meetingAt, 15));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1441)]
    public void Trigger_time_rejects_invalid_lead_time(int lead) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => MeetingAlarmTime.TriggerAt(DateTimeOffset.UtcNow, lead));

    [Fact]
    public void Meeting_requires_title_and_consistent_occurrence_identity()
    {
        Assert.Throws<ArgumentException>(() => new Meeting { Title = " " }.Validate());
        Assert.Throws<ArgumentException>(() => new Meeting { Title = "A", RecurrenceSeriesId = Guid.NewGuid() }.Validate());
    }

    [Fact]
    public void Weekly_recurrence_uses_iso_weekday_mask_and_inclusive_end_date()
    {
        var series = Series(WeeklyRecurrence.DaysMask([DayOfWeek.Monday, DayOfWeek.Friday]));
        Assert.True(series.Includes(new DateOnly(2026, 11, 30)));
        Assert.True(series.Includes(new DateOnly(2026, 12, 4)));
        Assert.False(series.Includes(new DateOnly(2026, 12, 5)));
    }

    [Fact]
    public void Occurrence_ids_are_stable_and_date_specific()
    {
        var id = Guid.NewGuid();
        Assert.Equal(
            RecurrenceMaterializer.CreateOccurrenceId(id, new DateOnly(2026, 11, 30)),
            RecurrenceMaterializer.CreateOccurrenceId(id, new DateOnly(2026, 11, 30)));
        Assert.NotEqual(
            RecurrenceMaterializer.CreateOccurrenceId(id, new DateOnly(2026, 11, 30)),
            RecurrenceMaterializer.CreateOccurrenceId(id, new DateOnly(2026, 12, 1)));
    }

    [Fact]
    public void Materializer_does_not_replace_existing_user_occurrence()
    {
        var series = Series(1 << 0);
        var date = new DateOnly(2026, 11, 30);
        var existing = new Dictionary<DateOnly, Meeting> { [date] = new() { Title = "Custom", OccurrenceDate = date, RecurrenceSeriesId = series.Id } };
        var result = RecurrenceMaterializer.CreateOccurrences(series, date, date.AddDays(1), existing);
        Assert.Empty(result);
    }

    [Fact]
    public void Series_wall_clock_time_is_resolved_in_captured_zone()
    {
        var series = Series(1 << 0) with { TimeZoneId = "Europe/Berlin", LocalTimeMinutes = 9 * 60 };
        var occurrence = series.OccurrenceAt(new DateOnly(2026, 11, 30));
        Assert.NotNull(occurrence);
        Assert.Equal(9, occurrence.Value.Hour);
        Assert.Equal(TimeSpan.FromHours(1), occurrence.Value.Offset);
    }

    private static WeeklyRecurrence Series(int mask) => new()
    {
        Id = Guid.NewGuid(),
        Title = "Work",
        DaysOfWeekMask = mask,
        LocalTimeMinutes = 8 * 60,
        TimeZoneId = "UTC",
        StartDate = new DateOnly(2026, 1, 1)
    };
}
