using DayBell.Windows.Sync;
using Google.Apis.Calendar.v3;
using Google.Apis.Services;

namespace DayBell.Core.Tests;

public sealed class GoogleCalendarEventProviderTests
{
    [Fact]
    public async Task Rejects_import_window_with_non_positive_duration_before_api_call()
    {
        using var provider = CreateProvider();
        var start = DateTimeOffset.UtcNow;

        await Assert.ThrowsAsync<ArgumentException>(() =>
            provider.ListEventsAsync("primary", start, start));
    }

    [Fact]
    public async Task Refuses_update_when_google_event_has_no_etag()
    {
        using var provider = CreateProvider();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.UpdateEventAsync("primary", EventWithoutEtag(), Draft()));
    }

    [Fact]
    public async Task Refuses_delete_when_google_event_has_no_etag()
    {
        using var provider = CreateProvider();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.DeleteEventAsync("primary", EventWithoutEtag()));
    }

    [Fact]
    public void Rejects_null_calendar_service_at_construction()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new GoogleCalendarEventProvider((CalendarService)null!));
    }

    private static GoogleCalendarEventProvider CreateProvider() =>
        new(new CalendarService(new BaseClientService.Initializer
        {
            ApplicationName = "DayBell provider tests"
        }));

    private static CalendarEventSnapshot EventWithoutEtag() =>
        new("event-id", "daybell://meeting/00000000-0000-0000-0000-000000000001",
            "Meeting", string.Empty, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(30), null);

    private static CalendarEventDraft Draft() =>
        new("event-id", "daybell://meeting/00000000-0000-0000-0000-000000000001",
            "Meeting updated", string.Empty, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(30));
}
