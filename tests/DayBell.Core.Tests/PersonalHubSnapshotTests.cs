using System.Net;
using System.Text;
using DayBell.Windows.Sync;

namespace DayBell.Core.Tests;

public sealed class PersonalHubSnapshotTests
{
    [Fact]
    public async Task Snapshot_reads_meetings_and_series_with_server_revisions()
    {
        var handler = new SnapshotHandler();
        using var client = new PersonalHubClient(
            new PersonalHubCredentials("https://hub.example.com", "test-token"), handler);

        var snapshot = await client.GetSnapshotAsync();

        var meeting = Assert.Single(snapshot.Meetings);
        Assert.Equal(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), meeting.Id);
        Assert.Equal(7, meeting.Revision);
        Assert.Equal("Stand-up", meeting.Title);
        Assert.Equal(new DateOnly(2026, 11, 30), meeting.OccurrenceDate);
        var typeId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        Assert.Equal(typeId, meeting.MeetingTypeId);
        var series = Assert.Single(snapshot.RecurrenceSeries);
        Assert.Equal(Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"), series.Id);
        Assert.Equal(3, series.Revision);
        Assert.Equal("Europe/Stockholm", series.TimeZoneId);
        Assert.Equal(127, series.DaysOfWeekMask);
        Assert.Equal(typeId, series.MeetingTypeId);
        var domain = snapshot.ToDomainSnapshot();
        Assert.Equal(typeId, Assert.Single(domain.Meetings).Meeting.MeetingTypeId);
        Assert.Equal(typeId, Assert.Single(domain.RecurrenceSeries).Series.MeetingTypeId);
        Assert.Equal(new[]
        {
            "https://hub.example.com/v1/daybell/meetings?include_deleted=true",
            "https://hub.example.com/v1/daybell/series"
        }, handler.Requests);
    }

    [Fact]
    public async Task Snapshot_preserves_tombstones_in_meeting_response()
    {
        var handler = new SnapshotHandler(meetingDeletedAt: "2026-11-28T10:00:00+00:00");
        using var client = new PersonalHubClient(
            new PersonalHubCredentials("https://hub.example.com", "test-token"), handler);

        var meeting = Assert.Single((await client.GetSnapshotAsync()).Meetings);
        Assert.NotNull(meeting.DeletedAt);
    }

    private sealed class SnapshotHandler(string? meetingDeletedAt = null) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            var json = request.RequestUri.AbsolutePath.EndsWith("/meetings", StringComparison.Ordinal)
                ? $$"""[{"id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","starts_at":"2026-11-30T09:00:00+00:00","title":"Stand-up","source":"Work","description":"","lead_minutes":5,"cancelled":false,"completed":false,"snooze_until":null,"snooze_count":0,"recurrence_series_id":null,"occurrence_date":"2026-11-30","recurrence_exception":false,"meeting_type_id":"cccccccc-cccc-cccc-cccc-cccccccccccc","revision":7,"deleted_at":{{(meetingDeletedAt is null ? "null" : $"\"{meetingDeletedAt}\"")}},"updated_at":"2026-11-28T09:00:00+00:00"}]"""
                : """[{"id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb","title":"Daily","source":"","description":"","lead_minutes":5,"days_of_week_mask":127,"local_time_minutes":540,"time_zone_id":"Europe/Stockholm","start_date":"2026-11-01","end_date":null,"active":true,"meeting_type_id":"cccccccc-cccc-cccc-cccc-cccccccccccc","revision":3,"deleted_at":null,"updated_at":"2026-11-28T09:00:00+00:00"}]""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
