using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DayBell.Windows.Sync;

namespace DayBell.Windows.Runtime;

public sealed record LocalAudioProcessingOutcome(bool AlreadyCompleted, Guid? TranscriptId, Guid? IntelligenceJobId = null);

public sealed class LocalAudioFallbackAllowedException(string message, Exception? inner = null)
    : Exception(message, inner);

public sealed class LocalAudioSubmissionPendingException(string message, Exception inner)
    : Exception(message, inner);

/// <summary>
/// Runs the opt-in local final-ASR route. The durable result is DPAPI-protected
/// before network submission so an outage never causes an audio-upload fallback.
/// </summary>
public sealed class LocalAudioRecordingProcessor
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly byte[] ResultEntropy = Encoding.UTF8.GetBytes("DayBell.LocalAudio.Result.v1");
    private readonly LocalAudioProcessingSettingsStore _settingsStore;
    private readonly LocalAudioJobStore _jobStore;

    public LocalAudioRecordingProcessor(
        LocalAudioProcessingSettingsStore? settingsStore = null,
        LocalAudioJobStore? jobStore = null)
    {
        _settingsStore = settingsStore ?? new LocalAudioProcessingSettingsStore();
        _jobStore = jobStore ?? new LocalAudioJobStore();
    }

    public async Task<LocalAudioProcessingOutcome> ProcessAsync(
        Guid occurrenceId,
        string sourcePath,
        PersonalHubClient client,
        CancellationToken cancellationToken = default,
        IReadOnlyList<int>? streamIndices = null)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Файл записи не найден.", sourcePath);

        var source = Path.GetFullPath(sourcePath);
        var file = new FileInfo(source);
        var selectedStreams = streamIndices is null ? "default" : string.Join(",", streamIndices.OrderBy(x => x));
        var fingerprint = $"{occurrenceId:N}|{source.ToUpperInvariant()}|{file.Length}|{file.LastWriteTimeUtc.Ticks}|streams:{selectedStreams}";
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint))).ToLowerInvariant();
        var idempotencyKey = "windows-run-" + digest;
        var settings = await _settingsStore.LoadAsync(cancellationToken);

        // A previously committed or pending local result must remain on the local
        // route even if the user later disables local processing or removes models.
        var job = await _jobStore.GetByIdempotencyKeyAsync(idempotencyKey, cancellationToken);
        if (job?.Status == LocalAudioJobStatus.Completed)
            return new LocalAudioProcessingOutcome(true, null);
        if (job is not null && !string.Equals(job.Route, "local", StringComparison.Ordinal))
            throw new InvalidOperationException("The recording already belongs to a different processing route.");

        string? resultPath = job?.ResultPath;
        if (string.IsNullOrWhiteSpace(resultPath) || !File.Exists(resultPath))
        {
            var recoveredResultPath = job is null ? null : GetResultPath(job.Id);
            resultPath = recoveredResultPath is not null && File.Exists(recoveredResultPath)
                ? recoveredResultPath : null;
        }
        var hasDurableResult = !string.IsNullOrWhiteSpace(resultPath) && File.Exists(resultPath);

        if ((!settings.Enabled || !settings.FinalAsrEnabled) && !hasDurableResult)
            throw new LocalAudioFallbackAllowedException(
                !settings.Enabled ? "Локальная финальная обработка выключена." : "Финальная локальная транскрибация Whisper отключена; используется PersonalHub.");

        // Reserve capacity before starting a sidecar process so concurrent recordings
        // cannot load more heavy model stacks than the user configured.
        using var concurrencyLease = hasDurableResult
            ? null
            : await LocalAudioProcessingConcurrencyGate.AcquireAsync(settings.MaxConcurrentModels, cancellationToken);

        LocalAudioRuntimeClient? runtime = null;
        if (!hasDurableResult)
        {
            runtime = new LocalAudioRuntimeClient(settings.PythonExecutable);
            try
            {
                await runtime.GetHealthAsync(cancellationToken);
                var dependencyProfiles = await runtime.GetDependencyProfilesAsync(cancellationToken);
                var profiles = dependencyProfiles.GetProperty("profiles");
                var requiredProfiles = settings.FinalDiarizationEnabled
                    ? new[] { "asr", "speaker" }
                    : new[] { "asr" };
                foreach (var requiredProfile in requiredProfiles)
                {
                    if (!profiles.GetProperty(requiredProfile).GetProperty("installed").GetBoolean())
                        throw new InvalidOperationException($"Сначала установите профиль зависимостей «{requiredProfile}» в настройках локального аудио.");
                }

                var model = await runtime.GetWhisperModelStatusAsync(settings.FinalAsrModel, cancellationToken);
                if (!model.Installed)
                    throw new FileNotFoundException($"Выбранная модель Whisper '{settings.FinalAsrModel}' не установлена.");

                if (settings.FinalDiarizationEnabled)
                {
                    var managedModels = await runtime.ListManagedModelsAsync();
                    var requiredModelIds = settings.SpeakerEmbeddingEnabled
                        ? new[] { settings.DiarizationModel, settings.SpeakerEmbeddingModel }
                        : new[] { settings.DiarizationModel };
                    foreach (var requiredModelId in requiredModelIds)
                    {
                        var requiredModel = managedModels.FirstOrDefault(item =>
                            string.Equals(item.Id, requiredModelId, StringComparison.Ordinal));
                        if (requiredModel is null || !requiredModel.Installed)
                            throw new FileNotFoundException($"Модель '{requiredModelId}' не установлена.");
                    }
                }

            }
            catch (Exception exception)
            {
                throw new LocalAudioFallbackAllowedException(
                    $"Локальный runtime, модели или доступ к голосовым профилям недоступны: {exception.Message}", exception);
            }
        }

        job ??= await _jobStore.EnqueueAsync(
            occurrenceId, source, "local", idempotencyKey,
            $"{settings.FinalAsrModel}@managed", cancellationToken);

        if (hasDurableResult)
        {
            var request = await ReadProtectedResultAsync(resultPath!, cancellationToken);
            try
            {
                await _jobStore.UpdateAsync(job.Id, "submission", LocalAudioJobStatus.Running,
                    resultPath: resultPath, cancellationToken: cancellationToken);
                var accepted = await client.SubmitLocalProcessingResultAsync(occurrenceId, request, cancellationToken);
                await _jobStore.UpdateAsync(job.Id, "completed", LocalAudioJobStatus.Completed,
                    resultPath: resultPath, cancellationToken: cancellationToken);
                return new LocalAudioProcessingOutcome(false, accepted.TranscriptId, accepted.IntelligenceJobId);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await _jobStore.UpdateAsync(job.Id, "submission", LocalAudioJobStatus.Retry,
                    resultPath: resultPath, errorCode: "local_result_submission_pending",
                    errorMessage: exception.Message, cancellationToken: CancellationToken.None);
                throw new LocalAudioSubmissionPendingException(
                    "Транскрипция готова и сохранена локально, но PersonalHub пока недоступен. Повторите отправку позже; оригинальная запись не загружалась.", exception);
            }
        }

        string? savedResultPath = null;
        var durableResultSaved = false;
        try
        {
            await _jobStore.UpdateAsync(job.Id, "transcription", LocalAudioJobStatus.Running,
                modelFingerprint: $"{settings.FinalAsrModel}@managed", cancellationToken: cancellationToken);
            var result = await runtime!.TranscribeLocalAsync(
                source, settings.FinalAsrModel, "ru", true,
                cancellationToken, streamIndices, settings.FinalAsrDevice, settings.DiarizationDevice,
                settings.SpeakerEmbeddingDevice, settings.WhisperComputeType, settings.CpuThreads,
                settings.AllowCpuFallback, settings.GpuMemoryReservePercent, settings.WhisperBatchSize,
                settings.DiarizationModel, settings.SpeakerEmbeddingModel,
                settings.WhisperBeamSize, settings.WhisperWorkers,
                settings.FinalDiarizationEnabled, settings.SpeakerEmbeddingEnabled);
            var request = BuildSubmission(result, idempotencyKey, job.Id, settings.FinalAsrModel);
            savedResultPath = GetResultPath(job.Id);
            await WriteProtectedResultAsync(savedResultPath, request, cancellationToken);
            durableResultSaved = true;
            await _jobStore.UpdateAsync(job.Id, "submission", LocalAudioJobStatus.Running,
                resultPath: savedResultPath, modelFingerprint: $"{settings.FinalAsrModel}@managed",
                cancellationToken: cancellationToken);

            var accepted = await client.SubmitLocalProcessingResultAsync(occurrenceId, request, cancellationToken);
            await _jobStore.UpdateAsync(job.Id, "completed", LocalAudioJobStatus.Completed,
                resultPath: savedResultPath, cancellationToken: cancellationToken);
            return new LocalAudioProcessingOutcome(false, accepted.TranscriptId, accepted.IntelligenceJobId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (durableResultSaved)
            {
                await _jobStore.UpdateAsync(job.Id, "submission", LocalAudioJobStatus.Retry,
                    resultPath: savedResultPath, errorCode: "local_result_submission_pending",
                    errorMessage: exception.Message, cancellationToken: CancellationToken.None);
                throw new LocalAudioSubmissionPendingException(
                    "Локальный результат уже сохранён. Не загружайте оригинал на сервер; повторите отправку этой же записи.", exception);
            }
            await _jobStore.UpdateAsync(job.Id, "transcription", LocalAudioJobStatus.Failed,
                errorCode: "local_transcription_failed", errorMessage: exception.Message,
                cancellationToken: CancellationToken.None);
            throw new LocalAudioFallbackAllowedException(
                $"Локальная транскрибация не завершилась: {exception.Message}", exception);
        }
    }

    private static PersonalHubLocalProcessingResultRequest BuildSubmission(
        JsonElement result, string idempotencyKey, Guid clientRunId, string asrModel)
    {
        var segments = result.GetProperty("segments").EnumerateArray()
            .Select(segment => new PersonalHubLocalTranscriptSegmentDto(
                Math.Max(0, segment.GetProperty("start").GetDouble()),
                Math.Max(0, segment.GetProperty("end").GetDouble()),
                segment.GetProperty("text").GetString() ?? "",
                segment.TryGetProperty("speaker_key", out var speakerKey) &&
                    speakerKey.ValueKind == JsonValueKind.String ? speakerKey.GetString() : null,
                segment.TryGetProperty("speaker_overlap_ratio", out var overlap) &&
                    overlap.ValueKind == JsonValueKind.Number ? overlap.GetDouble() : null))
            .Where(segment => !string.IsNullOrWhiteSpace(segment.Text) &&
                              segment.EndSeconds >= segment.StartSeconds)
            .ToArray();

        var speakers = result.TryGetProperty("speakers", out var speakerArray)
            ? speakerArray.EnumerateArray().Select(speaker =>
            {
                Guid? profileId = speaker.TryGetProperty("profile_id", out var profileElement) &&
                    profileElement.ValueKind == JsonValueKind.String &&
                    Guid.TryParse(profileElement.GetString(), out var parsedProfile) ? parsedProfile : null;
                var embedding = speaker.TryGetProperty("embedding", out var embeddingElement) &&
                    embeddingElement.ValueKind == JsonValueKind.Array
                    ? embeddingElement.EnumerateArray().Select(value => (float)value.GetDouble()).ToArray()
                    : null;
                return new PersonalHubLocalSpeakerResultDto(
                    speaker.GetProperty("speaker_key").GetString()!,
                    profileId,
                    ManualOverride: false,
                    EnrollmentConfirmed: false,
                    ProfileName: null,
                    Embedding: embedding,
                    EmbeddingModel: speaker.TryGetProperty("embedding_model", out var model) ? model.GetString() : null,
                    EmbeddingModelVersion: speaker.TryGetProperty("embedding_model_version", out var version) ? version.GetString() : null,
                    EmbeddingPreprocessing: speaker.TryGetProperty("embedding_preprocessing", out var preprocessing) ? preprocessing.GetString() : null,
                    FirstSeenSeconds: speaker.GetProperty("first_seen_seconds").GetDouble(),
                    LastSeenSeconds: speaker.GetProperty("last_seen_seconds").GetDouble(),
                    TurnCount: speaker.GetProperty("turn_count").GetInt32());
            }).ToArray()
            : [];

        var turns = result.TryGetProperty("turns", out var turnArray)
            ? turnArray.EnumerateArray().Select(turn => new PersonalHubLocalSpeakerTurnDto(
                turn.GetProperty("speaker").GetString()!,
                turn.GetProperty("start").GetDouble(),
                turn.GetProperty("end").GetDouble())).ToArray()
            : [];

        return new PersonalHubLocalProcessingResultRequest(
            SchemaVersion: 1,
            IdempotencyKey: idempotencyKey,
            ClientRunId: clientRunId,
            AsrModel: asrModel,
            AsrModelVersion: "managed",
            Language: result.TryGetProperty("language", out var language) ? language.GetString() : "ru",
            FullText: result.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "",
            DiarizationModel: result.TryGetProperty("diarization_model", out var diarization)
                ? diarization.GetString() : null,
            Speakers: speakers,
            Turns: turns,
            Segments: segments);
    }

    private static string GetResultPath(Guid jobId)
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell", "local-audio-results");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, jobId.ToString("N") + ".dpapi");
    }

    private static async Task WriteProtectedResultAsync(
        string path, PersonalHubLocalProcessingResultRequest request, CancellationToken cancellationToken)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
        try
        {
            var protectedBytes = ProtectedData.Protect(plain, ResultEntropy, DataProtectionScope.CurrentUser);
            var temporary = path + ".tmp";
            await File.WriteAllBytesAsync(temporary, protectedBytes, cancellationToken);
            File.Move(temporary, path, overwrite: true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static async Task<PersonalHubLocalProcessingResultRequest> ReadProtectedResultAsync(
        string path, CancellationToken cancellationToken)
    {
        var protectedBytes = await File.ReadAllBytesAsync(path, cancellationToken);
        var plain = ProtectedData.Unprotect(protectedBytes, ResultEntropy, DataProtectionScope.CurrentUser);
        try
        {
            return JsonSerializer.Deserialize<PersonalHubLocalProcessingResultRequest>(plain, JsonOptions)
                ?? throw new InvalidDataException("Сохранённый локальный результат пуст.");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
