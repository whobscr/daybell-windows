using System.Net;
using System.Net.Http.Headers;
using Google;
using Google.Apis.Calendar.v3;
using Google.Apis.Calendar.v3.Data;
using Google.Apis.Services;

namespace DayBell.Windows.Sync;

/// <summary>Google Calendar API implementation with ETag-conditional updates and deletes.</summary>
public sealed class GoogleCalendarEventProvider : ICalendarEventProvider, IDisposable
{
    private const string MarkerKey = "daybell_marker";
    private readonly CalendarService _service;

    public GoogleCalendarEventProvider(Google.Apis.Auth.OAuth2.UserCredential credential)
    {
        _service = new CalendarService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "DayBell for Windows"
        });
    }

    public async Task<CalendarEventSnapshot?> GetEventAsync(
        string calendarId, string eventId, CancellationToken cancellationToken = default)
    {
        try
        {
            var item = await _service.Events.Get(calendarId, eventId).ExecuteAsync(cancellationToken);
            return ToSnapshot(item);
        }
        catch (GoogleApiException exception) when (exception.HttpStatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<CalendarEventSnapshot> CreateEventAsync(
        string calendarId, CalendarEventDraft draft, CancellationToken cancellationToken = default)
    {
        var request = _service.Events.Insert(ToGoogleEvent(draft), calendarId);
        return ToSnapshot(await request.ExecuteAsync(cancellationToken));
    }

    public async Task<CalendarEventSnapshot> UpdateEventAsync(
        string calendarId, CalendarEventSnapshot existing, CalendarEventDraft draft,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(existing.ETag))
            throw new InvalidOperationException("Google Calendar не вернул ETag; безопасное обновление отменено.");

        var request = _service.Events.Update(ToGoogleEvent(draft), calendarId, existing.EventId);
        request.ModifyRequest += message =>
            message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(existing.ETag));
        try
        {
            return ToSnapshot(await request.ExecuteAsync(cancellationToken));
        }
        catch (GoogleApiException exception) when (exception.HttpStatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new CalendarProviderConcurrencyException(
                "Событие Google Calendar изменилось после чтения. Проекция остановлена для повторной сверки.", exception);
        }
    }

    public async Task DeleteEventAsync(
        string calendarId, CalendarEventSnapshot existing, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(existing.ETag))
            throw new InvalidOperationException("Google Calendar не вернул ETag; безопасное удаление отменено.");

        var request = _service.Events.Delete(calendarId, existing.EventId);
        request.ModifyRequest += message =>
            message.Headers.IfMatch.Add(EntityTagHeaderValue.Parse(existing.ETag));
        try
        {
            await request.ExecuteAsync(cancellationToken);
        }
        catch (GoogleApiException exception) when (exception.HttpStatusCode == HttpStatusCode.PreconditionFailed)
        {
            throw new CalendarProviderConcurrencyException(
                "Событие Google Calendar изменилось перед удалением. Удаление отменено.", exception);
        }
        catch (GoogleApiException exception) when (exception.HttpStatusCode == HttpStatusCode.NotFound)
        {
            // Already absent is idempotent for a delete request.
        }
    }

    private static Event ToGoogleEvent(CalendarEventDraft draft) => new()
    {
        Id = draft.EventId,
        Summary = draft.Title,
        Description = draft.Description,
        Start = new EventDateTime { DateTimeDateTimeOffset = draft.StartsAt },
        End = new EventDateTime { DateTimeDateTimeOffset = draft.EndsAt },
        ExtendedProperties = new Event.ExtendedPropertiesData
        {
            Private__ = new Dictionary<string, string> { [MarkerKey] = draft.Marker }
        }
    };

    private static CalendarEventSnapshot ToSnapshot(Event item)
    {
        var start = item.Start?.DateTimeDateTimeOffset
            ?? throw new InvalidOperationException("Google Calendar event has no timed start.");
        var end = item.End?.DateTimeDateTimeOffset
            ?? throw new InvalidOperationException("Google Calendar event has no timed end.");
        var marker = item.ExtendedProperties?.Private__ is { } properties &&
                     properties.TryGetValue(MarkerKey, out var value)
            ? value
            : string.Empty;
        return new CalendarEventSnapshot(
            item.Id ?? throw new InvalidOperationException("Google Calendar returned an event without an ID."),
            marker, item.Summary ?? string.Empty, item.Description ?? string.Empty,
            start, end, item.ETag);
    }

    public void Dispose() => _service.Dispose();
}

public sealed class CalendarProviderConcurrencyException(string message, Exception innerException)
    : Exception(message, innerException);
