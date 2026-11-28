using System.Text.Json;
using DayBell.Windows.Sync;

namespace DayBell.Core.Tests;

public sealed class PersonalHubRealtimeStateTests
{
    [Fact]
    public void Snapshot_frame_maps_daybell_meetings_and_series()
    {
        using var document = JsonDocument.Parse("""
            {
              "daybell": {
                "meetings": [{
                  "id": "11111111-1111-1111-1111-111111111111",
                  "starts_at": "2026-11-30T10:00:00Z",
                  "title": "Server meeting",
                  "source": "Work",
                  "description": "",
                  "lead_minutes": 10,
                  "cancelled": false,
                  "completed": false,
                  "snooze_until": null,
                  "snooze_count": 0,
                  "recurrence_series_id": null,
                  "occurrence_date": null,
                  "recurrence_exception": false,
                  "revision": 7,
                  "deleted_at": null,
                  "updated_at": "2026-11-28T10:00:00Z"
                }],
                "recurrence_series": []
              }
            }
            """);

        var snapshot = PersonalHubRealtimeState.FromSnapshot(document.RootElement);
        var meeting = Assert.Single(snapshot.Meetings);
        Assert.Equal(7, meeting.Revision);
        Assert.Equal("Server meeting", meeting.Meeting.Title);
    }

    [Fact]
    public void Deleted_meeting_event_preserves_tombstone_metadata()
    {
        using var document = JsonDocument.Parse("""
            {
              "id": "22222222-2222-2222-2222-222222222222",
              "starts_at": "2026-11-30T10:00:00Z",
              "title": "Deleted meeting",
              "source": "Work",
              "description": "",
              "lead_minutes": 0,
              "cancelled": false,
              "completed": false,
              "snooze_until": null,
              "snooze_count": 0,
              "recurrence_series_id": null,
              "occurrence_date": null,
              "recurrence_exception": false,
              "revision": 8,
              "deleted_at": "2026-11-28T11:00:00Z",
              "updated_at": "2026-11-28T11:00:00Z"
            }
            """);

        var snapshot = PersonalHubRealtimeState.FromEvent("daybell.meeting.deleted", document.RootElement);
        var meeting = Assert.Single(snapshot.Meetings);
        Assert.Equal(8, meeting.Revision);
        Assert.NotNull(meeting.DeletedAt);
    }

    [Fact]
    public void Unknown_event_type_produces_empty_delta_but_can_advance_cursor()
    {
        using var document = JsonDocument.Parse("""{"message":"not a DayBell event"}""");
        var snapshot = PersonalHubRealtimeState.FromEvent("other.module.updated", document.RootElement);
        Assert.Empty(snapshot.Meetings);
        Assert.Empty(snapshot.RecurrenceSeries);
    }
}
