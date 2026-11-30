namespace DayBell.Core.Recurrence;

/// <summary>
/// Weekly wall-clock recurrence. The configured time zone is captured by the series,
/// so travelling does not move its local wall-clock time.
/// </summary>
public sealed record WeeklyRecurrence
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Title { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public int LeadMinutes { get; init; } = 5;
    public int DaysOfWeekMask { get; init; }
    public int LocalTimeMinutes { get; init; }
    public string TimeZoneId { get; init; } = TimeZoneInfo.Utc.Id;
    public DateOnly StartDate { get; init; }
    public DateOnly? EndDate { get; init; }
    public bool IsActive { get; init; } = true;
    public IReadOnlyDictionary<DayOfWeek, int> WeekdayTimes { get; init; } = new Dictionary<DayOfWeek, int>();
    public Guid? MeetingTypeId { get; init; }

    public WeeklyRecurrence Validate()
    {
        if (Id == Guid.Empty) throw new ArgumentException("Series ID cannot be empty.");
        if (string.IsNullOrWhiteSpace(Title)) throw new ArgumentException("Series title is required.");
        if (LeadMinutes is < 0 or > 1440) throw new ArgumentOutOfRangeException(nameof(LeadMinutes));
        if (DaysOfWeekMask is < 1 or > 127) throw new ArgumentOutOfRangeException(nameof(DaysOfWeekMask));
        if (LocalTimeMinutes is < 0 or > 1439) throw new ArgumentOutOfRangeException(nameof(LocalTimeMinutes));
        var selectedDays = Enum.GetValues<DayOfWeek>()
            .Where(day => (DaysOfWeekMask & (1 << (((int)day + 6) % 7))) != 0)
            .ToHashSet();
        if (WeekdayTimes.Count > 0 &&
            (!WeekdayTimes.Keys.ToHashSet().SetEquals(selectedDays) || WeekdayTimes.Values.Any(value => value is < 0 or > 1439)))
            throw new ArgumentException("Weekday times must define exactly one valid time for every selected weekday.");
        if (EndDate is not null && EndDate < StartDate)
            throw new ArgumentException("End date cannot be before start date.");
        _ = TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);
        return this;
    }

    public bool Includes(DateOnly date)
    {
        if (!IsActive || date < StartDate || (EndDate is not null && date > EndDate))
            return false;

        var dayBit = 1 << ((int)date.DayOfWeek + 6) % 7;
        return (DaysOfWeekMask & dayBit) != 0;
    }

    public DateTimeOffset? OccurrenceAt(DateOnly date)
    {
        if (!Includes(date)) return null;

        var minutes = WeekdayTimes.TryGetValue(date.DayOfWeek, out var weekdayMinutes)
            ? weekdayMinutes
            : LocalTimeMinutes;
        var local = date.ToDateTime(TimeOnly.MinValue).AddMinutes(minutes);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);

        // Match java.time's ZonedDateTime.of behavior: move forward through a DST gap;
        // for an overlap choose the earlier instant (the larger UTC offset).
        if (zone.IsInvalidTime(local))
        {
            var limit = local.AddHours(3);
            do { local = local.AddMinutes(1); }
            while (local < limit && zone.IsInvalidTime(local));
        }

        TimeSpan offset;
        if (zone.IsAmbiguousTime(local))
            offset = zone.GetAmbiguousTimeOffsets(local).Max();
        else
            offset = zone.GetUtcOffset(local);

        return new DateTimeOffset(local, offset);
    }

    public IReadOnlyList<(DateOnly Date, DateTimeOffset At)> Occurrences(
        DateOnly fromInclusive,
        DateOnly untilExclusive)
    {
        if (!IsActive || untilExclusive <= fromInclusive) return [];
        var start = fromInclusive < StartDate ? StartDate : fromInclusive;
        var end = EndDate is null || EndDate.Value.AddDays(1) > untilExclusive
            ? untilExclusive
            : EndDate.Value.AddDays(1);

        var results = new List<(DateOnly, DateTimeOffset)>();
        for (var date = start; date < end; date = date.AddDays(1))
        {
            var occurrence = OccurrenceAt(date);
            if (occurrence is not null) results.Add((date, occurrence.Value));
        }
        return results;
    }

    public static int DaysMask(IEnumerable<DayOfWeek> days) =>
        days.Aggregate(0, (mask, day) => mask | (1 << (((int)day + 6) % 7)));
}
