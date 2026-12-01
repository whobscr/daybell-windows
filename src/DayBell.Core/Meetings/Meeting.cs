namespace DayBell.Core.Meetings;

public sealed record Meeting
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public DateTimeOffset MeetingAt { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Source { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public int LeadMinutes { get; init; } = 5;
    public bool Cancelled { get; init; }
    public bool Completed { get; init; }
    public DateTimeOffset? SnoozeUntil { get; init; }
    public int SnoozeCount { get; init; }
    public Guid? RecurrenceSeriesId { get; init; }
    public DateOnly? OccurrenceDate { get; init; }
    public bool IsRecurrenceException { get; init; }
    public Guid? MeetingTypeId { get; init; }
    public bool RetainMedia { get; init; }

    public DateTimeOffset TriggerAt => MeetingAt.AddMinutes(-LeadMinutes);

    public Meeting Validate()
    {
        if (Id == Guid.Empty) throw new ArgumentException("Meeting ID cannot be empty.");
        if (string.IsNullOrWhiteSpace(Title)) throw new ArgumentException("Meeting title is required.");
        if (LeadMinutes is < 0 or > 1440) throw new ArgumentOutOfRangeException(nameof(LeadMinutes));
        if (SnoozeCount < 0) throw new ArgumentOutOfRangeException(nameof(SnoozeCount));
        if ((RecurrenceSeriesId is null) != (OccurrenceDate is null))
            throw new ArgumentException("A recurring occurrence must have both series ID and occurrence date.");
        if (IsRecurrenceException && RecurrenceSeriesId is null)
            throw new ArgumentException("A recurrence exception must belong to a series.");
        return this;
    }
}
