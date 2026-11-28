using System.Net;
using System.Text;
using System.Text.Json;
using DayBell.Windows.Sync;

namespace DayBell.Core.Tests;

public sealed class PersonalHubConnectionTests
{
    [Theory]
    [InlineData("https://hub.example.com", "https://hub.example.com")]
    [InlineData("https://hub.example.com/", "https://hub.example.com")]
    [InlineData("http://localhost:8000", "http://localhost:8000")]
    [InlineData("http://127.0.0.1:8000", "http://127.0.0.1:8000")]
    public void Endpoint_normalizes_supported_urls(string input, string expected) =>
        Assert.Equal(expected, PersonalHubEndpoint.Normalize(input));

    [Theory]
    [InlineData("http://hub.example.com")]
    [InlineData("ftp://hub.example.com")]
    [InlineData("not a url")]
    [InlineData("https://user:password@hub.example.com")]
    [InlineData("https://hub.example.com?token=secret")]
    [InlineData("https://hub.example.com#fragment")]
    public void Endpoint_rejects_unsafe_urls(string input) =>
        Assert.Throws<ArgumentException>(() => PersonalHubEndpoint.Normalize(input));

    [Fact]
    public async Task Credentials_are_protected_and_round_trip_for_current_user()
    {
        var path = NewPath();
        try
        {
            var store = new PersonalHubCredentialStore(path);
            await store.SaveAsync(new PersonalHubCredentials("https://hub.example.com/", "test-token",
                "refresh-secret", DateTimeOffset.UtcNow.AddMinutes(10), "device-1", "session-1"));
            var encrypted = await File.ReadAllBytesAsync(path);
            Assert.DoesNotContain("test-token", Encoding.UTF8.GetString(encrypted));
            Assert.DoesNotContain("refresh-secret", Encoding.UTF8.GetString(encrypted));
            var actual = await store.LoadAsync();
            Assert.Equal("https://hub.example.com", actual?.BaseUrl);
            Assert.Equal("test-token", actual?.AccessToken);
            Assert.Equal("refresh-secret", actual?.RefreshToken);
            Assert.Equal("device-1", actual?.DeviceId);
            Assert.Equal("session-1", actual?.SessionId);
            store.Delete();
            Assert.Null(await store.LoadAsync());
        }
        finally { DeleteFiles(path); }
    }

    [Fact]
    public async Task Pairing_posts_code_and_persists_rotatable_token_metadata()
    {
        var handler = new QueueHandler(_ => Json(HttpStatusCode.Created, """
            {"device":{"id":"device-123","name":"DESKTOP"},"access_token":"access-1",
             "refresh_token":"refresh-1","token_type":"bearer","expires_in":900,
             "refresh_expires_in":2592000,"session_id":"session-1"}
            """));
        var credentials = await PersonalHubIdentityClient.PairAsync("https://hub.example.com",
            "one-time-code", "DESKTOP", handler);
        Assert.Equal("access-1", credentials.AccessToken);
        Assert.Equal("refresh-1", credentials.RefreshToken);
        Assert.Equal("device-123", credentials.DeviceId);
        Assert.Equal("session-1", credentials.SessionId);
        Assert.InRange(credentials.AccessTokenExpiresAtUtc!.Value,
            DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));
        Assert.Equal("POST", handler.Method);
        Assert.Equal("/v1/devices/pair", handler.Path);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal("one-time-code", body.RootElement.GetProperty("code").GetString());
        Assert.Equal("DESKTOP", body.RootElement.GetProperty("device_name").GetString());
        Assert.Equal("windows", body.RootElement.GetProperty("platform").GetString());
    }

    [Fact]
    public async Task Expiring_access_token_is_refreshed_and_rotated_tokens_are_persisted()
    {
        var path = NewPath();
        try
        {
            var store = new PersonalHubCredentialStore(path);
            await store.SaveAsync(new PersonalHubCredentials("https://hub.example.com", "expired",
                "refresh-old", DateTimeOffset.UtcNow.AddSeconds(-30), "device-1", "session-1"));
            var handler = new QueueHandler(_ => Json(HttpStatusCode.OK, """
                {"access_token":"access-2","refresh_token":"refresh-2","token_type":"bearer",
                 "expires_in":900,"refresh_expires_in":2592000,"session_id":"session-2"}
                """));
            var refreshed = await store.LoadFreshAsync(refreshHandler: handler);
            Assert.Equal("access-2", refreshed!.AccessToken);
            Assert.Equal("refresh-2", refreshed.RefreshToken);
            Assert.Equal("session-2", refreshed.SessionId);
            Assert.Equal("/v1/identity/token/refresh", handler.Path);
            using var body = JsonDocument.Parse(handler.Body!);
            Assert.Equal("refresh-old", body.RootElement.GetProperty("refresh_token").GetString());
            var persisted = await store.LoadAsync();
            Assert.Equal("access-2", persisted!.AccessToken);
            Assert.Equal("refresh-2", persisted.RefreshToken);
        }
        finally { DeleteFiles(path); }
    }

    [Fact]
    public async Task Connection_check_calls_authenticated_daybell_endpoint()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        using var client = new PersonalHubClient(new PersonalHubCredentials("https://hub.example.com", "test-token"), handler);
        await client.TestConnectionAsync();
        Assert.Equal("https://hub.example.com/v1/daybell/meetings?include_deleted=true", handler.RequestUri);
        Assert.Equal("Bearer", handler.AuthorizationScheme);
        Assert.Equal("test-token", handler.AuthorizationParameter);
    }

    [Fact]
    public async Task Connection_check_explains_missing_scope()
    {
        var handler = new RecordingHandler(HttpStatusCode.Forbidden);
        using var client = new PersonalHubClient(new PersonalHubCredentials("https://hub.example.com", "test-token"), handler);
        var exception = await Assert.ThrowsAsync<PersonalHubConnectionException>(() => client.TestConnectionAsync());
        Assert.Contains("daybell:read", exception.Message);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string content) =>
        new(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"daybell-credentials-{Guid.NewGuid():N}.bin");
    private static void DeleteFiles(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
    }

    private sealed class QueueHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public string? Method { get; private set; }
        public string? Path { get; private set; }
        public string? Body { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method.Method;
            Path = request.RequestUri!.AbsolutePath;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return respond(request);
        }
    }

    private sealed class RecordingHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        public string? RequestUri { get; private set; }
        public string? AuthorizationScheme { get; private set; }
        public string? AuthorizationParameter { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri?.ToString();
            AuthorizationScheme = request.Headers.Authorization?.Scheme;
            AuthorizationParameter = request.Headers.Authorization?.Parameter;
            return Task.FromResult(new HttpResponseMessage(statusCode));
        }
    }
}
