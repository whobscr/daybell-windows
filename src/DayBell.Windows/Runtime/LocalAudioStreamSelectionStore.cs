using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DayBell.Windows.Runtime;

/// <summary>Remembers selected audio stream indices for a specific meeting and exact source-file revision.</summary>
public sealed class LocalAudioStreamSelectionStore
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly string _path;

    public LocalAudioStreamSelectionStore(string? path = null)
    {
        _path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell", "audio-stream-selections.json");
    }

    public static string CreateKey(Guid occurrenceId, string sourcePath)
    {
        var file = new FileInfo(Path.GetFullPath(sourcePath));
        var identity = $"{occurrenceId:N}|{file.FullName.ToUpperInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    public async Task<int[]?> LoadAsync(string key, CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(_path)) return null;
            await using var stream = File.OpenRead(_path);
            var values = await JsonSerializer.DeserializeAsync<Dictionary<string, int[]>>(stream, cancellationToken: cancellationToken);
            return values is not null && values.TryGetValue(key, out var selected) ? selected : null;
        }
        finally { Gate.Release(); }
    }

    public async Task SaveAsync(string key, IReadOnlyCollection<int> selected, CancellationToken cancellationToken = default)
    {
        if (selected.Count == 0) throw new ArgumentException("At least one audio stream must be selected.", nameof(selected));
        await Gate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            Dictionary<string, int[]> values;
            if (File.Exists(_path))
            {
                await using var input = File.OpenRead(_path);
                values = await JsonSerializer.DeserializeAsync<Dictionary<string, int[]>>(input, cancellationToken: cancellationToken) ?? [];
            }
            else values = [];
            values[key] = selected.Distinct().Order().ToArray();
            var temporary = _path + ".tmp";
            await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(output, values, new JsonSerializerOptions { WriteIndented = true }, cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
            File.Move(temporary, _path, true);
        }
        finally { Gate.Release(); }
    }
}
