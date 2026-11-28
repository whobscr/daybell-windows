using System.Text.Json;
using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Core.Recurrence;

namespace DayBell.Windows.Sync;

public static class PersonalHubRealtimeState
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static DayBellServerSnapshot FromSnapshot(JsonElement state)
    {
        if (!state.TryGetProperty("daybell", out var dayBell))
            throw new InvalidOperationException("PersonalHub snapshot does not contain the DayBell module.");
        var meetings = dayBell.GetProperty("meetings").Deserialize<PersonalHubMeetingDto[]>(JsonOptions) ?? [];
        var series = dayBell.GetProperty("recurrence_series").Deserialize<PersonalHubSeriesDto[]>(JsonOptions) ?? [];
        return new PersonalHubSnapshot(meetings, series).ToDomainSnapshot();
    }

    public static DayBellServerSnapshot FromEvent(string eventType, JsonElement payload)
    {
        if (!eventType.StartsWith("daybell.", StringComparison.Ordinal))
            return new DayBellServerSnapshot([], []);

        if (eventType.StartsWith("daybell.meeting.", StringComparison.Ordinal))
        {
            var meeting = payload.Deserialize<PersonalHubMeetingDto>(JsonOptions)
                ?? throw new InvalidOperationException("PersonalHub meeting event has an empty payload.");
            return new PersonalHubSnapshot([meeting], []).ToDomainSnapshot();
        }

        if (eventType.StartsWith("daybell.series.", StringComparison.Ordinal))
        {
            var series = payload.Deserialize<PersonalHubSeriesDto>(JsonOptions)
                ?? throw new InvalidOperationException("PersonalHub series event has an empty payload.");
            return new PersonalHubSnapshot([], [series]).ToDomainSnapshot();
        }

        return new DayBellServerSnapshot([], []);
    }
}
