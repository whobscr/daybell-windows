using System.IO;
using System.Collections.ObjectModel;
using System.Text.Json;
using DayBell.Windows.Runtime;
using DayBell.Windows.Sync;
using DayBell.Windows.Diagnostics;

namespace DayBell.Windows;

public sealed class LiveRecordingQueueItem
{
    internal LiveRecordingQueueItem(Guid occurrenceId, string audioPath, bool useLocal)
    {
        OccurrenceId = occurrenceId;
        AudioPath = audioPath;
        UseLocal = useLocal;
        var info = new FileInfo(audioPath);
        SizeBytes = info.Exists ? info.Length : 0;
        Duration = TimeSpan.FromSeconds(Math.Max(0, SizeBytes - 44) / 32000d);
        CreatedAt = info.Exists ? info.CreationTime : DateTime.Now;
    }

    public Guid OccurrenceId { get; }
    public string AudioPath { get; }
    public bool UseLocal { get; internal set; }
    public long SizeBytes { get; }
    public TimeSpan Duration { get; }
    public DateTime CreatedAt { get; }
    public string Status { get; internal set; } = "В очереди";
    public string? Error { get; internal set; }
    public bool IsProcessing { get; internal set; }
    public bool IsWorking { get; internal set; }
}

public sealed class LiveRecordingQueueService
{
    private readonly PersonalHubCredentialStore _credentialStore;
    private readonly ObservableCollection<LiveRecordingQueueItem> _items = new();
    private readonly SemaphoreSlim _serverUploadGate = new(1, 1);
    private readonly System.Windows.Threading.Dispatcher _dispatcher;

    public LiveRecordingQueueService(PersonalHubCredentialStore credentialStore)
    {
        _credentialStore = credentialStore;
        _dispatcher = System.Windows.Application.Current.Dispatcher;
        Items = new ReadOnlyObservableCollection<LiveRecordingQueueItem>(_items);
    }

    public ReadOnlyObservableCollection<LiveRecordingQueueItem> Items { get; }
    public event Action? Changed;
    public event Action<string, string>? Diagnostic;

    public async Task RestoreAsync()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell", "live-recordings");
        if (!Directory.Exists(directory)) return;

        foreach (var path in Directory.GetFiles(directory, "live-*.wav").OrderBy(File.GetCreationTime))
        {
            try
            {
                LiveAudioWavRecorder.RecoverInterruptedRecording(path);
                var parts = Path.GetFileNameWithoutExtension(path).Split('-');
                if (parts.Length < 3 || !Guid.TryParse(parts[1], out var occurrenceId)) continue;
                var item = new LiveRecordingQueueItem(occurrenceId, path, !File.Exists(path + ".server"));
                item.Status = "Восстановлена после аварийного завершения — ожидает ручного подтверждения";
                await _dispatcher.InvokeAsync(() => AddItem(item, startProcessing: false));
            }
            catch
            {
                // Keep damaged/unrecognized WAV files untouched for manual inspection.
            }
        }
    }

    public void Enqueue(Guid occurrenceId, string audioPath, bool useLocal)
    {
        var item = new LiveRecordingQueueItem(occurrenceId, audioPath, useLocal);
        AddItem(item, startProcessing: true);
    }

    public void Retry(LiveRecordingQueueItem item)
    {
        if (item.IsProcessing || !File.Exists(item.AudioPath)) return;
        // A terminally failed job needs a fresh idempotency key on explicit user retry.
        // A cleanup-only retry must keep the completed job markers and simply confirm it again.
        if (!item.Status.StartsWith("Результат сохранён", StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(item.AudioPath + ".job-id");
            TryDelete(item.AudioPath + ".job-key");
        }
        Start(item);
    }

    public void RemoveLocal(LiveRecordingQueueItem item)
    {
        if (item.IsProcessing) return;
        if (!Cleanup(item.AudioPath))
        {
            item.Status = "Не удалось удалить все локальные файлы; запись оставлена в очереди.";
            Changed?.Invoke();
            return;
        }
        _items.Remove(item);
        Changed?.Invoke();
    }

    private void AddItem(LiveRecordingQueueItem item, bool startProcessing)
    {
        if (_items.Any(x => string.Equals(x.AudioPath, item.AudioPath, StringComparison.OrdinalIgnoreCase))) return;
        _items.Add(item);
        if (!File.Exists(item.AudioPath) || new FileInfo(item.AudioPath).Length <= 44)
            item.Status = "WAV пуст или повреждён — оставлен локально для диагностики";
        Changed?.Invoke();
        if (startProcessing && File.Exists(item.AudioPath) && new FileInfo(item.AudioPath).Length > 44)
            Start(item);
    }

    private void Start(LiveRecordingQueueItem item)
    {
        if (item.IsProcessing || !File.Exists(item.AudioPath) || new FileInfo(item.AudioPath).Length <= 44) return;
        item.IsProcessing = true;
        item.IsWorking = false;
        item.Error = null;
        item.Status = "Подготовка записи…";
        Changed?.Invoke();
        _ = Task.Run(() => ProcessWithRetryAsync(item));
    }

    private async Task ProcessWithRetryAsync(LiveRecordingQueueItem item)
    {
        var attempt = 0;
        try
        {
            while (File.Exists(item.AudioPath))
            {
                try
                {
                    await SetWorkingAsync(item, true);
                    await ProcessOnceAsync(item);
                    var cleaned = Cleanup(item.AudioPath);
                    await _dispatcher.InvokeAsync(() =>
                    {
                        item.Status = cleaned
                            ? "Готово — результат сохранён в PersonalHub"
                            : "Результат сохранён, но локальные файлы не удалось полностью удалить";
                        Changed?.Invoke();
                        if (cleaned) _items.Remove(item);
                        Changed?.Invoke();
                    });
                    return;
                }
                catch (TerminalQueueException exception)
                {
                    ReportDiagnostic("ERROR", $"Очередь транскрибации завершилась ошибкой. occurrenceId={item.OccurrenceId}; audio={item.AudioPath}", exception);
                    await _dispatcher.InvokeAsync(() =>
                    {
                        item.Error = exception.Message;
                        item.Status = "Ошибка обработки — требуется ручной повтор";
                        Changed?.Invoke();
                    });
                    return;
                }
                catch (Exception exception)
                {
                    attempt++;
                    if (attempt == 1)
                        ReportDiagnostic("ERROR",
                            $"Ошибка фоновой обработки записи. occurrenceId={item.OccurrenceId}; " +
                            $"route={(item.UseLocal ? "local" : "server")}; audio={item.AudioPath}",
                            exception);
                    await SetWorkingAsync(item, false);
                    var seconds = Math.Min(300, Math.Pow(2, Math.Min(attempt, 8)));
                    await _dispatcher.InvokeAsync(() =>
                    {
                        item.Error = exception.Message;
                        item.Status = $"Нет соединения. Повтор №{attempt} через {seconds:0} сек.";
                        Changed?.Invoke();
                    });
                    await Task.Delay(TimeSpan.FromSeconds(seconds));
                }
            }
        }
        finally
        {
            await _dispatcher.InvokeAsync(() =>
            {
                item.IsProcessing = false;
                item.IsWorking = false;
                Changed?.Invoke();
            });
        }
    }

    private async Task ProcessOnceAsync(LiveRecordingQueueItem item)
    {
        var credentials = await _credentialStore.LoadAsync()
            ?? throw new InvalidOperationException("Сначала подключите PersonalHub в настройках DayBell.");
        using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);

        if (item.UseLocal)
        {
            await SetStatusAsync(item, "Локальная GPU-обработка на этом ПК: Whisper, диаризация и определение голосов…");
            try
            {
                var outcome = await new LocalAudioRecordingProcessor().ProcessAsync(item.OccurrenceId, item.AudioPath, client);
                await SetStatusAsync(item, outcome.AlreadyCompleted
                    ? "Локальная обработка уже завершена; проверяем результат в PersonalHub…"
                    : "Локальная GPU-обработка завершена; результат сохранён в PersonalHub.");
                await ConfirmTranscriptAsync(item, client, outcome.TranscriptId);
                var localTranscriptId = outcome.TranscriptId;
                if (localTranscriptId is null)
                {
                    var savedTranscripts = await client.GetTranscriptsAsync(item.OccurrenceId);
                    localTranscriptId = savedTranscripts.OrderByDescending(x => x.Version).FirstOrDefault()?.Id;
                }
                var intelligenceJobId = outcome.IntelligenceJobId;
                if (intelligenceJobId is null && localTranscriptId is Guid transcriptId)
                {
                    var jobs = await client.GetMeetingIntelligenceJobsAsync(item.OccurrenceId);
                    intelligenceJobId = jobs.FirstOrDefault(x => x.TranscriptId == transcriptId)?.Id;
                }
                if (intelligenceJobId is Guid aiJobId)
                    await TrackSingleJobAsync(item, client, aiJobId, "AI-анализ встречи");
                return;
            }
            catch (LocalAudioSubmissionPendingException exception)
            {
                // The processor stores its DPAPI-protected result and retries submission
                // idempotently. Never switch this case to server audio upload.
                ReportDiagnostic("ERROR",
                    $"Локальная транскрибация завершена, но отправка результата в PersonalHub не удалась. " +
                    $"Оригинальный WAV не отправляем. occurrenceId={item.OccurrenceId}; audio={item.AudioPath}",
                    exception);
                throw;
            }
            catch (LocalAudioFallbackAllowedException exception)
            {
                // This is the exact reason why the local route was abandoned. Keep it
                // in the persistent diagnostics log and the transcription window journal.
                ReportDiagnostic("ERROR",
                    $"Локальная обработка недоступна; переключаем запись на серверный маршрут. " +
                    $"occurrenceId={item.OccurrenceId}; audio={item.AudioPath}",
                    exception);
                item.UseLocal = false;
                item.Error = exception.Message;
                await File.WriteAllTextAsync(item.AudioPath + ".server", "1");
                await SetStatusAsync(item, $"Локальный маршрут недоступен ({exception.Message}); переключаемся на сервер.");
            }
        }

        Guid serverJobId;
        await SetWorkingAsync(item, false);
        await SetStatusAsync(item, "Ожидает свободного канала загрузки в PersonalHub…");
        await _serverUploadGate.WaitAsync();
        try
        {
            await SetWorkingAsync(item, true);
            var assetPath = item.AudioPath + ".asset-id";
            var jobPath = item.AudioPath + ".job-id";
            var jobKeyPath = item.AudioPath + ".job-key";
            Guid assetId;
            if (File.Exists(assetPath) && Guid.TryParse(await File.ReadAllTextAsync(assetPath), out var savedAsset))
                assetId = savedAsset;
            else
            {
                await SetStatusAsync(item, "Загружаем WAV в PersonalHub…");
                var uploaded = await client.UploadMeetingAssetAsync(item.OccurrenceId, item.AudioPath);
                assetId = ReadGuid(uploaded, "asset_id") ?? ReadGuid(uploaded, "id")
                    ?? throw new InvalidOperationException("PersonalHub не вернул asset_id.");
                await File.WriteAllTextAsync(assetPath, assetId.ToString());
            }

            if (File.Exists(jobPath) && Guid.TryParse(await File.ReadAllTextAsync(jobPath), out var savedJob))
                serverJobId = savedJob;
            else
            {
                await SetStatusAsync(item, "WAV загружен; ставим транскрибацию в очередь PersonalHub…");
                Guid jobKey;
                if (File.Exists(jobKeyPath) && Guid.TryParse(await File.ReadAllTextAsync(jobKeyPath), out var savedKey))
                    jobKey = savedKey;
                else
                {
                    jobKey = Guid.NewGuid();
                    await File.WriteAllTextAsync(jobKeyPath, jobKey.ToString());
                }
                var queued = await client.EnqueueTranscriptionAsync(assetId, jobKey);
                serverJobId = ReadGuid(queued, "job_id")
                    ?? throw new InvalidOperationException("PersonalHub не вернул job_id транскрибации.");
                await File.WriteAllTextAsync(jobPath, serverJobId.ToString());
            }
        }
        finally
        {
            _serverUploadGate.Release();
        }
        await TrackServerJobsAsync(item, client, serverJobId);
    }

    private async Task TrackServerJobsAsync(LiveRecordingQueueItem item, PersonalHubClient client, Guid jobId)
    {
        await TrackSingleJobAsync(item, client, jobId, "Серверная транскрибация");

        var transcripts = await client.GetTranscriptsAsync(item.OccurrenceId);
        var transcriptId = transcripts.OrderByDescending(x => x.Version).FirstOrDefault()?.Id
            ?? throw new InvalidOperationException("Задача завершилась, но транскрипт пока не появился в PersonalHub.");
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var intelligenceJobs = await client.GetMeetingIntelligenceJobsAsync(item.OccurrenceId);
            var intelligenceJob = intelligenceJobs.FirstOrDefault(x => x.TranscriptId == transcriptId)
                ?? intelligenceJobs.FirstOrDefault();
            if (intelligenceJob is null)
            {
                await SetStatusAsync(item, "Транскрипт сохранён; ожидаем появления задачи AI-анализа…");
                await Task.Delay(TimeSpan.FromSeconds(3));
                continue;
            }

            await TrackSingleJobAsync(item, client, intelligenceJob.Id, "AI-анализ встречи");
            return;
        }
        await SetStatusAsync(item, "Транскрипт сохранён; задача AI-анализа пока не появилась.");
    }


    private async Task TrackSingleJobAsync(LiveRecordingQueueItem item, PersonalHubClient client, Guid jobId, string title)
    {
        while (true)
        {
            var job = await client.GetMediaJobAsync(jobId);
            await SetStatusAsync(item, FormatJob(title, job));
            if (IsTerminal(job.Status))
            {
                if (!string.Equals(job.Status, "completed", StringComparison.OrdinalIgnoreCase))
                    throw new TerminalQueueException(job.ErrorMessage ?? job.ErrorCode ?? $"{title}: {job.Status}");
                return;
            }
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
    }

    private async Task ConfirmTranscriptAsync(LiveRecordingQueueItem item, PersonalHubClient client, Guid? transcriptId)
    {
        if (transcriptId is not null) return;
        var transcripts = await client.GetTranscriptsAsync(item.OccurrenceId);
        if (transcripts.Length == 0)
            throw new InvalidOperationException("Локальная обработка завершилась, но транскрипт не найден в PersonalHub.");
    }

    private void ReportDiagnostic(string level, string message, Exception exception)
    {
        var details = $"{message}{Environment.NewLine}{exception}";
        DiagnosticLog.Write($"Recognition/{level}", message, exception);
        Diagnostic?.Invoke(level, details);
    }

    private async Task SetWorkingAsync(LiveRecordingQueueItem item, bool isWorking)
    {
        await _dispatcher.InvokeAsync(() => { item.IsWorking = isWorking; Changed?.Invoke(); });
    }

    private async Task SetStatusAsync(LiveRecordingQueueItem item, string status)
    {
        await _dispatcher.InvokeAsync(() => { item.Status = status; Changed?.Invoke(); });
    }

    private static string FormatJob(string title, PersonalHubMediaJobDto job)
    {
        var stage = !string.IsNullOrWhiteSpace(job.StageMessage) ? job.StageMessage : job.Stage;
        var suffix = string.IsNullOrWhiteSpace(stage) ? "" : $" — {stage}";
        return job.Status.ToLowerInvariant() switch
        {
            "queued" => $"{title}: в очереди{suffix}",
            "running" => $"{title}: выполняется, {job.Progress}%{suffix}",
            "waiting_for_capacity" => $"{title}: ожидает ресурсов{suffix}",
            "waiting_for_window" => $"{title}: ожидает разрешённого времени{suffix}",
            "completed" => $"{title}: завершена",
            "failed" => $"{title}: ошибка — {job.ErrorMessage ?? job.ErrorCode ?? "причина не указана"}",
            _ => $"{title}: {job.Status}{suffix}"
        };
    }

    private static bool IsTerminal(string status) =>
        string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase);

    private static Guid? ReadGuid(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String &&
        Guid.TryParse(property.GetString(), out var id) ? id : null;

    private static bool Cleanup(string path)
    {
        var success = true;
        foreach (var candidate in new[] { path, path + ".asset-id", path + ".job-id", path + ".job-key", path + ".server" })
        {
            try { if (File.Exists(candidate)) File.Delete(candidate); }
            catch { success = false; }
        }
        return success;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private sealed class TerminalQueueException(string message) : Exception(message);
}
