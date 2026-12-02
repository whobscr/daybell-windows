using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DayBell.Windows.Runtime;

public sealed record LiveSpeakerUpdate(string SpeakerId, string Label, double StartSeconds, double EndSeconds, double? Similarity, string? Error);
public sealed record LiveTranscriptionUpdate(string PartialText, string FinalText, bool Endpoint, double AudioTimeSeconds, IReadOnlyList<LiveSpeakerUpdate> SpeakerUpdates);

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

    private LocalAudioStreamingSession(Process process, string sessionId)
    {
        _process = process;
        _writer = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false), leaveOpen: true);
        _reader = new StreamReader(process.StandardOutput.BaseStream, new UTF8Encoding(false), leaveOpen: true);
        _stderrTask = process.StandardError.ReadToEndAsync();
        _sessionId = sessionId;
    }

    public static async Task<LocalAudioStreamingSession> StartAsync(
        string? pythonExecutable = null, LocalAudioProcessingSettings? settings = null,
        CancellationToken cancellationToken = default)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell");
        var mlPython = Path.Combine(root, "runtime", "ml-env", "Scripts", "python.exe");
        var executable = File.Exists(mlPython) ? mlPython :
            pythonExecutable ?? Path.Combine(root, "runtime", "python311", "python.exe");
        var worker = Path.Combine(AppContext.BaseDirectory, "runtime", "local_audio_worker.py");
        if (!File.Exists(executable))
            throw new FileNotFoundException("Изолированное ML-окружение DayBell не установлено.", executable);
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
            var response = await temporary.SendRequestAsync("live.start", new
            {
                model_id = settings?.LiveAsrModel ?? LocalAudioRuntimeClient.RussianStreamingModelId,
                device = settings?.LiveAsrDevice ?? "cpu",
                num_threads = settings?.CpuThreads ?? 2
            }, cancellationToken);
            var sessionId = response.GetProperty("session_id").GetString();
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new InvalidDataException("Runtime не вернул идентификатор live-сессии.");
            temporary._sessionId = sessionId;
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
        float[] samples, int sampleRateHz = WasapiLiveAudioCapture.OutputSampleRate,
        CancellationToken cancellationToken = default)
    {
        if (samples.Length == 0) return new("", "", false, 0, Array.Empty<LiveSpeakerUpdate>());
        var bytes = MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();
        var encoded = Convert.ToBase64String(bytes);
        var result = await SendRequestAsync("live.audio",
            new { session_id = _sessionId, sample_rate_hz = sampleRateHz, samples_base64 = encoded },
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
        return new LiveTranscriptionUpdate(
            result.TryGetProperty("partial_text", out var partial) ? partial.GetString() ?? "" : "",
            result.TryGetProperty("final_text", out var final) ? final.GetString() ?? "" : "",
            result.TryGetProperty("endpoint", out var endpoint) && endpoint.GetBoolean(),
            result.TryGetProperty("audio_time_seconds", out var audioTime) ? audioTime.GetDouble() : 0,
            speakerUpdates);
    }

    public async Task<LiveTranscriptionUpdate> StopAsync(CancellationToken cancellationToken = default)
    {
        if (_stopped) return new("", "", false, 0, Array.Empty<LiveSpeakerUpdate>());
        _stopped = true;
        try
        {
            var result = await SendRequestAsync("live.stop", new { session_id = _sessionId }, cancellationToken);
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
            return new LiveTranscriptionUpdate(
                "",
                result.TryGetProperty("final_text", out var final) ? final.GetString() ?? "" : "",
                false,
                result.TryGetProperty("audio_time_seconds", out var audioTime) ? audioTime.GetDouble() : 0,
                speakerUpdates);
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
