using DayBell.Windows.Sync;

namespace DayBell.Core.Tests;

public sealed class TranscriptTextFormatterTests
{
    [Fact]
    public void MergesAdjacentSegmentsAndPrintsSpeakerOnlyWhenTurnChanges()
    {
        var segments = new[]
        {
            new PersonalHubTranscriptSegmentDto(0, 0, 1, "Hello", Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "Alice"),
            new PersonalHubTranscriptSegmentDto(1, 1, 2, "there.", Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "Alice"),
            new PersonalHubTranscriptSegmentDto(2, 2, 3, "Good morning.", Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"), "Bob"),
            new PersonalHubTranscriptSegmentDto(3, 3, 4, "How are you?", Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"), "Alice"),
        };

        var result = TranscriptTextFormatter.Format("", segments);

        Assert.Equal($"Alice: Hello there.{Environment.NewLine}Bob: Good morning.{Environment.NewLine}Alice: How are you?", result);
        Assert.DoesNotContain("Часть", result);
        Assert.DoesNotContain("00:", result);
    }

    [Fact]
    public void ReturnsFullTextWhenNoSegmentsExist()
    {
        Assert.Equal("Original transcript", TranscriptTextFormatter.Format("Original transcript", []));
    }
}
