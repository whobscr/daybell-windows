using Google.Apis.Auth.OAuth2;
using Google.Apis.Calendar.v3;
using Google.Apis.Services;

namespace DayBell.Windows.Sync;

public sealed record GoogleCalendarInfo(
    string Id,
    string DisplayName,
    bool IsPrimary,
    string AccessRole);

/// <summary>Validates an authorized Google account and discovers calendars the user can edit.</summary>
public static class GoogleCalendarAccountService
{
    public static async Task<IReadOnlyList<GoogleCalendarInfo>> ListWritableCalendarsAsync(
        UserCredential credential,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);

        using var service = new CalendarService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "DayBell for Windows"
        });

        var calendars = new List<GoogleCalendarInfo>();
        var request = service.CalendarList.List();
        request.ShowDeleted = false;
        request.MaxResults = 250;

        do
        {
            var page = await request.ExecuteAsync(cancellationToken);
            foreach (var item in page.Items ?? [])
            {
                var accessRole = item.AccessRole ?? string.Empty;
                if (accessRole is not ("owner" or "writer") || string.IsNullOrWhiteSpace(item.Id))
                    continue;

                var displayName = item.SummaryOverride ?? item.Summary ?? item.Id;
                calendars.Add(new GoogleCalendarInfo(
                    item.Id,
                    displayName,
                    item.Primary == true,
                    accessRole));
            }

            request.PageToken = page.NextPageToken;
        }
        while (!string.IsNullOrWhiteSpace(request.PageToken));

        return calendars
            .OrderByDescending(calendar => calendar.IsPrimary)
            .ThenBy(calendar => calendar.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }
}
