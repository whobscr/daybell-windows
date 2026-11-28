using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace DayBell.Windows.Sync;

/// <summary>Authenticated read-only REST client for the PersonalHub DayBell API.</summary>
public sealed class PersonalHubClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;

    public PersonalHubClient(PersonalHubCredentials credentials, HttpMessageHandler? handler = null)
    {
        _baseUrl = PersonalHubEndpoint.Normalize(credentials.BaseUrl);
        if (string.IsNullOrWhiteSpace(credentials.AccessToken))
            throw new ArgumentException("Access token is required.", nameof(credentials));

        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", credentials.AccessToken);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(
            $"{_baseUrl}/v1/daybell/meetings?include_deleted=true", cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<PersonalHubSnapshot> GetSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var meetings = await GetAsync<PersonalHubMeetingDto[]>(
            "/v1/daybell/meetings?include_deleted=true", cancellationToken);
        var series = await GetAsync<PersonalHubSeriesDto[]>("/v1/daybell/series", cancellationToken);
        return new PersonalHubSnapshot(meetings, series);
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(_baseUrl + path, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var result = await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
        return result ?? throw new PersonalHubConnectionException(
            "PersonalHub вернул пустой или некорректный JSON-ответ.", response.StatusCode);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new PersonalHubConnectionException("PersonalHub отклонил токен. Проверьте access token и его срок действия.", response.StatusCode);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new PersonalHubConnectionException("У токена нет разрешения daybell:read.", response.StatusCode);

        var detail = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new PersonalHubConnectionException(
            $"PersonalHub вернул HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). {detail}".Trim(),
            response.StatusCode);
    }

    public void Dispose() => _httpClient.Dispose();
}

public sealed class PersonalHubConnectionException(string message, HttpStatusCode statusCode)
    : HttpRequestException(message, null, statusCode);
