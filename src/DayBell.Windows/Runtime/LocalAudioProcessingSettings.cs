using System.Text.Json;

namespace DayBell.Windows.Runtime;

public sealed record LocalAudioProcessingSettings(
    bool Enabled,
    string? PythonExecutable = null)
{
    public static LocalAudioProcessingSettings Default { get; } = new(false);
}

public sealed class LocalAudioProcessingSettingsStore
{
    private readonly string _path;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public LocalAudioProcessingSettingsStore(string? path = null)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell");
        _path = path ?? Path.Combine(root, "local-audio.settings.json");
    }

    public async Task<LocalAudioProcessingSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path)) return LocalAudioProcessingSettings.Default;
        await using var stream = File.OpenRead(_path);
        return await JsonSerializer.DeserializeAsync<LocalAudioProcessingSettings>(
            stream, JsonOptions, cancellationToken) ?? LocalAudioProcessingSettings.Default;
    }

    public async Task SaveAsync(LocalAudioProcessingSettings settings, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temporary = _path + ".tmp";
        await using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        File.Move(temporary, _path, true);
    }
}

public sealed record LocalAudioRuntimeHealth(
    string ProtocolVersion,
    string RuntimeVersion,
    string PythonVersion,
    string Platform,
    bool? CudaAvailable,
    string ModelDirectory);

public sealed class LocalAudioRuntimeClient
{
    public const string ProtocolVersion = "1";
    private readonly string _pythonExecutable;
    private readonly string _workerPath;

    public LocalAudioRuntimeClient(string? pythonExecutable = null, string? workerPath = null)
    {
        var dataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell");
        _pythonExecutable = pythonExecutable ?? Path.Combine(dataRoot, "runtime", "python.exe");
        _workerPath = workerPath ?? Path.Combine(AppContext.BaseDirectory, "runtime", "local_audio_worker.py");
    }

    public async Task<LocalAudioRuntimeHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_pythonExecutable))
            throw new FileNotFoundException(
                "Изолированный Python runtime DayBell ещё не установлен.", _pythonExecutable);
        if (!File.Exists(_workerPath))
            throw new FileNotFoundException("Файл локального audio worker не найден.", _workerPath);

        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = _pythonExecutable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_workerPath)!
        };
        startInfo.ArgumentList.Add(_workerPath);
        startInfo.ArgumentList.Add("--stdio");

        using var process = new System.Diagnostics.Process { StartInfo = startInfo };
        if (!process.Start()) throw new InvalidOperationException("Не удалось запустить локальный audio runtime.");

        try
        {
            await process.StandardInput.WriteLineAsync(
                JsonSerializer.Serialize(new { id = Guid.NewGuid().ToString("N"), protocol_version = ProtocolVersion, method = "health" }));
            await process.StandardInput.FlushAsync();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
            if (string.IsNullOrWhiteSpace(line))
            {
                var error = await process.StandardError.ReadToEndAsync(timeout.Token);
                throw new InvalidOperationException($"Локальный runtime не вернул health-ответ. {error}".Trim());
            }

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var errorElement))
                throw new InvalidOperationException(errorElement.GetString() ?? "Ошибка локального runtime.");
            var result = root.GetProperty("result");
            if (result.GetProperty("protocol_version").GetString() != ProtocolVersion)
                throw new InvalidOperationException("Версия протокола локального runtime несовместима.");
            return new LocalAudioRuntimeHealth(
                result.GetProperty("protocol_version").GetString()!,
                result.GetProperty("runtime_version").GetString()!,
                result.GetProperty("python_version").GetString()!,
                result.GetProperty("platform").GetString()!,
                result.GetProperty("cuda_available").ValueKind switch\n                {\n                    JsonValueKind.True => true,\n                    JsonValueKind.False => false,\n                    _ => null\n                },
                result.GetProperty("model_directory").GetString()!);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }
}
