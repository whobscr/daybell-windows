using System.Net;
using System.Text;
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
            await store.SaveAsync(new PersonalHubCredentials("https://hub.example.com/", "long-lived-token"));
            var encrypted = await File.ReadAllBytesAsync(path);
            Assert.DoesNotContain("long-lived-token", Encoding.UTF8.GetString(encrypted));
            var actual = await store.LoadAsync();
            Assert.Equal("https://hub.example.com", actual?.BaseUrl);
            Assert.Equal("long-lived-token", actual?.Token);
            store.Delete();
            Assert.Null(await store.LoadAsync());
        }
        finally { DeleteFiles(path); }
    }

    [Fact]
    public async Task LoadFresh_returns_the_same_long_lived_token_without_network_calls()
    {
        var path = NewPath();
        try
        {
            var store = new PersonalHubCredentialStore(path);
            await store.SaveAsync(new PersonalHubCredentials("https://hub.example.com", "long-lived-token"));
            var loaded = await store.LoadFreshAsync();
            Assert.Equal("long-lived-token", loaded?.Token);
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
        Assert.Contains("ai:read", exception.Message);
        Assert.Contains("долгоживущий токен", exception.Message);
        Assert.DoesNotContain("pairing code", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static string NewPath() => Path.Combine(Path.GetTempPath(), $"daybell-credentials-{Guid.NewGuid():N}.bin");
    private static void DeleteFiles(string path)
    {
        if (File.Exists(path)) File.Delete(path);
        if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp");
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
