using System.Net;
using System.Text;
using DayBell.Windows.Sync;

namespace DayBell.Core.Tests;

public sealed class MeetingTypeApiTests
{
    [Fact]
    public async Task Client_reads_types_and_calendar_settings()
    {
        var handler = new ApiHandler();
        using var client = new PersonalHubClient(
            new PersonalHubCredentials("https://hub.example.com", "test-token"), handler);
        var types = await client.GetMeetingTypesAsync();
        var settings = await client.GetCalendarSettingsAsync();
        Assert.Equal("Работа", Assert.Single(types).Name);
        Assert.Equal(4, types[0].Revision);
        Assert.True(settings.RequireMeetingType);
        Assert.Equal(2, settings.Revision);
        Assert.Equal(new[]
        {
            "https://hub.example.com/v1/daybell/meeting-types",
            "https://hub.example.com/v1/daybell/settings"
        }, handler.Requests);
    }

    [Fact]
    public async Task Client_sends_revision_and_mutation_id_for_type_update_and_settings()
    {
        var handler = new ApiHandler();
        using var client = new PersonalHubClient(
            new PersonalHubCredentials("https://hub.example.com", "test-token"), handler);
        var mutationId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");
        var typeId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        await client.UpdateMeetingTypeAsync(typeId, "Работа", "#5267C8", 4, mutationId);
        await client.UpdateCalendarSettingsAsync(false, 2, mutationId);
        Assert.Contains("\"expected_revision\":4", handler.Bodies[0]);
        Assert.Contains("\"mutation_id\":\"cccccccc-cccc-cccc-cccc-cccccccccccc\"", handler.Bodies[0]);
        Assert.Contains("\"require_meeting_type\":false", handler.Bodies[1]);
        Assert.Contains("\"expected_revision\":2", handler.Bodies[1]);
    }

    private sealed class ApiHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var json = request.RequestUri.AbsolutePath.EndsWith("/meeting-types", StringComparison.Ordinal)
                ? """[{"id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","name":"Работа","color":"#5267C8","revision":4,"deleted_at":null,"updated_at":"2026-11-30T10:00:00+00:00"}]"""
                : """{"require_meeting_type":true,"revision":2,"updated_at":"2026-11-30T10:00:00+00:00"}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
