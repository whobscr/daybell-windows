using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using DayBell.Core.Meetings;
using DayBell.Core.Recurrence;
using DayBell.Core.Persistence;
using DayBell.Windows.Diagnostics;

namespace DayBell.Windows.Sync;

public sealed class PersonalHubClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly PersonalHubCredentialStore? _credentialStore;
    private PersonalHubCredentials _credentials;

    public PersonalHubClient(PersonalHubCredentials credentials, HttpMessageHandler? handler = null,
        PersonalHubCredentialStore? credentialStore = null)
    {
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _baseUrl = PersonalHubEndpoint.Normalize(credentials.BaseUrl);
        if (string.IsNullOrWhiteSpace(credentials.Token))
            throw new ArgumentException("Personal Hub token is required.", nameof(credentials));
        _credentialStore = credentialStore;
        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + "/v1/daybell/meetings?include_deleted=true");
        await AuthorizeAsync(request, cancellationToken);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public Task<PersonalHubIdentityDto> GetIdentityAsync(CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubIdentityDto>("/v1/identity/me", cancellationToken);

    public async Task<PersonalHubSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var meetings = await GetAsync<PersonalHubMeetingDto[]>("/v1/daybell/meetings?include_deleted=true", cancellationToken);
        var series = await GetAsync<PersonalHubSeriesDto[]>("/v1/daybell/series", cancellationToken);
        return new PersonalHubSnapshot(meetings, series);
    }

    public Task<PersonalHubMeetingDto> CreateMeetingAsync(Meeting meeting, Guid mutationId, DateTimeOffset? updatedAt = null, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["id"] = meeting.Id, ["starts_at"] = meeting.MeetingAt, ["title"] = meeting.Title,
            ["source"] = meeting.Source, ["description"] = meeting.Description,
            ["lead_minutes"] = meeting.LeadMinutes, ["cancelled"] = meeting.Cancelled,
            ["completed"] = meeting.Completed, ["snooze_until"] = meeting.SnoozeUntil,
            ["snooze_count"] = meeting.SnoozeCount, ["recurrence_series_id"] = meeting.RecurrenceSeriesId,
            ["occurrence_date"] = meeting.OccurrenceDate, ["recurrence_exception"] = meeting.IsRecurrenceException,
            ["meeting_type_id"] = meeting.MeetingTypeId, ["retain_media"] = meeting.RetainMedia,
            ["mutation_id"] = mutationId
        };
        if (updatedAt is not null) body["updated_at"] = updatedAt.Value;
        return SendAsync<PersonalHubMeetingDto>(HttpMethod.Post, "/v1/daybell/meetings", body, cancellationToken);
    }

    public Task<PersonalHubMeetingDto> UpdateMeetingAsync(Meeting meeting, Guid mutationId, int expectedRevision, DateTimeOffset? updatedAt = null, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["mutation_id"] = mutationId, ["expected_revision"] = expectedRevision, ["starts_at"] = meeting.MeetingAt,
            ["title"] = meeting.Title, ["source"] = meeting.Source, ["description"] = meeting.Description,
            ["lead_minutes"] = meeting.LeadMinutes, ["cancelled"] = meeting.Cancelled, ["completed"] = meeting.Completed,
            ["snooze_until"] = meeting.SnoozeUntil, ["snooze_count"] = meeting.SnoozeCount,
            ["recurrence_exception"] = meeting.IsRecurrenceException, ["meeting_type_id"] = meeting.MeetingTypeId,
            ["retain_media"] = meeting.RetainMedia
        };
        if (updatedAt is not null) body["updated_at"] = updatedAt.Value;
        return SendAsync<PersonalHubMeetingDto>(HttpMethod.Patch, $"/v1/daybell/meetings/{meeting.Id}", body, cancellationToken);
    }

    public Task<JsonElement> DeleteMeetingAsync(Guid id, Guid mutationId, int expectedRevision, DateTimeOffset? updatedAt = null, CancellationToken cancellationToken = default)
    {
        var timestamp = updatedAt is null ? string.Empty : $"&updated_at={Uri.EscapeDataString(updatedAt.Value.ToUniversalTime().ToString("O"))}";
        return SendAsync<JsonElement>(HttpMethod.Delete, $"/v1/daybell/meetings/{id}?expected_revision={expectedRevision}&mutation_id={mutationId}{timestamp}", null, cancellationToken);
    }

    public Task<PersonalHubSeriesDto> CreateSeriesAsync(WeeklyRecurrence series, Guid mutationId, DateTimeOffset? updatedAt = null, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["mutation_id"] = mutationId, ["id"] = series.Id, ["title"] = series.Title, ["source"] = series.Source,
            ["description"] = series.Description, ["lead_minutes"] = series.LeadMinutes,
            ["days_of_week_mask"] = series.DaysOfWeekMask, ["local_time_minutes"] = series.LocalTimeMinutes,
            ["weekday_times"] = ToWeekdayTimes(series), ["meeting_type_id"] = series.MeetingTypeId,
            ["time_zone_id"] = series.TimeZoneId, ["start_date"] = series.StartDate, ["end_date"] = series.EndDate,
            ["active"] = series.IsActive
        };
        if (updatedAt is not null) body["updated_at"] = updatedAt.Value;
        return SendAsync<PersonalHubSeriesDto>(HttpMethod.Post, "/v1/daybell/series", body, cancellationToken);
    }

    public Task<PersonalHubSeriesDto> UpdateSeriesAsync(WeeklyRecurrence series, Guid mutationId, int expectedRevision, DateTimeOffset? updatedAt = null, CancellationToken cancellationToken = default)
    {
        var body = new Dictionary<string, object?>
        {
            ["mutation_id"] = mutationId, ["expected_revision"] = expectedRevision, ["title"] = series.Title,
            ["source"] = series.Source, ["description"] = series.Description, ["lead_minutes"] = series.LeadMinutes,
            ["days_of_week_mask"] = series.DaysOfWeekMask, ["local_time_minutes"] = series.LocalTimeMinutes,
            ["weekday_times"] = ToWeekdayTimes(series), ["meeting_type_id"] = series.MeetingTypeId,
            ["time_zone_id"] = series.TimeZoneId, ["start_date"] = series.StartDate, ["end_date"] = series.EndDate,
            ["active"] = series.IsActive
        };
        if (updatedAt is not null) body["updated_at"] = updatedAt.Value;
        return SendAsync<PersonalHubSeriesDto>(HttpMethod.Patch, $"/v1/daybell/series/{series.Id}", body, cancellationToken);
    }

    public Task<JsonElement> DeleteSeriesAsync(Guid id, Guid mutationId, int expectedRevision, DateTimeOffset? updatedAt = null, CancellationToken cancellationToken = default)
    {
        var timestamp = updatedAt is null ? string.Empty : $"&updated_at={Uri.EscapeDataString(updatedAt.Value.ToUniversalTime().ToString("O"))}";
        return SendAsync<JsonElement>(HttpMethod.Delete, $"/v1/daybell/series/{id}?expected_revision={expectedRevision}&mutation_id={mutationId}{timestamp}", null, cancellationToken);
    }

    public Task<PersonalHubMeetingTypeDto[]> GetMeetingTypesAsync(CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubMeetingTypeDto[]>("/v1/daybell/meeting-types", cancellationToken);

    public Task<PersonalHubCalendarSettingsDto> GetCalendarSettingsAsync(CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubCalendarSettingsDto>("/v1/daybell/settings", cancellationToken);

    public Task<PersonalHubMeetingTypeDto> CreateMeetingTypeAsync(string name, string? color, Guid mutationId, CancellationToken cancellationToken = default) =>
        SendAsync<PersonalHubMeetingTypeDto>(HttpMethod.Post, "/v1/daybell/meeting-types", new
        {
            mutation_id = mutationId, name, color
        }, cancellationToken);

    public Task<PersonalHubMeetingTypeDto> UpdateMeetingTypeAsync(Guid id, string name, string? color, int expectedRevision, Guid mutationId, CancellationToken cancellationToken = default) =>
        SendAsync<PersonalHubMeetingTypeDto>(HttpMethod.Patch, $"/v1/daybell/meeting-types/{id}", new
        {
            mutation_id = mutationId, expected_revision = expectedRevision, name, color
        }, cancellationToken);

    public Task<JsonElement> DeleteMeetingTypeAsync(Guid id, int expectedRevision, Guid mutationId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Delete, $"/v1/daybell/meeting-types/{id}?expected_revision={expectedRevision}&mutation_id={mutationId}", null, cancellationToken);

    public Task<PersonalHubCalendarSettingsDto> UpdateCalendarSettingsAsync(bool requireMeetingType, int expectedRevision, Guid mutationId, CancellationToken cancellationToken = default) =>
        SendAsync<PersonalHubCalendarSettingsDto>(HttpMethod.Patch, "/v1/daybell/settings", new
        {
            mutation_id = mutationId, expected_revision = expectedRevision,
            require_meeting_type = requireMeetingType
        }, cancellationToken);

    public Task<PersonalHubMeetingDto[]> GetMeetingsAsync(CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubMeetingDto[]>("/v1/daybell/meetings?include_deleted=true", cancellationToken);


    public Task<JsonElement[]> GetChecklistTypesAsync(CancellationToken cancellationToken = default) =>
        GetAsync<JsonElement[]>("/v1/checklists/types", cancellationToken);

    public Task<JsonElement[]> GetChecklistsAsync(string status, string? query = null, Guid? typeId = null, CancellationToken cancellationToken = default)
    {
        var path = "/v1/checklists/?status=" + Uri.EscapeDataString(status);
        if (!string.IsNullOrWhiteSpace(query)) path += "&q=" + Uri.EscapeDataString(query);
        if (typeId is not null) path += "&type_id=" + typeId.Value;
        return GetAsync<JsonElement[]>(path, cancellationToken);
    }

    public Task<JsonElement[]> GetChecklistSuggestionsAsync(string query, CancellationToken cancellationToken = default) =>
        GetAsync<JsonElement[]>("/v1/checklists/items/suggestions?q=" + Uri.EscapeDataString(query), cancellationToken);

    public Task<JsonElement> CreateChecklistAsync(string title, Guid? typeId, bool pinned, object[] items, Guid mutationId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, "/v1/checklists/", new
        {
            title, type_id = typeId, pinned, items, mutation_id = mutationId
        }, cancellationToken);

    public Task<JsonElement> UpdateChecklistAsync(Guid id, int expectedRevision, string? title, Guid? typeId, bool? pinned, object[]? items, Guid mutationId, bool clearType = false, CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?>
        {
            ["mutation_id"] = mutationId,
            ["expected_revision"] = expectedRevision
        };
        if (title is not null) payload["title"] = title;
        if (clearType) payload["type_id"] = null;
        else if (typeId is not null) payload["type_id"] = typeId;
        if (pinned is not null) payload["pinned"] = pinned;
        if (items is not null) payload["items"] = items;
        return SendAsync<JsonElement>(HttpMethod.Patch, $"/v1/checklists/{id}", payload, cancellationToken);
    }

    public Task<JsonElement> ArchiveChecklistAsync(Guid id, int expectedRevision, Guid mutationId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, $"/v1/checklists/{id}/archive?expected_revision={expectedRevision}&mutation_id={mutationId}", null, cancellationToken);

    public Task<JsonElement> CopyArchivedChecklistAsync(Guid archiveId, string? title, Guid mutationId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, $"/v1/checklists/archive/{archiveId}/copy", new
        {
            mutation_id = mutationId, title
        }, cancellationToken);

    public Task<JsonElement> CreateChecklistTypeAsync(string name, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, "/v1/checklists/types", new { name }, cancellationToken);

    public Task<PersonalHubNoteDto[]> GetNotesAsync(Guid? occurrenceId = null, CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubNoteDto[]>(occurrenceId is null
            ? "/v1/notes/"
            : $"/v1/notes/?occurrence_id={occurrenceId}", cancellationToken);

    public Task<PersonalHubNoteDto> CreateNoteAsync(string title, string contentMarkdown, string source, Guid mutationId, CancellationToken cancellationToken = default) =>
        SendAsync<PersonalHubNoteDto>(HttpMethod.Post, "/v1/notes/", new
        {
            title, content_markdown = contentMarkdown, source, mutation_id = mutationId
        }, cancellationToken);

    public Task<PersonalHubNoteDto> UpdateNoteAsync(Guid id, string title, string contentMarkdown, int expectedRevision, Guid mutationId, CancellationToken cancellationToken = default) =>
        SendAsync<PersonalHubNoteDto>(HttpMethod.Patch, $"/v1/notes/{id}", new
        {
            title, content_markdown = contentMarkdown,
            expected_revision = expectedRevision, mutation_id = mutationId
        }, cancellationToken);

    public Task<JsonElement> DeleteNoteAsync(Guid id, int expectedRevision, Guid mutationId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Delete, $"/v1/notes/{id}?expected_revision={expectedRevision}&mutation_id={mutationId}", null, cancellationToken);

    public Task<PersonalHubNoteLinkDto> LinkNoteToMeetingAsync(Guid noteId, Guid occurrenceId, Guid mutationId, string role = "meeting-note", CancellationToken cancellationToken = default) =>
        SendAsync<PersonalHubNoteLinkDto>(HttpMethod.Put, $"/v1/notes/{noteId}/meetings/{occurrenceId}", new
        {
            mutation_id = mutationId, relation_metadata = new { role }
        }, cancellationToken);

    public Task<JsonElement> UnlinkNoteFromMeetingAsync(Guid noteId, Guid occurrenceId, Guid mutationId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Delete, $"/v1/notes/{noteId}/meetings/{occurrenceId}?mutation_id={mutationId}", null, cancellationToken);


    public Task<PersonalHubTranscriptDto[]> GetTranscriptsAsync(Guid occurrenceId, CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubTranscriptDto[]>($"/v1/media/meetings/{occurrenceId}/transcripts", cancellationToken);

    public Task<PersonalHubDeleteTranscriptResponse> DeleteTranscriptAsync(
        Guid transcriptId, CancellationToken cancellationToken = default) =>
        SendAsync<PersonalHubDeleteTranscriptResponse>(
            HttpMethod.Delete, $"/v1/media/transcripts/{transcriptId}", null, cancellationToken);

    public Task<PersonalHubTranscriptSegmentDto[]> GetTranscriptSegmentsAsync(Guid transcriptId, CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubTranscriptSegmentDto[]>($"/v1/media/transcripts/{transcriptId}/segments", cancellationToken);

    public Task<PersonalHubTranscriptSpeakerDto[]> GetTranscriptSpeakersAsync(Guid transcriptId, CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubTranscriptSpeakerDto[]>($"/v1/media/transcripts/{transcriptId}/speakers", cancellationToken);

    public Task<PersonalHubSpeakerProfileDto[]> GetSpeakerProfilesAsync(CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubSpeakerProfileDto[]>("/v1/media/speaker-profiles", cancellationToken);


    public Task<PersonalHubSpeakerProfileCacheDto> GetSpeakerProfileCacheAsync(
        CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubSpeakerProfileCacheDto>("/v1/media/speaker-profiles/cache", cancellationToken);

    public Task<PersonalHubLocalProcessingResultResponse> SubmitLocalProcessingResultAsync(
        Guid occurrenceId,
        PersonalHubLocalProcessingResultRequest result,
        CancellationToken cancellationToken = default) =>
        SendAsync<PersonalHubLocalProcessingResultResponse>(
            HttpMethod.Post, $"/v1/media/meetings/{occurrenceId}/local-results", result, cancellationToken);


    public Task<JsonElement> AssignTranscriptSpeakerAsync(
        Guid transcriptId, Guid speakerId, string? name = null, Guid? profileId = null,
        CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Put,
            $"/v1/media/transcripts/{transcriptId}/speakers/{speakerId}/identity",
            new { name, profile_id = profileId }, cancellationToken);

    public Task<PersonalHubIntelligenceDto[]> GetMeetingIntelligenceAsync(Guid occurrenceId, CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubIntelligenceDto[]>($"/v1/media/meetings/{occurrenceId}/intelligence", cancellationToken);

    public Task<JsonElement> DeleteMeetingIntelligenceAsync(
        Guid analysisId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(
            HttpMethod.Delete, $"/v1/media/intelligence/{analysisId}", null, cancellationToken);

    public Task<PersonalHubMediaJobDto[]> GetMeetingIntelligenceJobsAsync(Guid occurrenceId, CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubMediaJobDto[]>($"/v1/media/meetings/{occurrenceId}/intelligence/jobs", cancellationToken);

    public Task<JsonElement> EnqueueMeetingIntelligenceAsync(Guid transcriptId, Guid idempotencyKey, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, $"/v1/media/transcripts/{transcriptId}/intelligence",
            new { idempotency_key = idempotencyKey }, cancellationToken);

    public Task<PersonalHubMediaJobDto> GetMediaJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubMediaJobDto>($"/v1/media/jobs/{jobId}", cancellationToken);

    public async Task<JsonElement> UploadMeetingAssetAsync(
        Guid occurrenceId, string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Файл записи не найден.", filePath);

        var extension = Path.GetExtension(filePath).ToLowerInvariant();
        var contentType = extension switch
        {
            ".mp4" => "video/mp4",
            ".mov" => "video/quicktime",
            ".webm" => "video/webm",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".m4a" => "audio/mp4",
            ".aac" => "audio/aac",
            ".flac" => "audio/flac",
            ".ogg" => "audio/ogg",
            ".mkv" => "application/octet-stream",
            _ => throw new InvalidOperationException("Поддерживаются MKV, MP4, MOV, WebM, MP3, WAV, M4A, AAC, FLAC и OGG.")
        };
        if (_credentialStore is not null)
            _credentials = await _credentialStore.LoadAsync(cancellationToken) ?? _credentials;

        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var multipart = new MultipartFormDataContent();
        using var fileContent = new StreamContent(stream, 1024 * 1024);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        multipart.Add(fileContent, "file", Path.GetFileName(filePath));

        using var uploadTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        uploadTimeout.CancelAfter(TimeSpan.FromMinutes(30));
        using var uploadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        using var request = new HttpRequestMessage(HttpMethod.Post,
            _baseUrl + $"/v1/media/meetings/{occurrenceId}/assets") { Content = multipart };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _credentials.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        DiagnosticLog.Write("Media", $"Uploading meeting recording; occurrence={occurrenceId}; file={Path.GetFileName(filePath)}; bytes={stream.Length}.");
        using var response = await uploadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, uploadTimeout.Token);
        await EnsureSuccessAsync(response, uploadTimeout.Token);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, uploadTimeout.Token);
        DiagnosticLog.Write("Media", $"Meeting recording uploaded; occurrence={occurrenceId}.");
        return result;
    }

    public Task<JsonElement> EnqueueTranscriptionAsync(
        Guid assetId, Guid idempotencyKey, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, $"/v1/media/assets/{assetId}/transcriptions",
            new { idempotency_key = idempotencyKey.ToString() }, cancellationToken);

    public Task<PersonalHubConversationDto[]> GetAiConversationsAsync(CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubConversationDto[]>("/v1/ai/conversations", cancellationToken);

    public Task<PersonalHubConversationDto> CreateAiConversationAsync(string title = "Новый диалог", CancellationToken cancellationToken = default) =>
        SendAsync<PersonalHubConversationDto>(HttpMethod.Post, "/v1/ai/conversations", new { title }, cancellationToken);

    public Task<JsonElement> DeleteAiConversationAsync(Guid conversationId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Delete, $"/v1/ai/conversations/{conversationId}", null, cancellationToken);

    public Task<PersonalHubChatMessageDto[]> GetAiMessagesAsync(Guid conversationId, CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubChatMessageDto[]>($"/v1/ai/conversations/{conversationId}/messages", cancellationToken);

    public Task<PersonalHubChatSendDto> SendAiMessageAsync(
        Guid conversationId,
        string content,
        Guid idempotencyKey,
        bool enableThinking = false,
        CancellationToken cancellationToken = default) =>
        SendAsync<PersonalHubChatSendDto>(HttpMethod.Post, $"/v1/ai/conversations/{conversationId}/messages",
            new { content, idempotency_key = idempotencyKey.ToString(), enable_thinking = enableThinking },
            cancellationToken);

    public Task<PersonalHubAiJobDto> GetAiJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        GetAsync<PersonalHubAiJobDto>($"/v1/ai/jobs/{jobId}", cancellationToken);

    public Task<JsonElement> CancelAiJobAsync(Guid jobId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, $"/v1/ai/jobs/{jobId}/cancel", new { }, cancellationToken);

    public async Task<long> StreamMediaJobAsync(
        Guid jobId, long after, Func<long, string, JsonElement, Task> onEvent,
        CancellationToken cancellationToken = default)
    {
        if (_credentialStore is not null)
            _credentials = await _credentialStore.LoadAsync(cancellationToken) ?? _credentials;

        DiagnosticLog.Write("Media/SSE", $"Starting job stream; jobId={jobId}; cursor={after}.");
        using var streamingClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get,
            _baseUrl + $"/v1/media/jobs/{jobId}/stream?after={after}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _credentials.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var response = await streamingClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var cursor = after;
        string? eventType = null;
        long? eventId = null;
        var data = new System.Text.StringBuilder();
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            if (line.Length == 0)
            {
                if (eventType == "close") break;
                if (data.Length > 0)
                {
                    using var document = JsonDocument.Parse(data.ToString());
                    var sequence = eventId ?? cursor;
                    await onEvent(sequence, eventType ?? "message", document.RootElement.Clone());
                    cursor = Math.Max(cursor, sequence);
                }
                eventType = null;
                eventId = null;
                data.Clear();
            }
            else if (line.StartsWith("id:", StringComparison.Ordinal))
            {
                if (long.TryParse(line[3..].Trim(), out var parsed)) eventId = parsed;
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
                eventType = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line[5..].TrimStart());
            }
        }
        DiagnosticLog.Write("Media/SSE", $"Job stream ended; last cursor={cursor}.");
        return cursor;
    }

    public async Task<long> StreamAiJobAsync(
        Guid jobId, long after, Func<long, string, JsonElement, Task> onEvent,
        CancellationToken cancellationToken = default)
    {
        if (_credentialStore is not null)
            _credentials = await _credentialStore.LoadAsync(cancellationToken) ?? _credentials;

        DiagnosticLog.Write("AI/SSE", $"Starting job stream; jobId={jobId}; cursor={after}.");
        using var streamingClient = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        using var request = new HttpRequestMessage(HttpMethod.Get,
            _baseUrl + $"/v1/ai/jobs/{jobId}/stream?after={after}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _credentials.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var response = await streamingClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        DiagnosticLog.Write("AI/SSE", $"Job stream response: HTTP {(int)response.StatusCode}; content-type={response.Content.Headers.ContentType}.");
        await EnsureSuccessAsync(response, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var cursor = after;
        string? eventType = null;
        long? eventId = null;
        var data = new System.Text.StringBuilder();
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            if (line.Length == 0)
            {
                if (eventType == "close") break;
                if (data.Length > 0)
                {
                    using var document = JsonDocument.Parse(data.ToString());
                    var sequence = eventId ?? cursor;
                    DiagnosticLog.Write("AI/SSE", $"Event received; type={eventType ?? "message"}; sequence={sequence}.");
                    await onEvent(sequence, eventType ?? "message", document.RootElement.Clone());
                    cursor = Math.Max(cursor, sequence);
                }
                eventType = null;
                eventId = null;
                data.Clear();
            }
            else if (line.StartsWith("id:", StringComparison.Ordinal))
            {
                if (long.TryParse(line[3..].Trim(), out var parsed)) eventId = parsed;
            }
            else if (line.StartsWith("event:", StringComparison.Ordinal))
                eventType = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0) data.Append('\n');
                data.Append(line[5..].TrimStart());
            }
        }
        DiagnosticLog.Write("AI/SSE", $"Job stream ended; last cursor={cursor}.");
        return cursor;
    }

    private static Dictionary<string, int> ToWeekdayTimes(WeeklyRecurrence series)
    {
        var times = series.WeekdayTimes.Count > 0
            ? series.WeekdayTimes
            : Enum.GetValues<DayOfWeek>()
                .Where(day => (series.DaysOfWeekMask & (1 << (((int)day + 6) % 7))) != 0)
                .ToDictionary(day => day, _ => series.LocalTimeMinutes);
        return times.ToDictionary(
            pair => (pair.Key == DayOfWeek.Sunday ? 7 : (int)pair.Key).ToString(System.Globalization.CultureInfo.InvariantCulture),
            pair => pair.Value
        );
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        DiagnosticLog.Write("REST", $"{method} {path} started.");
        try
        {
            using var request = new HttpRequestMessage(method, _baseUrl + path);
            if (body is not null) request.Content = JsonContent.Create(body, options: JsonOptions);
            await AuthorizeAsync(request, cancellationToken);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            DiagnosticLog.Write("REST", $"{method} {path} -> HTTP {(int)response.StatusCode} in {(DateTimeOffset.UtcNow - started).TotalMilliseconds:0}ms.");
            await EnsureSuccessAsync(response, cancellationToken);
        if (typeof(T) == typeof(JsonElement))
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(JsonOptions, cancellationToken);
            return (T)(object)json;
        }
        var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
        return result ?? throw new PersonalHubConnectionException("PersonalHub вернул пустой JSON-ответ.", response.StatusCode);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("REST", $"{method} {path} failed.", exception);
            throw;
        }
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        DiagnosticLog.Write("REST", $"GET {path} started.");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
            await AuthorizeAsync(request, cancellationToken);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            DiagnosticLog.Write("REST", $"GET {path} -> HTTP {(int)response.StatusCode} in {(DateTimeOffset.UtcNow - started).TotalMilliseconds:0}ms.");
            await EnsureSuccessAsync(response, cancellationToken);
            var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
            return result ?? throw new PersonalHubConnectionException("PersonalHub вернул пустой или некорректный JSON-ответ.", response.StatusCode);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("REST", $"GET {path} failed.", exception);
            throw;
        }
    }

    private async Task AuthorizeAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (_credentialStore is not null)
            _credentials = await _credentialStore.LoadAsync(cancellationToken) ?? _credentials;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _credentials.Token);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new PersonalHubConnectionException("Personal Hub отклонил токен. Проверьте его или создайте новый в панели управления.", response.StatusCode);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new PersonalHubConnectionException("У токена Personal Hub недостаточно разрешений. Для DayBell нужны daybell:read / daybell:write, для заметок — notes:read / notes:write, для AI Chat — ai:read / ai:write, для загрузки записей — media:read / media:write, для чек-листов — checklists:read / checklists:write. Создайте новый долгоживущий токен в панели Personal Hub и замените его в настройках.", response.StatusCode);
        var detail = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new PersonalHubConnectionException($"PersonalHub вернул HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). {detail}".Trim(), response.StatusCode);
    }

    public void Dispose() => _httpClient.Dispose();
}

public sealed class PersonalHubConnectionException(string message, HttpStatusCode statusCode)
    : HttpRequestException(message, null, statusCode);


public sealed record PersonalHubMeetingTypeDto(
    Guid Id, string Name, string? Color, int Revision,
    [property: JsonPropertyName("deleted_at")] DateTimeOffset? DeletedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset? UpdatedAt);

public sealed record PersonalHubCalendarSettingsDto(
    [property: JsonPropertyName("require_meeting_type")] bool RequireMeetingType,
    int Revision,
    [property: JsonPropertyName("updated_at")] DateTimeOffset? UpdatedAt);

public sealed record PersonalHubNoteDto(
    Guid Id,
    string Title,
    [property: JsonPropertyName("content_markdown")] string ContentMarkdown,
    string Source,
    int Revision,
    [property: JsonPropertyName("meeting_ids")] Guid[] MeetingIds,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset? UpdatedAt,
    [property: JsonPropertyName("deleted_at")] DateTimeOffset? DeletedAt);

public sealed record PersonalHubNoteLinkDto(
    [property: JsonPropertyName("note_id")] Guid NoteId,
    [property: JsonPropertyName("occurrence_id")] Guid OccurrenceId,
    [property: JsonPropertyName("relation_metadata")] JsonElement RelationMetadata,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt);

public sealed record PersonalHubTranscriptDto(
    Guid Id, int Version, string Provider, string Model, string? Language,
    [property: JsonPropertyName("full_text")] string FullText,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt);

public sealed record PersonalHubDeleteTranscriptResponse(
    bool Deleted,
    [property: JsonPropertyName("deleted_analysis_count")] int DeletedAnalysisCount);

public sealed record PersonalHubIntelligenceDto(
    Guid Id, int Version,
    [property: JsonPropertyName("transcript_id")] Guid TranscriptId,
    JsonElement Topics, JsonElement Decisions,
    [property: JsonPropertyName("open_questions")] JsonElement OpenQuestions,
    [property: JsonPropertyName("action_items")] JsonElement ActionItems,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt);

public sealed record PersonalHubMediaJobDto(
    Guid Id, string Status, int Progress,
    [property: JsonPropertyName("stage")] string? Stage,
    [property: JsonPropertyName("stage_message")] string? StageMessage,
    [property: JsonPropertyName("waiting_reason")] string? WaitingReason,
    [property: JsonPropertyName("error_code")] string? ErrorCode,
    [property: JsonPropertyName("error_message")] string? ErrorMessage,
    [property: JsonPropertyName("transcript_id")] Guid? TranscriptId);

public sealed record PersonalHubTranscriptSpeakerDto(
    Guid Id,
    [property: JsonPropertyName("speaker_key")] string SpeakerKey,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("profile_id")] Guid? ProfileId,
    [property: JsonPropertyName("turn_count")] int TurnCount);

public sealed record PersonalHubSpeakerProfileDto(
    Guid Id, string Name,
    [property: JsonPropertyName("sample_count")] int SampleCount);

public sealed record PersonalHubTranscriptSegmentDto(
    int Sequence,
    [property: JsonPropertyName("start_seconds")] double StartSeconds,
    [property: JsonPropertyName("end_seconds")] double EndSeconds,
    string Text,
    [property: JsonPropertyName("speaker_id")] Guid? SpeakerId,
    [property: JsonPropertyName("speaker_name")] string? SpeakerName);


public sealed record PersonalHubSpeakerProfileCacheDto(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("embedding_contract")] PersonalHubSpeakerEmbeddingContractDto EmbeddingContract,
    PersonalHubSpeakerProfileCacheItemDto[] Profiles);

public sealed record PersonalHubSpeakerEmbeddingContractDto(
    string Model,
    [property: JsonPropertyName("model_version")] string ModelVersion,
    string Preprocessing,
    [property: JsonPropertyName("sample_rate")] int SampleRate,
    int Channels,
    int Dimension,
    string Normalization);

public sealed record PersonalHubSpeakerProfileCacheItemDto(
    Guid Id,
    string Name,
    [property: JsonPropertyName("sample_count")] int SampleCount,
    float[] Embedding,
    [property: JsonPropertyName("embedding_model")] string EmbeddingModel,
    [property: JsonPropertyName("embedding_model_version")] string EmbeddingModelVersion,
    [property: JsonPropertyName("embedding_preprocessing")] string EmbeddingPreprocessing,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt);

public sealed record PersonalHubLocalProcessingResultRequest(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("idempotency_key")] string IdempotencyKey,
    [property: JsonPropertyName("client_run_id")] Guid ClientRunId,
    [property: JsonPropertyName("asr_model")] string AsrModel,
    [property: JsonPropertyName("asr_model_version")] string AsrModelVersion,
    string? Language,
    [property: JsonPropertyName("full_text")] string FullText,
    [property: JsonPropertyName("diarization_model")] string? DiarizationModel,
    PersonalHubLocalSpeakerResultDto[] Speakers,
    PersonalHubLocalSpeakerTurnDto[] Turns,
    PersonalHubLocalTranscriptSegmentDto[] Segments);

public sealed record PersonalHubLocalSpeakerResultDto(
    [property: JsonPropertyName("speaker_key")] string SpeakerKey,
    [property: JsonPropertyName("profile_id")] Guid? ProfileId,
    [property: JsonPropertyName("manual_override")] bool ManualOverride,
    [property: JsonPropertyName("enrollment_confirmed")] bool EnrollmentConfirmed,
    [property: JsonPropertyName("profile_name")] string? ProfileName,
    float[]? Embedding,
    [property: JsonPropertyName("embedding_model")] string? EmbeddingModel,
    [property: JsonPropertyName("embedding_model_version")] string? EmbeddingModelVersion,
    [property: JsonPropertyName("embedding_preprocessing")] string? EmbeddingPreprocessing,
    [property: JsonPropertyName("first_seen_seconds")] double FirstSeenSeconds,
    [property: JsonPropertyName("last_seen_seconds")] double LastSeenSeconds,
    [property: JsonPropertyName("turn_count")] int TurnCount);

public sealed record PersonalHubLocalSpeakerTurnDto(
    [property: JsonPropertyName("speaker_key")] string SpeakerKey,
    [property: JsonPropertyName("start_seconds")] double StartSeconds,
    [property: JsonPropertyName("end_seconds")] double EndSeconds);

public sealed record PersonalHubLocalTranscriptSegmentDto(
    [property: JsonPropertyName("start_seconds")] double StartSeconds,
    [property: JsonPropertyName("end_seconds")] double EndSeconds,
    string Text,
    [property: JsonPropertyName("speaker_key")] string? SpeakerKey,
    [property: JsonPropertyName("speaker_overlap_ratio")] double? SpeakerOverlapRatio);

public sealed record PersonalHubLocalProcessingResultResponse(
    [property: JsonPropertyName("transcript_id")] Guid TranscriptId,
    int? Version,
    [property: JsonPropertyName("intelligence_job_id")] Guid? IntelligenceJobId,
    bool Reused,
    Dictionary<string, Guid?> Profiles);

public sealed record PersonalHubConversationDto(
    Guid Id, string Title,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset? UpdatedAt);

public sealed record PersonalHubChatMessageDto(
    Guid Id, int Sequence, string Role, string Content, string Status,
    [property: JsonPropertyName("job_id")] Guid? JobId,
    string? Provider, string? Model,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
    [property: JsonPropertyName("updated_at")] DateTimeOffset? UpdatedAt,
    [property: JsonPropertyName("citations")] PersonalHubCitationDto[]? Citations);

public sealed record PersonalHubChatSendDto(
    [property: JsonPropertyName("job_id")] Guid JobId,
    [property: JsonPropertyName("assistant_message_id")] Guid AssistantMessageId,
    string Status);

public sealed record PersonalHubAiJobDto(
    Guid Id, string Status, int Progress,
    [property: JsonPropertyName("error_message")] string? ErrorMessage);

public sealed record PersonalHubIdentityDto(
    Guid Id, string Username,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("is_active")] bool IsActive,
    string[] Scopes);

public sealed record PersonalHubCitationDto(
    string Id,
    [property: JsonPropertyName("source_type")] string SourceType,
    [property: JsonPropertyName("source_id")] string SourceId,
    [property: JsonPropertyName("chunk_id")] string ChunkId,
    [property: JsonPropertyName("source_version")] string SourceVersion,
    string Title,
    JsonElement Metadata);
