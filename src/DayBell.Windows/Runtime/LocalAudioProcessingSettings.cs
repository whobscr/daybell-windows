using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DayBell.Windows.Sync;

namespace DayBell.Windows.Runtime;

public sealed record LocalAudioProcessingSettings(
    bool Enabled,
    string? PythonExecutable = null)
{
    // Per-stage routing is persisted independently of the local-processing opt-in.
    // Stage adapters consume these values as they are connected to the sidecar pipeline.
    // Live stages are independent from the final local/server route.
    // Defaults preserve legacy behavior: live processing was previously tied to Enabled.
    public bool LiveAsrEnabled { get; init; }
    public bool LiveDiarizationEnabled { get; init; }
    public bool FinalAsrEnabled { get; init; } = true;
    public bool FinalDiarizationEnabled { get; init; } = true;
    public bool SpeakerEmbeddingEnabled { get; init; } = true;

    public string LiveAsrModel { get; init; } = "sherpa-onnx-streaming-t-one-russian-2025-09-08";
    public string LiveAsrDevice { get; init; } = "cpu";
    public string FinalAsrModel { get; init; } = "faster-whisper-large-v3-turbo";
    public string FinalAsrDevice { get; init; } = "auto";
    public string DiarizationModel { get; init; } = "pyannote-speaker-diarization-community-1";
    public string DiarizationDevice { get; init; } = "auto";
    public string SpeakerEmbeddingModel { get; init; } = "speechbrain-spkrec-ecapa-voxceleb";
    public string SpeakerEmbeddingDevice { get; init; } = "cpu";
    public int CpuThreads { get; init; } = Math.Max(1, Environment.ProcessorCount / 2);
    public int GpuMemoryReservePercent { get; init; } = 5;
    public int WhisperBatchSize { get; init; } = 1;
    public int MaxConcurrentModels { get; init; } = 1;
    public int WhisperBeamSize { get; init; } = 5;
    public int WhisperWorkers { get; init; } = 1;
    public string WhisperComputeType { get; init; } = "int8_float16";
    public bool AllowCpuFallback { get; init; } = true;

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
        var json = await File.ReadAllTextAsync(_path, cancellationToken);
        var settings = JsonSerializer.Deserialize<LocalAudioProcessingSettings>(json, JsonOptions)
            ?? LocalAudioProcessingSettings.Default;

        // Older settings tied live processing to the master local-processing switch.
        // Preserve that behavior on upgrade while allowing new users to configure each stage.
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (!root.TryGetProperty(nameof(LocalAudioProcessingSettings.LiveAsrEnabled), out _))
                settings = settings with { LiveAsrEnabled = settings.Enabled };
            if (!root.TryGetProperty(nameof(LocalAudioProcessingSettings.LiveDiarizationEnabled), out _))
                settings = settings with { LiveDiarizationEnabled = settings.Enabled };
        }
        return settings;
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

public sealed record LocalAudioModelStatus(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("installed")] bool Installed,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("files")] Dictionary<string, LocalAudioModelFile> Files,
    [property: JsonPropertyName("streaming")] bool Streaming,
    [property: JsonPropertyName("language")] string Language,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("sample_rate_hz")] int SampleRateHz);
public sealed record LocalAudioModelFile([property: JsonPropertyName("size_bytes")] long SizeBytes);
public sealed record LocalAudioManagedModelStatus(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("repository")] string Repository,
    [property: JsonPropertyName("installed")] bool Installed,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("estimated_size_gb")] double EstimatedSizeGb,
    [property: JsonPropertyName("requires_token")] bool RequiresToken,
    [property: JsonPropertyName("language")] string Language,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("compute_type")] string ComputeType);
public sealed record LocalAudioGpuDiagnostics(
    bool NvidiaSmi, string? GpuName, string? DriverVersion,
    bool? TorchCudaAvailable, string? TorchVersion, string? CudaRuntimeVersion);

public sealed record LocalAudioGpuResourceStatus(
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("total_vram_mb")] int? TotalVramMb,
    [property: JsonPropertyName("free_vram_mb")] int? FreeVramMb,
    [property: JsonPropertyName("used_vram_mb")] int? UsedVramMb,
    [property: JsonPropertyName("cuda_version")] string? CudaVersion,
    [property: JsonPropertyName("error")] string? Error);

public sealed record LocalAudioGpuPlan(
    [property: JsonPropertyName("device")] string Device,
    [property: JsonPropertyName("model_role")] string ModelRole,
    [property: JsonPropertyName("estimated_vram_mb")] int EstimatedVramMb,
    [property: JsonPropertyName("available_budget_mb")] int AvailableBudgetMb,
    [property: JsonPropertyName("reason")] string Reason);

public sealed record LocalAudioWhisperModelStatus(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("repository")] string Repository,
    [property: JsonPropertyName("installed")] bool Installed,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("language")] string Language,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("compute_type")] string ComputeType);

public sealed record LocalAudioMlEnvironmentStatus(
    [property: JsonPropertyName("installed")] bool Installed,
    [property: JsonPropertyName("python_executable")] string PythonExecutable,
    [property: JsonPropertyName("versions")] Dictionary<string, string>? Versions,
    [property: JsonPropertyName("cuda_available")] bool? CudaAvailable,
    [property: JsonPropertyName("torch_version")] string? TorchVersion,
    [property: JsonPropertyName("error")] JsonElement? Error);

public sealed record LocalAudioStreamInfo(
    [property: JsonPropertyName("stream_index")] int StreamIndex,
    [property: JsonPropertyName("codec")] string Codec,
    [property: JsonPropertyName("sample_rate_hz")] int SampleRateHz,
    [property: JsonPropertyName("channels")] int Channels,
    [property: JsonPropertyName("channel_layout")] string ChannelLayout,
    [property: JsonPropertyName("duration_seconds")] double? DurationSeconds,
    [property: JsonPropertyName("start_seconds")] double? StartSeconds,
    [property: JsonPropertyName("language")] string? Language,
    [property: JsonPropertyName("title")] string? Title,
    [property: JsonPropertyName("default")] bool IsDefault);

public sealed record LocalAudioStreamInspection(
    [property: JsonPropertyName("streams")] IReadOnlyList<LocalAudioStreamInfo> Streams,
    [property: JsonPropertyName("default_stream_index")] int DefaultStreamIndex);

public sealed class LocalAudioRuntimeClient
{
    public const string ProtocolVersion = "1";
    public const string RussianStreamingModelId = "sherpa-onnx-streaming-t-one-russian-2025-09-08";
    private readonly string _pythonExecutable;
    private readonly string _workerPath;

    public LocalAudioRuntimeClient(string? pythonExecutable = null, string? workerPath = null)
    {
        var dataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell");
        _pythonExecutable = pythonExecutable ?? Path.Combine(dataRoot, "runtime", "python311", "python.exe");
        _workerPath = workerPath ?? Path.Combine(AppContext.BaseDirectory, "runtime", "local_audio_worker.py");
    }

    public async Task<LocalAudioRuntimeHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        var result = await InvokeAsync("health", cancellationToken: cancellationToken);
        if (result.GetProperty("protocol_version").GetString() != ProtocolVersion)
            throw new InvalidOperationException("Версия протокола локального runtime несовместима.");
        return new LocalAudioRuntimeHealth(
            result.GetProperty("protocol_version").GetString()!,
            result.GetProperty("runtime_version").GetString()!,
            result.GetProperty("python_version").GetString()!,
            result.GetProperty("platform").GetString()!,
            result.GetProperty("cuda_available").ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            },
            result.GetProperty("model_directory").GetString()!);
    }

    public async Task<LocalAudioGpuDiagnostics> GetGpuDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        var gpu = await InvokeAsync("gpu.diagnostics", cancellationToken: cancellationToken);
        return new LocalAudioGpuDiagnostics(
            gpu.GetProperty("nvidia_smi").GetBoolean(),
            gpu.GetProperty("gpu_name").ValueKind == JsonValueKind.Null ? null : gpu.GetProperty("gpu_name").GetString(),
            gpu.GetProperty("driver_version").ValueKind == JsonValueKind.Null ? null : gpu.GetProperty("driver_version").GetString(),
            gpu.GetProperty("torch_cuda_available").ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            },
            gpu.GetProperty("torch_version").ValueKind == JsonValueKind.Null ? null : gpu.GetProperty("torch_version").GetString(),
            gpu.GetProperty("cuda_runtime_version").ValueKind == JsonValueKind.Null ? null : gpu.GetProperty("cuda_runtime_version").GetString());
    }

    public async Task<IReadOnlyList<LocalAudioModelStatus>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var result = await InvokeAsync("models.list", cancellationToken: cancellationToken);
        return JsonSerializer.Deserialize<List<LocalAudioModelStatus>>(result.GetProperty("models").GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? [];
    }

    public async Task<IReadOnlyList<LocalAudioManagedModelStatus>> ListManagedModelsAsync(CancellationToken cancellationToken = default)
    {
        var result = await InvokeAsync("models.catalog", cancellationToken: cancellationToken);
        return JsonSerializer.Deserialize<List<LocalAudioManagedModelStatus>>(result.GetProperty("models").GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
    }

    public async Task<LocalAudioManagedModelStatus> InstallManagedModelAsync(
        string modelId, string? hfToken = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            throw new ArgumentException("Model id is required.", nameof(modelId));
        var result = await InvokeAsync("models.install", new { model_id = modelId, hf_token = hfToken },
            cancellationToken, operationTimeout: TimeSpan.FromMinutes(90));
        return JsonSerializer.Deserialize<LocalAudioManagedModelStatus>(result.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Runtime вернул пустой статус модели.");
    }

    public async Task RemoveManagedModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelId))
            throw new ArgumentException("Model id is required.", nameof(modelId));
        await InvokeAsync("models.remove", new { model_id = modelId }, cancellationToken);
    }

    public async Task<LocalAudioModelStatus> InstallRussianStreamingModelAsync(CancellationToken cancellationToken = default)
    {
        var result = await InvokeAsync("models.install",
            new { model_id = RussianStreamingModelId }, cancellationToken);
        return JsonSerializer.Deserialize<LocalAudioModelStatus>(result.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Runtime вернул пустой статус модели.");
    }

    public async Task RemoveRussianStreamingModelAsync(CancellationToken cancellationToken = default)
    {
        await InvokeAsync("models.remove", new { model_id = RussianStreamingModelId }, cancellationToken);
    }

    public async Task<LocalAudioWhisperModelStatus> GetWhisperModelStatusAsync(
        string modelId = "small", CancellationToken cancellationToken = default)
    {
        var result = await InvokeAsync("whisper.status", new { model_id = modelId }, cancellationToken);
        return JsonSerializer.Deserialize<LocalAudioWhisperModelStatus>(result.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Runtime вернул пустой статус Whisper-модели.");
    }

    public async Task<LocalAudioWhisperModelStatus> InstallWhisperModelAsync(
        string modelId = "small", CancellationToken cancellationToken = default)
    {
        var result = await InvokeAsync("whisper.install", new { model_id = modelId },
            cancellationToken, operationTimeout: TimeSpan.FromMinutes(90));
        return JsonSerializer.Deserialize<LocalAudioWhisperModelStatus>(result.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Runtime вернул пустой результат установки Whisper.");
    }

    public async Task RemoveWhisperModelAsync(
        string modelId = "small", CancellationToken cancellationToken = default)
    {
        await InvokeAsync("whisper.remove", new { model_id = modelId }, cancellationToken);
    }

    public async Task<LocalAudioStreamInspection> InspectAudioStreamsAsync(
        string sourcePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException("Путь к записи обязателен.", nameof(sourcePath));
        var result = await InvokeAsync("audio.inspect", new { source_path = sourcePath }, cancellationToken);
        return JsonSerializer.Deserialize<LocalAudioStreamInspection>(result.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Runtime не вернул список аудиодорожек.");
    }

    public async Task<JsonElement> TranscribeLocalAsync(
        string sourcePath,
        string modelId = "small", string language = "ru",
        bool wordTimestamps = true, CancellationToken cancellationToken = default,
        IReadOnlyList<int>? streamIndices = null,
        string finalAsrDevice = "auto", string diarizationDevice = "auto",
        string speakerEmbeddingDevice = "cpu", string computeType = "int8_float16",
        int cpuThreads = 0, bool allowCpuFallback = true, int gpuMemoryReservePercent = 5,
        int whisperBatchSize = 1, string diarizationModelId = "pyannote-speaker-diarization-community-1",
        string speakerEmbeddingModelId = "speechbrain-spkrec-ecapa-voxceleb",
        int whisperBeamSize = 5, int whisperWorkers = 1,
        bool finalDiarizationEnabled = true, bool speakerEmbeddingEnabled = true)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            throw new ArgumentException("Путь к записи обязателен.", nameof(sourcePath));
        return await InvokeAsync("audio.transcribe",
            new { source_path = sourcePath, model_id = modelId, language,
                  beam_size = whisperBeamSize, whisper_workers = whisperWorkers, word_timestamps = wordTimestamps,
                  stream_indices = streamIndices,
                  final_asr_device = finalAsrDevice, diarization_device = diarizationDevice,
                  speaker_embedding_device = speakerEmbeddingDevice, compute_type = computeType,
                  cpu_threads = cpuThreads, allow_cpu_fallback = allowCpuFallback,
                  gpu_memory_reserve_percent = gpuMemoryReservePercent, batch_size = whisperBatchSize,
                  diarization_model_id = diarizationModelId,
                  speaker_embedding_model_id = speakerEmbeddingModelId,
                  final_diarization_enabled = finalDiarizationEnabled,
                  speaker_embedding_enabled = speakerEmbeddingEnabled },
            cancellationToken, operationTimeout: TimeSpan.FromHours(6));
    }

    public async Task<LocalAudioGpuResourceStatus> GetGpuResourceStatusAsync(CancellationToken cancellationToken = default)
    {
        var result = await InvokeAsync("gpu.status", cancellationToken: cancellationToken);
        return JsonSerializer.Deserialize<LocalAudioGpuResourceStatus>(result.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Runtime вернул пустую диагностику GPU.");
    }

    public async Task<LocalAudioGpuPlan> GetGpuPlanAsync(string modelRole,
        int? requiredVramMb = null, bool allowCpuFallback = true,
        CancellationToken cancellationToken = default)
    {
        var settings = await new LocalAudioProcessingSettingsStore().LoadAsync(cancellationToken);
        var result = await InvokeAsync("gpu.plan",
            new { model_role = modelRole, required_vram_mb = requiredVramMb,
                  prefer_gpu = true, allow_cpu_fallback = allowCpuFallback,
                  gpu_memory_reserve_percent = settings.GpuMemoryReservePercent },
            cancellationToken);
        return JsonSerializer.Deserialize<LocalAudioGpuPlan>(result.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Runtime вернул пустой GPU plan.");
    }

    public async Task<System.Text.Json.JsonElement> GetDependencyProfileStatusAsync(
        string profile, CancellationToken cancellationToken = default)
    {
        if (profile is not ("live" or "asr" or "speaker"))
            throw new ArgumentOutOfRangeException(nameof(profile), "Неизвестный профиль зависимостей.");
        return await InvokeAsync("dependencies.profile.status", new { profile }, cancellationToken,
            pythonExecutableOverride: GetPreferredPythonExecutable(),
            operationTimeout: TimeSpan.FromMinutes(3));
    }

    public async Task<System.Text.Json.JsonElement> GetDependencyProfilesAsync(CancellationToken cancellationToken = default)
    {
        return await InvokeAsync("dependencies.status", cancellationToken: cancellationToken,
            pythonExecutableOverride: GetPreferredPythonExecutable(),
            operationTimeout: TimeSpan.FromMinutes(5));
    }

    public async Task<System.Text.Json.JsonElement> InstallDependencyProfileAsync(
        string profile, CancellationToken cancellationToken = default)
    {
        if (profile is not ("live" or "asr" or "speaker"))
            throw new ArgumentOutOfRangeException(nameof(profile), "Неизвестный профиль зависимостей.");
        return await InvokeAsync("dependencies.install", new { profile }, cancellationToken,
            pythonExecutableOverride: _pythonExecutable, operationTimeout: TimeSpan.FromMinutes(90));
    }

    public async Task RemoveDependencyProfileAsync(string profile, CancellationToken cancellationToken = default)
    {
        if (profile is not ("live" or "asr" or "speaker"))
            throw new ArgumentOutOfRangeException(nameof(profile), "Неизвестный профиль зависимостей.");
        await InvokeAsync("dependencies.remove", new { profile }, cancellationToken,
            pythonExecutableOverride: _pythonExecutable);
    }

    public async Task<LocalAudioMlEnvironmentStatus> GetMlEnvironmentStatusAsync(CancellationToken cancellationToken = default)
    {
        var result = await InvokeAsync("environment.status", cancellationToken: cancellationToken,
            pythonExecutableOverride: GetPreferredPythonExecutable(),
            operationTimeout: TimeSpan.FromMinutes(3));
        return JsonSerializer.Deserialize<LocalAudioMlEnvironmentStatus>(result.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Runtime вернул пустой статус ML-окружения.");
    }

    public async Task<LocalAudioMlEnvironmentStatus> InstallMlEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        var result = await InvokeAsync("environment.install", cancellationToken: cancellationToken,
            pythonExecutableOverride: _pythonExecutable, operationTimeout: TimeSpan.FromMinutes(90));
        return JsonSerializer.Deserialize<LocalAudioMlEnvironmentStatus>(result.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Runtime вернул пустой результат установки ML-окружения.");
    }

    public async Task RemoveMlEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        await InvokeAsync("environment.remove", cancellationToken: cancellationToken,
            pythonExecutableOverride: _pythonExecutable);
    }

    private string GetPreferredPythonExecutable() => _pythonExecutable;

    private async Task<JsonElement> InvokeAsync(
        string method, object? parameters = null, CancellationToken cancellationToken = default,
        string? pythonExecutableOverride = null, TimeSpan? operationTimeout = null)
    {
        var pythonExecutable = pythonExecutableOverride ?? GetPreferredPythonExecutable();
        if (!File.Exists(pythonExecutable))
            throw new FileNotFoundException(
                "Изолированный Python runtime DayBell ещё не установлен.", pythonExecutable);
        if (!File.Exists(_workerPath))
            throw new FileNotFoundException("Файл локального audio worker не найден.", _workerPath);

        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = pythonExecutable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_workerPath)!
        };
        startInfo.ArgumentList.Add(_workerPath);
        startInfo.ArgumentList.Add("--stdio");
        startInfo.StandardOutputEncoding = System.Text.Encoding.UTF8;
        startInfo.StandardErrorEncoding = System.Text.Encoding.UTF8;
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        startInfo.Environment["HF_HOME"] = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "hf-cache");

        using var process = new System.Diagnostics.Process { StartInfo = startInfo };
        if (!process.Start()) throw new InvalidOperationException("Не удалось запустить локальный audio runtime.");
        var timeout = operationTimeout ??
            (method is "models.install" or "environment.install" ? TimeSpan.FromMinutes(90) : TimeSpan.FromSeconds(30));
        try
        {
            var request = JsonSerializer.Serialize(new
            {
                id = Guid.NewGuid().ToString("N"),
                protocol_version = ProtocolVersion,
                method,
                @params = parameters
            });
            await process.StandardInput.WriteLineAsync(request);
            process.StandardInput.Close();

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutSource.Token);
            var line = await process.StandardOutput.ReadLineAsync(timeoutSource.Token);
            if (string.IsNullOrWhiteSpace(line))
            {
                var error = await stderrTask;
                throw new InvalidOperationException($"Локальный runtime не вернул ответ. {error}".Trim());
            }

            await process.WaitForExitAsync(timeoutSource.Token);
            var stderr = await stderrTask;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Локальный runtime завершился с кодом {process.ExitCode}. {stderr}".Trim());

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var errorElement))
                throw new InvalidOperationException(errorElement.GetString() ?? "Ошибка локального runtime.");
            if (!root.TryGetProperty("result", out var result))
                throw new InvalidOperationException("Некорректный ответ локального runtime.");
            return result.Clone();
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Локальный runtime не ответил на команду '{method}' за {timeout}.", exception);
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }
}
