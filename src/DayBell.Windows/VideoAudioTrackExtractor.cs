using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using SelectionMode = System.Windows.Controls.SelectionMode;
using Thickness = System.Windows.Thickness;

namespace DayBell.Windows;

internal sealed record VideoAudioTrack(
    int AudioOrdinal,
    int StreamIndex,
    string Codec,
    int Channels,
    int SampleRate,
    string? Language,
    string? Title)
{
    public string DisplayName
    {
        get
        {
            var details = new List<string> { $"аудиодорожка #{AudioOrdinal}", Codec };
            if (Channels > 0) details.Add($"{Channels} канал.");
            if (SampleRate > 0) details.Add($"{SampleRate / 1000d:0.#} кГц");
            if (!string.IsNullOrWhiteSpace(Language)) details.Add(Language);
            if (!string.IsNullOrWhiteSpace(Title)) details.Add(Title);
            return string.Join(" · ", details);
        }
    }
}

internal static class VideoAudioTrackExtractor
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".mkv", ".mp4", ".mov", ".webm", ".avi", ".wmv", ".m4v", ".ts" };

    public static bool IsVideoFile(string path) => VideoExtensions.Contains(Path.GetExtension(path));

    public static async Task<IReadOnlyList<VideoAudioTrack>> GetAudioTracksAsync(string videoPath)
    {
        var ffprobe = ResolveTool("ffprobe");
        var startInfo = CreateProcessStartInfo(ffprobe);
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-select_streams");
        startInfo.ArgumentList.Add("a");
        startInfo.ArgumentList.Add("-show_entries");
        startInfo.ArgumentList.Add("stream=index,codec_name,channels,sample_rate:stream_tags=language,title");
        startInfo.ArgumentList.Add("-of");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add(videoPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить ffprobe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Не удалось прочитать аудиодорожки видео: {stderr.Trim()}");

        using var document = JsonDocument.Parse(stdout);
        if (!document.RootElement.TryGetProperty("streams", out var streams))
            return [];

        var result = new List<VideoAudioTrack>();
        var audioOrdinal = 0;
        foreach (var stream in streams.EnumerateArray())
        {
            audioOrdinal++;
            var tags = stream.TryGetProperty("tags", out var tagsElement) ? tagsElement : default;
            result.Add(new VideoAudioTrack(
                audioOrdinal,
                stream.TryGetProperty("index", out var index) ? index.GetInt32() : -1,
                GetString(stream, "codec_name") ?? "unknown",
                GetInt(stream, "channels"),
                int.TryParse(GetString(stream, "sample_rate"), out var sampleRate) ? sampleRate : 0,
                GetString(tags, "language"),
                GetString(tags, "title")));
        }
        return result.Where(x => x.StreamIndex >= 0).ToArray();
    }

    public static async Task<string> ExtractAndMixAsync(
        string videoPath, IReadOnlyList<VideoAudioTrack> selectedTracks)
    {
        if (selectedTracks.Count == 0)
            throw new ArgumentException("Выберите хотя бы одну аудиодорожку.", nameof(selectedTracks));

        var ffmpeg = ResolveTool("ffmpeg");
        var outputPath = Path.Combine(Path.GetTempPath(), $"daybell-audio-{Guid.NewGuid():N}.wav");
        var startInfo = CreateProcessStartInfo(ffmpeg);
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add("error");
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(videoPath);

        var filters = new List<string>();
        var mixInputs = new System.Text.StringBuilder();
        for (var i = 0; i < selectedTracks.Count; i++)
        {
            var label = $"a{i}";
            filters.Add($"[0:{selectedTracks[i].StreamIndex}]aresample=16000:async=1:first_pts=0[{label}]");
            mixInputs.Append($"[{label}]");
        }
        filters.Add($"{mixInputs}amix=inputs={selectedTracks.Count}:duration=longest:dropout_transition=2:normalize=0[out]");

        startInfo.ArgumentList.Add("-filter_complex");
        startInfo.ArgumentList.Add(string.Join(";", filters));
        startInfo.ArgumentList.Add("-map");
        startInfo.ArgumentList.Add("[out]");
        startInfo.ArgumentList.Add("-vn");
        startInfo.ArgumentList.Add("-ac");
        startInfo.ArgumentList.Add("1");
        startInfo.ArgumentList.Add("-c:a");
        startInfo.ArgumentList.Add("pcm_s16le");
        startInfo.ArgumentList.Add(outputPath);

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить FFmpeg.");
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var stderr = await stderrTask;
            if (process.ExitCode != 0 || !File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                throw new InvalidOperationException($"Не удалось извлечь аудио из видео: {stderr.Trim()}");
            return outputPath;
        }
        catch
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            throw;
        }
    }

    private static string ResolveTool(string tool)
    {
        var executableName = tool + ".exe";
        var configured = Environment.GetEnvironmentVariable("DAYBELL_FFMPEG_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var candidate = Directory.Exists(configured)
                ? Path.Combine(configured, executableName)
                : configured;
            if (Directory.Exists(configured) && File.Exists(candidate))
                return candidate;
            if (File.Exists(configured))
            {
                var configuredDirectory = Path.GetDirectoryName(configured)!;
                var configuredName = Path.GetFileName(configured);
                if (configuredName.Equals(executableName, StringComparison.OrdinalIgnoreCase))
                    return configured;
                if (configuredName.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(Path.Combine(configuredDirectory, executableName)))
                    return Path.Combine(configuredDirectory, executableName);
            }
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory.Trim('"'), executableName);
            if (File.Exists(candidate)) return candidate;
        }

        throw new FileNotFoundException(
            "Для обработки видео нужен FFmpeg. Установите FFmpeg и добавьте папку bin в PATH " +
            "или задайте DAYBELL_FFMPEG_PATH (путь к ffmpeg.exe либо папке bin).");
    }

    private static ProcessStartInfo CreateProcessStartInfo(string executable) => new()
    {
        FileName = executable,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };

    private static string? GetString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int GetInt(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(property, out var value) &&
        value.TryGetInt32(out var result) ? result : 0;
}

internal sealed class VideoAudioTrackSelectorWindow : Window
{
    private readonly System.Windows.Controls.ListBox _tracksList;
    public IReadOnlyList<VideoAudioTrack> SelectedTracks { get; private set; } = [];

    public VideoAudioTrackSelectorWindow(string videoPath, IReadOnlyList<VideoAudioTrack> tracks)
    {
        Title = "Аудиодорожки видео";
        Width = 560;
        Height = 390;
        MinWidth = 440;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        Background = System.Windows.Media.Brushes.White;

        var layout = new DockPanel { Margin = new Thickness(18) };
        var description = new TextBlock
        {
            Text = $"Выберите одну или несколько аудиодорожек из «{Path.GetFileName(videoPath)}». Выбранные дорожки будут сведены в один аудиофайл; видеоряд на сервер не отправляется.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        DockPanel.SetDock(description, Dock.Top);
        layout.Children.Add(description);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0)
        };
        var cancel = new Button { Content = "Отмена", MinWidth = 90, Padding = new Thickness(12, 6), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var accept = new Button { Content = "Использовать аудио", MinWidth = 140, Padding = new Thickness(12, 6), IsDefault = true };
        accept.Click += (_, _) =>
        {
            var selected = _tracksList.SelectedItems.Cast<VideoAudioTrack>().ToArray();
            if (selected.Length == 0)
            {
                System.Windows.MessageBox.Show(this, "Выберите хотя бы одну аудиодорожку.", "Аудиодорожки", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            SelectedTracks = selected;
            DialogResult = true;
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);

        _tracksList = new System.Windows.Controls.ListBox
        {
            ItemsSource = tracks,
            SelectionMode = SelectionMode.Extended,
            DisplayMemberPath = nameof(VideoAudioTrack.DisplayName)
        };
        if (tracks.Count == 1) _tracksList.SelectedIndex = 0;
        layout.Children.Add(_tracksList);
        Content = layout;
    }
}
