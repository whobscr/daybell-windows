using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DayBell.Windows.Sync;

namespace DayBell.Windows.Runtime;

public sealed record LiveSpeakerUpdate(string SpeakerId, string Label, double StartSeconds, double EndSeconds, double? Similarity, string? Error);
public sealed record LiveFinalSegment(string Text, string SpeakerLabel, double StartSeconds,
    double EndSeconds, string? SpeakerId, double? SpeakerOverlapRatio, double? SpeakerConfidence);
public sealed record LiveSourceTranscriptionUpdate(string SourceId, string PartialText,
    IReadOnlyList<LiveFinalSegment> Finals, string SpeakerLabel = "");
public sealed record LiveTranscriptionUpdate(string PartialText, string FinalText, bool Endpoint,
    IReadOnlyList<LiveSpeakerUpdate> SpeakerUpdates, string SpeakerLabel = "",
    double? FinalStartSeconds = null, double? FinalEndSeconds = null,
    string? DiarizationDiagnosticsJson = null,
    IReadOnlyList<LiveSourceTranscriptionUpdate>? SourceUpdates = null,
    string? DiarizationError = null);

/// <summary>Long-lived JSON-lines connection to the DayBell Python sidecar.</summary>
public sealed class LocalAudioStreamingSession : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _writer;
    private readonly StreamReader _reader;
    private readonly Task<string> _stderrTask;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _sessionId;
    private bool _stopped;
    public string DiarizationStatus { get; private set; } = "не активна";

    private LocalAudioStreamingSession(Process process, string sessionId)
    {
        _process = process;
        _writer = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false), leaveOpen: true);
        _reader = new StreamReader(process.StandardOutput.BaseStream, new UTF8Encoding(false), leaveOpen: true);
        _stderrTask = process.StandardError.ReadToEndAsync();
        _sessionId = sessionId;
    }

    public static async Task<LocalAudioStreamingSession> StartAsync(
        string? pythonExecutable = null, CancellationToken cancellationToken = default,
        bool enableAsr = true, bool enableDiarization = true, bool enableAec = false,
        PersonalHubSpeakerProfileCacheDto? speakerProfileCache = null,
        double initialOffsetSeconds = 0)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell");
        var executable = pythonExecutable ?? Path.Combine(root, "runtime", "python311", "python.exe");
        var worker = Path.Combine(AppContext.BaseDirectory, "runtime", "local_audio_worker.py");
        if (!File.Exists(executable))
            throw new FileNotFoundException("Приватный Python Runtime DayBell не установлен.", executable);
        if (!File.Exists(worker))
            throw new FileNotFoundException("Файл локального audio worker не найден.", worker);

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(worker)!
        };
        startInfo.ArgumentList.Add(worker);
        startInfo.ArgumentList.Add("--stdio");
        startInfo.Environment["HF_HOME"] = Path.Combine(root, "hf-cache");
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить локальный audio runtime.");

        var temporary = new LocalAudioStreamingSession(process, string.Empty);
        try
        {
            var profileCachePayload = speakerProfileCache is null ? null : new
            {
                schema_version = speakerProfileCache.SchemaVersion,
                embedding_contract = new
                {
                    model = speakerProfileCache.EmbeddingContract.Model,
                    model_version = speakerProfileCache.EmbeddingContract.ModelVersion,
                    preprocessing = speakerProfileCache.EmbeddingContract.Preprocessing,
                    sample_rate = speakerProfileCache.EmbeddingContract.SampleRate,
                    channels = speakerProfileCache.EmbeddingContract.Channels,
                    dimension = speakerProfileCache.EmbeddingContract.Dimension,
                    normalization = speakerProfileCache.EmbeddingContract.Normalization
                },
                profiles = speakerProfileCache.Profiles.Select(profile => new
                {
                    id = profile.Id.ToString(),
                    name = profile.Name,
                    sample_count = profile.SampleCount,
                    embedding = profile.Embedding,
                    embedding_model = profile.EmbeddingModel,
                    embedding_model_version = profile.EmbeddingModelVersion,
                    embedding_preprocessing = profile.EmbeddingPreprocessing
                }).ToArray()
            };
            var response = await temporary.SendRequestAsync("live.start",
                new { enable_asr = enableAsr, enable_diarization = enableDiarization,
                    enable_aec = enableAec, speaker_profile_cache = profileCachePayload,
                    initial_offset_seconds = Math.Max(0, initialOffsetSeconds) }, cancellationToken);
            var sessionId = response.GetProperty("session_id").GetString();
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new InvalidDataException("Runtime не вернул идентификатор live-сессии.");
            temporary._sessionId = sessionId;
            var enabled = response.TryGetProperty("diarization_enabled", out var enabledValue)
                && enabledValue.ValueKind == JsonValueKind.True;
            var provider = response.TryGetProperty("diarization_provider", out var providerValue)
                ? providerValue.GetString() ?? "CUDA" : "CUDA";
            var error = response.TryGetProperty("diarization_error", out var errorValue)
                ? errorValue.GetString() : null;
            var identityEnabled = response.TryGetProperty("speaker_identity_enabled", out var identityValue)
                && identityValue.ValueKind == JsonValueKind.True;
            var identityError = response.TryGetProperty("speaker_identity_error", out var identityErrorValue)
                ? identityErrorValue.GetString() : null;
            var profileCount = response.TryGetProperty("speaker_profiles_loaded", out var profileCountValue)
                ? profileCountValue.GetInt32() : 0;
            temporary.DiarizationStatus = !enableDiarization
                ? "DIART отключена в настройках"
                : enabled
                    ? identityEnabled
                        ? $"DIART / CUDA: {provider}; ECAPA: включена; профилей PersonalHub: {profileCount}"
                        : $"DIART / CUDA: {provider}; ECAPA identity недоступна: {identityError ?? "модель ECAPA не установлена"}"
                    : $"DIART недоступна: {error ?? "GPU или модели недоступны"}";
            return temporary;
        }
        catch
        {
            try { if (!process.HasExited) process.Kill(true); } catch { }
            process.Dispose();
            throw;
        }
    }

    public async Task<LiveTranscriptionUpdate> SendAudioAsync(
        LiveAudioFrame frame, bool enableAec = false,
        int sampleRateHz = WasapiLiveAudioCapture.OutputSampleRate,
        CancellationToken cancellationToken = default)
    {
        if (!frame.MicrophoneEnabled && !frame.SystemAudioEnabled)
            return new("", "", false, Array.Empty<LiveSpeakerUpdate>(),
                SourceUpdates: Array.Empty<LiveSourceTranscriptionUpdate>());
        if (enableAec && (!frame.MicrophoneEnabled || !frame.SystemAudioEnabled))
            throw new InvalidOperationException("AEC requires both synchronized live audio sources.");

        var microphoneEncoded = frame.MicrophoneEnabled
            ? Convert.ToBase64String(MemoryMarshal.AsBytes(frame.Microphone.AsSpan()).ToArray())
            : null;
        var systemEncoded = frame.SystemAudioEnabled
            ? Convert.ToBase64String(MemoryMarshal.AsBytes(frame.SystemAudio.AsSpan()).ToArray())
            : null;
        var result = await SendRequestAsync("live.audio",
            new
            {
                session_id = _sessionId,
                sample_rate_hz = sampleRateHz,
                microphone_samples_base64 = microphoneEncoded,
                system_samples_base64 = systemEncoded,
                far_samples_base64 = enableAec ? systemEncoded : null,
                start_sample = frame.CaptureStartSample
            },
            cancellationToken);

        var speakerUpdates = new List<LiveSpeakerUpdate>();
        if (result.TryGetProperty("speaker_updates", out var updates) && updates.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in updates.EnumerateArray())
            {
                speakerUpdates.Add(new LiveSpeakerUpdate(
                    item.TryGetProperty("speaker_id", out var speakerId) ? speakerId.GetString() ?? "" : "",
                    item.TryGetProperty("label", out var label) ? label.GetString() ?? "" : "",
                    item.TryGetProperty("start_seconds", out var start) ? start.GetDouble() : 0,
                    item.TryGetProperty("end_seconds", out var end) ? end.GetDouble() : 0,
                    item.TryGetProperty("similarity", out var similarity) && similarity.ValueKind == JsonValueKind.Number ? similarity.GetDouble() : null,
                    item.TryGetProperty("error", out var error) ? error.GetString() : null));
            }
        }

        var sourceUpdates = new List<LiveSourceTranscriptionUpdate>();
        if (result.TryGetProperty("source_updates", out var sourceArray) && sourceArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var source in sourceArray.EnumerateArray())
            {
                var finals = new List<LiveFinalSegment>();
                if (source.TryGetProperty("finals", out var finalArray) && finalArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var final in finalArray.EnumerateArray())
                    {
                        finals.Add(new LiveFinalSegment(
                            final.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "",
                            final.TryGetProperty("speaker_label", out var speakerLabel) ? speakerLabel.GetString() ?? "" : "",
                            final.TryGetProperty("start_seconds", out var finalStart) ? finalStart.GetDouble() : 0,
                            final.TryGetProperty("end_seconds", out var finalEnd) ? finalEnd.GetDouble() : 0,
                            final.TryGetProperty("speaker_id", out var finalSpeakerId) && finalSpeakerId.ValueKind == JsonValueKind.String ? finalSpeakerId.GetString() : null,
                            final.TryGetProperty("speaker_overlap_ratio", out var overlap) && overlap.ValueKind == JsonValueKind.Number ? overlap.GetDouble() : null,
                            final.TryGetProperty("speaker_confidence", out var confidence) && confidence.ValueKind == JsonValueKind.Number ? confidence.GetDouble() : null));
                    }
                }
                sourceUpdates.Add(new LiveSourceTranscriptionUpdate(
                    source.TryGetProperty("source_id", out var sourceId) ? sourceId.GetString() ?? "mixed" : "mixed",
                    source.TryGetProperty("partial_text", out var partial) ? partial.GetString() ?? "" : "",
                    finals,
                    source.TryGetProperty("speaker_label", out var partialSpeaker) ? partialSpeaker.GetString() ?? "" : ""));
            }
        }

        var firstFinal = sourceUpdates.SelectMany(source => source.Finals).FirstOrDefault();
        var partialText = string.Join(Environment.NewLine, sourceUpdates
            .Where(source => !string.IsNullOrWhiteSpace(source.PartialText))
            .Select(source => source.SourceId + ": " + source.PartialText));
        var finalText = string.Join(Environment.NewLine, sourceUpdates
            .SelectMany(source => source.Finals).Select(final => final.Text));
        return new LiveTranscriptionUpdate(
            partialText,
            finalText,
            sourceUpdates.Any(source => source.Finals.Count > 0),
            speakerUpdates,
            firstFinal?.SpeakerLabel ?? "",
            firstFinal?.StartSeconds,
            firstFinal?.EndSeconds,
            result.TryGetProperty("diarization_diagnostics", out var diagnostics) && diagnostics.ValueKind == JsonValueKind.Object
                ? diagnostics.GetRawText() : null,
            sourceUpdates,
            result.TryGetProperty("diarization_error", out var diarizationError) &&
                diarizationError.ValueKind == JsonValueKind.String
                    ? diarizationError.GetString() : null);
    }

    /// <summary>
    /// Terminates an unresponsive sidecar. Once aborted, its JSON-lines stream is
    /// intentionally never reused because an in-flight response may still be pending.
    /// </summary>
    public void Abort()
    {
        // StopAsync marks the session stopped before awaiting the worker. Abort must
        // still be able to kill that in-flight stop request when its inference hangs.
        _stopped = true;
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    public async Task<LiveTranscriptionUpdate> StopWithUpdateAsync(CancellationToken cancellationToken = default)
    {
        if (_stopped)
            return new("", "", false, Array.Empty<LiveSpeakerUpdate>(),
                SourceUpdates: Array.Empty<LiveSourceTranscriptionUpdate>());
        _stopped = true;
        try
        {
            var result = await SendRequestAsync("live.stop", new { session_id = _sessionId }, cancellationToken);
            var sourceUpdates = new List<LiveSourceTranscriptionUpdate>();
            if (result.TryGetProperty("source_updates", out var sources) && sources.ValueKind == JsonValueKind.Array)
            {
                foreach (var source in sources.EnumerateArray())
                {
                    var finals = new List<LiveFinalSegment>();
                    if (source.TryGetProperty("finals", out var finalArray) && finalArray.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var final in finalArray.EnumerateArray())
                        {
                            finals.Add(new LiveFinalSegment(
                                final.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "",
                                final.TryGetProperty("speaker_label", out var label) ? label.GetString() ?? "" : "",
                                final.TryGetProperty("start_seconds", out var start) ? start.GetDouble() : 0,
                                final.TryGetProperty("end_seconds", out var end) ? end.GetDouble() : 0,
                                final.TryGetProperty("speaker_id", out var speakerId) && speakerId.ValueKind == JsonValueKind.String ? speakerId.GetString() : null,
                                final.TryGetProperty("speaker_overlap_ratio", out var overlap) && overlap.ValueKind == JsonValueKind.Number ? overlap.GetDouble() : null,
                                final.TryGetProperty("speaker_confidence", out var confidence) && confidence.ValueKind == JsonValueKind.Number ? confidence.GetDouble() : null));
                        }
                    }
                    sourceUpdates.Add(new LiveSourceTranscriptionUpdate(
                        source.TryGetProperty("source_id", out var sourceId) ? sourceId.GetString() ?? "mixed" : "mixed",
                        source.TryGetProperty("partial_text", out var partial) ? partial.GetString() ?? "" : "",
                        finals));
                }
            }

            var finalText = string.Join(Environment.NewLine,
                sourceUpdates.SelectMany(source => source.Finals).Select(final => final.Text));
            return new LiveTranscriptionUpdate(
                "",
                finalText,
                sourceUpdates.Any(source => source.Finals.Count > 0),
                Array.Empty<LiveSpeakerUpdate>(),
                SourceUpdates: sourceUpdates);
        }
        finally
        {
            _writer.Close();
            try { await _process.WaitForExitAsync(cancellationToken); }
            catch (OperationCanceledException) { if (!_process.HasExited) _process.Kill(true); }
        }
    }

    public async Task<string> StopAsync(CancellationToken cancellationToken = default)
    {
        if (_stopped) return "";
        _stopped = true;
        try
        {
            var result = await SendRequestAsync("live.stop", new { session_id = _sessionId }, cancellationToken);
            return result.TryGetProperty("final_text", out var final) ? final.GetString() ?? "" : "";
        }
        finally
        {
            _writer.Close();
            try { await _process.WaitForExitAsync(cancellationToken); }
            catch (OperationCanceledException) { if (!_process.HasExited) _process.Kill(true); }
        }
    }

    private async Task<JsonElement> SendRequestAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_process.HasExited)
            {
                var error = await _stderrTask;
                throw new InvalidOperationException($"Локальный runtime завершился. {error}".Trim());
            }
            var request = JsonSerializer.Serialize(new
            {
                id = Guid.NewGuid().ToString("N"),
                protocol_version = LocalAudioRuntimeClient.ProtocolVersion,
                method,
                @params = parameters
            });
            await _writer.WriteLineAsync(request.AsMemory(), cancellationToken);
            await _writer.FlushAsync(cancellationToken);
            var line = await _reader.ReadLineAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(line))
            {
                var error = await _stderrTask;
                throw new InvalidOperationException($"Локальный runtime не вернул ответ. {error}".Trim());
            }
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var errorElement))
                throw new InvalidOperationException(errorElement.GetString() ?? "Ошибка локального runtime.");
            return root.GetProperty("result").Clone();
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_stopped)
        {
            try { await StopAsync(CancellationToken.None); }
            catch { }
        }
        try { if (!_process.HasExited) _process.Kill(true); } catch { }
        _process.Dispose();
        _gate.Dispose();
    }
}
