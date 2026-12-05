using System.IO;

namespace DayBell.Windows.Runtime;

/// <summary>
/// Persists user preferences that belong to the live transcription window.
/// </summary>
public sealed class LiveTranscriptionPreferencesStore
{
    private readonly string _echoCancellationPath;

    public LiveTranscriptionPreferencesStore(string? path = null)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell");
        _echoCancellationPath = path ?? Path.Combine(root, "live-transcription", "echo-cancellation.txt");
    }

    public bool LoadEchoCancellationEnabled()
    {
        return File.Exists(_echoCancellationPath) &&
            File.ReadAllText(_echoCancellationPath).Trim() == "1";
    }

    public void SaveEchoCancellationEnabled(bool enabled)
    {
        var directory = Path.GetDirectoryName(_echoCancellationPath)!;
        Directory.CreateDirectory(directory);
        File.WriteAllText(_echoCancellationPath, enabled ? "1" : "0");
    }
}
