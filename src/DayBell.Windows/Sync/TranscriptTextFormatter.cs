using System.Text;

namespace DayBell.Windows.Sync;

public static class TranscriptTextFormatter
{
    public static string Format(string fullText, IReadOnlyList<PersonalHubTranscriptSegmentDto> segments)
    {
        if (segments.Count == 0) return fullText;

        var turns = new List<(Guid? SpeakerId, string? SpeakerName, StringBuilder Text)>();
        foreach (var segment in segments.OrderBy(x => x.Sequence))
        {
            var text = segment.Text?.Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;
            var sameSpeaker = turns.Count > 0 &&
                turns[^1].SpeakerId == segment.SpeakerId &&
                string.Equals(turns[^1].SpeakerName, segment.SpeakerName, StringComparison.Ordinal);
            if (!sameSpeaker)
                turns.Add((segment.SpeakerId, segment.SpeakerName, new StringBuilder()));

            var output = turns[^1].Text;
            if (output.Length > 0 && !char.IsPunctuation(text[0]) && !char.IsWhiteSpace(text[0]))
                output.Append(' ');
            output.Append(text);
        }

        if (turns.Count == 0) return fullText;
        return string.Join(Environment.NewLine, turns.Select(turn =>
            string.IsNullOrWhiteSpace(turn.SpeakerName)
                ? turn.Text.ToString()
                : $"{turn.SpeakerName}: {turn.Text}"));
    }
}
