using System.Text.Json;
using DayBell.Core.Recurrence;
using DayBell.Windows.Persistence;
using DayBell.Windows.Sync;

namespace DayBell.Core.Tests;

public sealed class WeekdayRecurrenceTests
{
    [Fact]
    public void Occurrences_use_the_selected_weekdays_wall_clock_times()
    {
        var series = new WeeklyRecurrence
        {
            Id = Guid.NewGuid(),
            Title = "Training",
            DaysOfWeekMask = WeeklyRecurrence.DaysMask([
                DayOfWeek.Monday, DayOfWeek.Wednesday, DayOfWeek.Friday
            ]),
            LocalTimeMinutes = 8 * 60,
            WeekdayTimes = new Dictionary<DayOfWeek, int>
            {
                [DayOfWeek.Monday] = 8 * 60,
                [DayOfWeek.Wednesday] = 12 * 60 + 30,
                [DayOfWeek.Friday] = 18 * 60
            },
            TimeZoneId = "Europe/Berlin",
            StartDate = new DateOnly(2026, 3, 23)
        };

        var occurrences = series.Occurrences(
            new DateOnly(2026, 3, 23), new DateOnly(2026, 3, 30)
        ).ToDictionary(item => item.Date.DayOfWeek, item => item.At);

        Assert.Equal(8, occurrences[DayOfWeek.Monday].Hour);
        Assert.Equal(12, occurrences[DayOfWeek.Wednesday].Hour);
        Assert.Equal(30, occurrences[DayOfWeek.Wednesday].Minute);
        Assert.Equal(18, occurrences[DayOfWeek.Friday].Hour);
    }

    [Fact]
    public async Task Weekday_schedule_round_trips_through_the_local_sqlite_store()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-weekdays-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new SqliteDayBellStore(path);
            await store.InitializeAsync();
            var series = new WeeklyRecurrence
            {
                Id = Guid.NewGuid(),
                Title = "Weekday schedule",
                DaysOfWeekMask = WeeklyRecurrence.DaysMask([
                    DayOfWeek.Monday, DayOfWeek.Friday
                ]),
                LocalTimeMinutes = 7 * 60,
                WeekdayTimes = new Dictionary<DayOfWeek, int>
                {
                    [DayOfWeek.Monday] = 7 * 60,
                    [DayOfWeek.Friday] = 17 * 60 + 45
                },
                TimeZoneId = "UTC",
                StartDate = new DateOnly(2026, 1, 5)
            };

            await store.SaveRecurrenceAsync(series);
            var restored = await store.GetRecurrenceAsync(series.Id);

            Assert.NotNull(restored);
            Assert.Equal(series.WeekdayTimes[DayOfWeek.Monday], restored.WeekdayTimes[DayOfWeek.Monday]);
            Assert.Equal(series.WeekdayTimes[DayOfWeek.Friday], restored.WeekdayTimes[DayOfWeek.Friday]);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void PersonalHub_series_snapshot_maps_iso_weekdays_to_dotnet_weekdays()
    {
        const string json = """
            {
              "id": "d27f2f47-aed2-4e8d-81ab-3024a56a8ad1",
              "title": "Weekday schedule",
              "source": "",
              "description": "",
              "lead_minutes": 5,
              "days_of_week_mask": 17,
              "local_time_minutes": 480,
              "time_zone_id": "UTC",
              "start_date": "2026-01-05",
              "end_date": null,
              "active": true,
              "revision": 1,
              "deleted_at": null,
              "updated_at": null,
              "weekday_times": { "1": 480, "5": 1020 }
            }
            """;
        var dto = JsonSerializer.Deserialize<PersonalHubSeriesDto>(
            json, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        );

        Assert.NotNull(dto);
        var snapshot = new PersonalHubSnapshot([], [dto]).ToDomainSnapshot();
        var series = Assert.Single(snapshot.RecurrenceSeries).Series;
        Assert.Equal(480, series.WeekdayTimes[DayOfWeek.Monday]);
        Assert.Equal(1020, series.WeekdayTimes[DayOfWeek.Friday]);
    }

    [Fact]
    public void Rejects_a_schedule_that_does_not_match_the_selected_weekdays()
    {
        var series = new WeeklyRecurrence
        {
            Id = Guid.NewGuid(),
            Title = "Invalid schedule",
            DaysOfWeekMask = WeeklyRecurrence.DaysMask([DayOfWeek.Monday, DayOfWeek.Friday]),
            LocalTimeMinutes = 8 * 60,
            WeekdayTimes = new Dictionary<DayOfWeek, int>
            {
                [DayOfWeek.Monday] = 8 * 60
            },
            TimeZoneId = "UTC",
            StartDate = new DateOnly(2026, 1, 5)
        };

        Assert.Throws<ArgumentException>(() => series.Validate());
    }
}
