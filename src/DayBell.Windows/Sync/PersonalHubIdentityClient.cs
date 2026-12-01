using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DayBell.Windows.Sync;

public static class PersonalHubIdentityClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static async Task<PersonalHubCredentials> PairAsync(
        string baseUrl, string pairingCode, string deviceName,
        HttpMessageHandler? handler = null, CancellationToken cancellationToken = default)
    {
        var normalized = PersonalHubEndpoint.Normalize(baseUrl);
        if (string.IsNullOrWhiteSpace(pairingCode)) throw new ArgumentException("Pairing code is required.", nameof(pairingCode));
        if (string.IsNullOrWhiteSpace(deviceName)) throw new ArgumentException("Device name is required.", nameof(deviceName));

        using var http = CreateClient(normalized, handler);
        using var response = await http.PostAsJsonAsync("v1/devices/pair", new
        {
            code = pairingCode.Trim(), device_name = deviceName.Trim(), platform = "windows"
        }, JsonOptions, cancellationToken);
        var tokens = await ReadTokensAsync(response, cancellationToken, "привязки устройства");
        return new PersonalHubCredentials(normalized, tokens.AccessToken, tokens.RefreshToken,
            DateTimeOffset.UtcNow.AddSeconds(tokens.ExpiresIn), tokens.Device?.Id, tokens.SessionId);
    }

    public static async Task<PersonalHubCredentials> RefreshAsync(
        PersonalHubCredentials current, HttpMessageHandler? handler = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (string.IsNullOrWhiteSpace(current.RefreshToken))
            throw new InvalidOperationException("No refresh token is stored. Pair this device again.");

        var normalized = PersonalHubEndpoint.Normalize(current.BaseUrl);
        using var http = CreateClient(normalized, handler);
        using var response = await http.PostAsJsonAsync("v1/identity/token/refresh",
            new { refresh_token = current.RefreshToken }, JsonOptions, cancellationToken);
        var tokens = await ReadTokensAsync(response, cancellationToken, "обновления refresh token");
        return current with
        {
            BaseUrl = normalized, AccessToken = tokens.AccessToken, RefreshToken = tokens.RefreshToken,
            AccessTokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(tokens.ExpiresIn),
            SessionId = tokens.SessionId ?? current.SessionId
        };
    }

    private static HttpClient CreateClient(string baseUrl, HttpMessageHandler? handler)
    {
        var http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        http.Timeout = TimeSpan.FromSeconds(15);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return http;
    }

    private static async Task<TokenResponse> ReadTokensAsync(HttpResponseMessage response, CancellationToken cancellationToken, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            var message = response.StatusCode switch
            {
                HttpStatusCode.BadRequest => "Код привязки недействителен или истёк. Создайте новый код на PersonalHub.",
                HttpStatusCode.Unauthorized => $"PersonalHub отклонил запрос {operation} (HTTP 401). Ответ сервера: {TryReadServerDetail(detail) ?? "причина не указана"}.",
                HttpStatusCode.Forbidden => "У текущей учётной записи нет разрешения на эту операцию.",
                _ => $"PersonalHub вернул HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). {detail}".Trim()
            };
            throw new PersonalHubConnectionException(message, response.StatusCode);
        }

        var tokens = await response.Content.ReadFromJsonAsync<TokenResponse>(JsonOptions, cancellationToken);
        if (tokens is null || string.IsNullOrWhiteSpace(tokens.AccessToken) ||
            string.IsNullOrWhiteSpace(tokens.RefreshToken) || tokens.ExpiresIn <= 0)
            throw new PersonalHubConnectionException("PersonalHub вернул неполный набор токенов.", response.StatusCode);
        return tokens;
    }

    private static string? TryReadServerDetail(string responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody)) return null;
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.TryGetProperty("detail", out var detail) &&
                detail.ValueKind == JsonValueKind.String)
                return detail.GetString();
        }
        catch (JsonException) { }
        return null;
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("session_id")] string? SessionId,
        [property: JsonPropertyName("device")] DeviceResponse? Device);

    private sealed record DeviceResponse(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name);
}
