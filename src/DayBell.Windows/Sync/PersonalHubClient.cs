using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace DayBell.Windows.Sync;

/// <summary>Small authenticated REST client. It never logs or exposes bearer tokens.</summary>
public sealed class PersonalHubClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly string _baseUrl;

    public PersonalHubClient(PersonalHubCredentials credentials, HttpMessageHandler? handler = null)
    {
        _baseUrl = PersonalHubEndpoint.Normalize(credentials.BaseUrl);
        if (string.IsNullOrWhiteSpace(credentials.AccessToken))
            throw new ArgumentException("Access token is required.", nameof(credentials));

        _httpClient = handler is null ? new HttpClient() : new HttpClient(handler);
        _ownsClient = true;
        _httpClient.Timeout = TimeSpan.FromSeconds(15);
        _httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", credentials.AccessToken);
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public async Task TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync($"{_baseUrl}/v1/daybell/meetings?include_deleted=true", cancellationToken);
        if (response.IsSuccessStatusCode) return;

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new PersonalHubConnectionException("PersonalHub отклонил токен. Проверьте access token и его срок действия.", response.StatusCode);
        if (response.StatusCode == HttpStatusCode.Forbidden)
            throw new PersonalHubConnectionException("У токена нет разрешения daybell:read.", response.StatusCode);
        throw new PersonalHubConnectionException(
            $"PersonalHub вернул HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).", response.StatusCode);
    }

    public void Dispose()
    {
        if (_ownsClient) _httpClient.Dispose();
    }
}

public sealed class PersonalHubConnectionException(string message, HttpStatusCode statusCode)
    : HttpRequestException(message, null, statusCode)
{
}
