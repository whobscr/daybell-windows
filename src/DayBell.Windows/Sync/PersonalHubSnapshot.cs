using System.Text.Json.Serialization;

namespace DayBell.Windows.Sync;

public sealed record PersonalHubSnapshot(
    IReadOnlyList<PersonalHubMeetingDto> Meetings,
    IReadOnlyList<PersonalHubSeriesDto> RecurrenceSeries);

public sealed record PersonalHubMeetingDto(
    Guid Id,
    [property: JsonPropertyName("starts_at")] DateTimeOffset StartsAt,
    string Title,
    string Source,
    string Description,
    [property: JsonPropertyName("lead_minutes")] int LeadMinutes,
    bool Cancelled,
    bool Completed,
    [property: JsonPropertyName("snooze_until")] DateTimeOffset? SnoozeUntil,
    [property: JsonPropertyName("snooze_count")] int SnoozeCount,
    [property: JsonPropertyName("recurrence_series_id")] Guid? RecurrenceSeriesId,
    [property: JsonPropertyName("occurrence_date")] DateOnly? OccurrenceDate,
    [property: JsonPropertyName("recurrence_exception")] bool RecurrenceException,
    int Revision,
    [property: JsonPropertyName("deleted_at")] DateTimeOffset? DeletedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset? UpdatedAt);

public sealed record PersonalHubSeriesDto(
    Guid Id,
    string Title,
    string Source,
    string Description,
    [property: JsonPropertyName("lead_minutes")] int LeadMinutes,
    [property: JsonPropertyName("days_of_week_mask")] int DaysOfWeekMask,
    [property: JsonPropertyName("local_time_minutes")] int LocalTimeMinutes,
    [property: JsonPropertyName("time_zone_id")] string TimeZoneId,
    [property: JsonPropertyName("start_date")] DateOnly StartDate,
    [property: JsonPropertyName("end_date")] DateOnly? EndDate,
    bool Active,
    int Revision,
    [property: JsonPropertyName("deleted_at")] DateTimeOffset? DeletedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset? UpdatedAt);
