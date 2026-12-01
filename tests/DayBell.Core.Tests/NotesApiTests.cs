using System.Net;
using System.Text;
using DayBell.Windows.Sync;

namespace DayBell.Core.Tests;

public sealed class NotesApiTests
{
    [Fact]
    public async Task Client_reads_notes_for_all_notes_and_specific_occurrence()
    {
        var handler = new NotesApiHandler();
        using var client = new PersonalHubClient(
            new PersonalHubCredentials("https://hub.example.com", "test-token"), handler);
        var all = await client.GetNotesAsync();
        var linked = await client.GetNotesAsync(Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"));
        Assert.Equal("Meeting minutes", Assert.Single(all).Title);
        Assert.Equal("Decision", Assert.Single(linked).Title);
        Assert.Equal(new[]
        {
            "https://hub.example.com/v1/notes/",
            "https://hub.example.com/v1/notes/?occurrence_id=bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"
        }, handler.Requests);
    }

    [Fact]
    public async Task Client_sends_note_revision_mutation_and_link_contracts()
    {
        var handler = new NotesApiHandler();
        using var client = new PersonalHubClient(
            new PersonalHubCredentials("https://hub.example.com", "test-token"), handler);
        var noteId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var occurrenceId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var mutationId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

        await client.CreateNoteAsync("Minutes", "# Decisions", "manual", mutationId);
        await client.UpdateNoteAsync(noteId, "Minutes v2", "Updated", 3, mutationId);
        var link = await client.LinkNoteToMeetingAsync(noteId, occurrenceId, mutationId);
        Assert.Equal(noteId, link.NoteId);
        Assert.Equal(occurrenceId, link.OccurrenceId);
        await client.UnlinkNoteFromMeetingAsync(noteId, occurrenceId, mutationId);
        await client.DeleteNoteAsync(noteId, 4, mutationId);

        Assert.Contains("\"mutation_id\":\"cccccccc-cccc-cccc-cccc-cccccccccccc\"", handler.Bodies[0]);
        Assert.Contains("\"content_markdown\":\"# Decisions\"", handler.Bodies[0]);
        Assert.Contains("\"expected_revision\":3", handler.Bodies[1]);
        Assert.Contains("\"role\":\"meeting-note\"", handler.Bodies[2]);
        Assert.Contains("/v1/notes/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa/meetings/bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", handler.Requests[2]);
        Assert.Contains("mutation_id=cccccccc-cccc-cccc-cccc-cccccccccccc", handler.Requests[3]);
        Assert.Contains("expected_revision=4", handler.Requests[4]);
    }

    private sealed class NotesApiHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var json = request.Method == HttpMethod.Get
                ? request.RequestUri.Query.Contains("occurrence_id=", StringComparison.Ordinal)
                    ? """[{"id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","title":"Decision","content_markdown":"- Ship","source":"manual","revision":2,"meeting_ids":["bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"],"created_at":null,"updated_at":null,"deleted_at":null}]"""
                    : """[{"id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","title":"Meeting minutes","content_markdown":"# Minutes","source":"manual","revision":3,"meeting_ids":[],"created_at":null,"updated_at":null,"deleted_at":null}]"""
                : request.Method == HttpMethod.Put
                    ? """{"note_id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","occurrence_id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb","relation_metadata":{"role":"meeting-note"},"created_at":null}"""
                    : request.Method == HttpMethod.Delete
                        ? """{"deleted":true}"""
                        : """{"id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","title":"Meeting minutes","content_markdown":"# Minutes","source":"manual","revision":4,"meeting_ids":["bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"],"created_at":null,"updated_at":null,"deleted_at":null}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
