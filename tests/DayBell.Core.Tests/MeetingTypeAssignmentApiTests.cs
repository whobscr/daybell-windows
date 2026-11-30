using System.Net;
using System.Text;
using System.Text.Json;
using DayBell.Core.Meetings;
using DayBell.Core.Recurrence;
using DayBell.Windows.Sync;

namespace DayBell.Core.Tests;

public sealed class MeetingTypeAssignmentApiTests
{
    [Fact]
    public async Task Create_meeting_and_series_send_meeting_type_id()
    {
        var handler = new CaptureHandler();
        using var client = new PersonalHubClient(
            new PersonalHubCredentials("https://hub.example.com", "test-token"), handler);
        var typeId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        var meeting = new Meeting
        {
            Id = Guid.NewGuid(), MeetingAt = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero),
            Title = "Planning", MeetingTypeId = typeId
        };
        var series = new WeeklyRecurrence
        {
            Id = Guid.NewGuid(), Title = "Stand-up",
            DaysOfWeekMask = WeeklyRecurrence.DaysMask([DayOfWeek.Monday, DayOfWeek.Wednesday]),
            LocalTimeMinutes = 540, TimeZoneId = "Europe/Stockholm",
            StartDate = new DateOnly(2026, 12, 1), MeetingTypeId = typeId
        };

        await client.CreateMeetingAsync(meeting, Guid.NewGuid());
        await client.CreateSeriesAsync(series, Guid.NewGuid());

        using var meetingBody = JsonDocument.Parse(handler.Bodies[0]);
        using var seriesBody = JsonDocument.Parse(handler.Bodies[1]);
        Assert.Equal(typeId, meetingBody.RootElement.GetProperty("meeting_type_id").GetGuid());
        Assert.Equal(typeId, seriesBody.RootElement.GetProperty("meeting_type_id").GetGuid());
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            var json = request.RequestUri!.AbsolutePath.EndsWith("/meetings", StringComparison.Ordinal)
                ? """{"id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","starts_at":"2026-12-02T09:00:00+00:00","title":"Planning","source":"","description":"","lead_minutes":5,"cancelled":false,"completed":false,"snooze_until":null,"snooze_count":0,"recurrence_series_id":null,"occurrence_date":null,"recurrence_exception":false,"meeting_type_id":"cccccccc-cccc-cccc-cccc-cccccccccccc","revision":1,"deleted_at":null,"updated_at":"2026-12-01T10:00:00+00:00"}"""
                : """{"id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb","title":"Stand-up","source":"","description":"","lead_minutes":5,"days_of_week_mask":10,"local_time_minutes":540,"time_zone_id":"Europe/Stockholm","start_date":"2026-12-01","end_date":null,"active":true,"meeting_type_id":"cccccccc-cccc-cccc-cccc-cccccccccccc","revision":1,"deleted_at":null,"updated_at":"2026-12-01T10:00:00+00:00","weekday_times":{"1":540,"3":540}}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
