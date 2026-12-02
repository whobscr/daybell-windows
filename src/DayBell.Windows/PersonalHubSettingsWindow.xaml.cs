using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using DayBell.Core.Persistence;
using DayBell.Windows.Sync;
using DayBell.Windows.Runtime;
using DayBell.Windows.Diagnostics;
using Microsoft.Win32;

namespace DayBell.Windows;

public partial class PersonalHubSettingsWindow : System.Windows.Controls.UserControl
{
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials"));
    private readonly string _googleTokenDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "google-calendar-tokens");
    private readonly GoogleCalendarConnectionSettingsStore _googleSettingsStore = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "google-calendar.settings.json"));
    private readonly LocalAudioProcessingSettingsStore _localAudioSettingsStore = new();
    private readonly LocalAudioHuggingFaceTokenStore _localAudioHuggingFaceTokenStore = new();
    private readonly IDayBellStore _store;
    private readonly Func<Task> _onSnapshotApplied;
    private readonly Func<Task<CalendarProjectionResult>> _syncCalendarProjection;
    private readonly Func<Task<CalendarEventImportResult>> _importCalendarEvents;
    private bool _loadingGoogleCalendars;
    private bool _loadingAlarmSounds;
    private SoundPlayer? _previewPlayer;

    public PersonalHubSettingsWindow(
        IDayBellStore store,
        Func<Task> onSnapshotApplied,
        Func<Task<CalendarProjectionResult>> syncCalendarProjection,
        Func<Task<CalendarEventImportResult>> importCalendarEvents)
    {
        _store = store;
        _onSnapshotApplied = onSnapshotApplied;
        _syncCalendarProjection = syncCalendarProjection;
        _importCalendarEvents = importCalendarEvents;
        InitializeComponent();
        AppearanceModeBox.SelectedIndex = ThemeManager.LoadMode() == "Dark" ? 1 : 0;
        StartupEnabledCheckBox.IsChecked = WindowsStartupRegistration.IsEnabled();
        StartupStatusText.Text = StartupEnabledCheckBox.IsChecked == true ? "Автозапуск включён." : "Автозапуск выключен.";
        LoadAlarmSounds();
        Unloaded += (_, _) => StopAlarmPreview();
        Loaded += async (_, _) =>
        {
            try
            {
                var credentials = await _credentialStore.LoadAsync();
                if (credentials is null) { StatusText.Text = "PersonalHub не подключён."; }
                else
                {
                    BaseUrlBox.Text = credentials.BaseUrl;
                    if (!string.IsNullOrWhiteSpace(credentials.Token))
                    {
                        TokenBox.Password = credentials.Token;
                        StatusText.Text = "Долгоживущий токен сохранён.";
                    }
                    else
                    {
                        StatusText.Text = "Сохранённые учётные данные относятся к старой схеме. Создайте новый токен в Personal Hub и вставьте его ниже.";
                    }
                }
            }
            catch (Exception exception)
            {
                StatusText.Text = $"Не удалось прочитать защищённые учётные данные: {exception.Message}";
            }

            await LoadGoogleCalendarSettingsAsync();
            await LoadLocalAudioSettingsAsync();
        };
    }

    private async Task LoadLocalAudioSettingsAsync()
    {
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            LocalAudioEnabledCheckBox.IsChecked = settings.Enabled;
            LoadLocalAudioExecutionControls(settings);
            LocalAudioRuntimeStatusText.Text = settings.Enabled
                ? "Локальная обработка включена: запись обрабатывается на этом компьютере, на сервер отправляются только результаты."
                : "Локальный режим выключен. Используется стандартная обработка PersonalHub.";
            var token = await _localAudioHuggingFaceTokenStore.LoadAsync();
            LocalAudioHuggingFaceTokenStatusText.Text = string.IsNullOrWhiteSpace(token)
                ? "Hugging Face token не сохранён."
                : "Hugging Face token сохранён и защищён DPAPI CurrentUser.";
        }
        catch (Exception exception)
        {
            LocalAudioRuntimeStatusText.Text = $"Не удалось прочитать настройки локального режима: {exception.Message}";
        }
    }

    private async void LocalAudioEnabled_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var current = await _localAudioSettingsStore.LoadAsync();
            var enabled = LocalAudioEnabledCheckBox.IsChecked == true;
            await _localAudioSettingsStore.SaveAsync(current with { Enabled = enabled });
            LocalAudioRuntimeStatusText.Text = enabled
                ? "Локальная обработка включена. Для диаризации требуется сохранённый Hugging Face token и доступ к модели Community-1."
                : "Локальная обработка отключена. Стандартная отправка записей в PersonalHub остаётся доступной.";
        }
        catch (Exception exception)
        {
            LocalAudioEnabledCheckBox.IsChecked = false;
            LocalAudioRuntimeStatusText.Text = $"Не удалось сохранить настройку: {exception.Message}";
        }
    }

    private void LoadLocalAudioExecutionControls(LocalAudioProcessingSettings settings)
    {
        SelectComboValue(LiveAsrModelBox, settings.LiveAsrModel);
        SelectComboValue(LiveAsrDeviceBox, settings.LiveAsrDevice);
        SelectComboValue(FinalAsrModelBox, settings.FinalAsrModel);
        SelectComboValue(FinalAsrDeviceBox, settings.FinalAsrDevice);
        SelectComboValue(DiarizationModelBox, settings.DiarizationModel);
        SelectComboValue(DiarizationDeviceBox, settings.DiarizationDevice);
        SelectComboValue(SpeakerEmbeddingModelBox, settings.SpeakerEmbeddingModel);
        SelectComboValue(SpeakerEmbeddingDeviceBox, settings.SpeakerEmbeddingDevice);
        LocalAudioCpuThreadsBox.Text = settings.CpuThreads.ToString();
        LocalAudioGpuMemoryLimitBox.Text = settings.GpuMemoryLimitPercent.ToString();
        LocalAudioWhisperBatchSizeBox.Text = settings.WhisperBatchSize.ToString();
        SelectComboValue(LocalAudioMaxConcurrentModelsBox, settings.MaxConcurrentModels.ToString());
        SelectComboValue(LocalAudioWhisperComputeTypeBox, settings.WhisperComputeType);
        LocalAudioCpuFallbackCheckBox.IsChecked = settings.AllowCpuFallback;
    }

    private static void SelectComboValue(ComboBox comboBox, string value)
    {
        comboBox.SelectedValue = value;
        if (comboBox.SelectedItem is null && comboBox.Items.Count > 0)
            comboBox.SelectedIndex = 0;
    }

    private async void SaveLocalAudioExecutionSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!int.TryParse(LocalAudioCpuThreadsBox.Text, out var cpuThreads) || cpuThreads < 1 || cpuThreads > Math.Min(32, Math.Max(1, Environment.ProcessorCount)))
                throw new InvalidOperationException($"Число потоков CPU должно быть от 1 до {Math.Min(32, Math.Max(1, Environment.ProcessorCount))}.");
            if (!int.TryParse(LocalAudioGpuMemoryLimitBox.Text, out var gpuLimit) || gpuLimit is < 10 or > 95)
                throw new InvalidOperationException("Лимит VRAM должен быть от 10 до 95 процентов.");
            if (!int.TryParse(LocalAudioWhisperBatchSizeBox.Text, out var batchSize) || batchSize is < 1 or > 32)
                throw new InvalidOperationException("Размер батча Whisper должен быть от 1 до 32.");
            if (!int.TryParse(LocalAudioMaxConcurrentModelsBox.SelectedValue?.ToString(), out var maxConcurrentModels) || maxConcurrentModels != 1)
                throw new InvalidOperationException("Текущий runtime выполняет тяжёлые этапы последовательно; допустимое значение — 1.");

            var current = await _localAudioSettingsStore.LoadAsync();
            var updated = current with
            {
                LiveAsrModel = LiveAsrModelBox.SelectedValue?.ToString() ?? current.LiveAsrModel,
                LiveAsrDevice = LiveAsrDeviceBox.SelectedValue?.ToString() ?? current.LiveAsrDevice,
                FinalAsrModel = FinalAsrModelBox.SelectedValue?.ToString() ?? current.FinalAsrModel,
                FinalAsrDevice = FinalAsrDeviceBox.SelectedValue?.ToString() ?? current.FinalAsrDevice,
                DiarizationModel = DiarizationModelBox.SelectedValue?.ToString() ?? current.DiarizationModel,
                DiarizationDevice = DiarizationDeviceBox.SelectedValue?.ToString() ?? current.DiarizationDevice,
                SpeakerEmbeddingModel = SpeakerEmbeddingModelBox.SelectedValue?.ToString() ?? current.SpeakerEmbeddingModel,
                SpeakerEmbeddingDevice = SpeakerEmbeddingDeviceBox.SelectedValue?.ToString() ?? current.SpeakerEmbeddingDevice,
                CpuThreads = cpuThreads,
                GpuMemoryLimitPercent = gpuLimit,
                WhisperBatchSize = batchSize,
                MaxConcurrentModels = maxConcurrentModels,
                WhisperComputeType = LocalAudioWhisperComputeTypeBox.SelectedValue?.ToString() ?? current.WhisperComputeType,
                AllowCpuFallback = LocalAudioCpuFallbackCheckBox.IsChecked == true
            };
            await _localAudioSettingsStore.SaveAsync(updated);
            LocalAudioExecutionStatusText.Text = "Настройки сохранены. Уже запущенный runtime не меняется до следующего запуска.";
        }
        catch (Exception exception)
        {
            LocalAudioExecutionStatusText.Text = $"Не удалось сохранить настройки: {exception.Message}";
        }
    }

    private async void SaveLocalAudioHuggingFaceToken_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var token = LocalAudioHuggingFaceTokenBox.Password.Trim();
            await _localAudioHuggingFaceTokenStore.SaveAsync(token);
            LocalAudioHuggingFaceTokenBox.Clear();
            LocalAudioHuggingFaceTokenStatusText.Text = "Hugging Face token сохранён и защищён DPAPI CurrentUser.";
        }
        catch (Exception exception)
        {
            LocalAudioHuggingFaceTokenStatusText.Text = $"Не удалось сохранить Hugging Face token: {exception.Message}";
        }
    }

    private void DeleteLocalAudioHuggingFaceToken_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = System.Windows.MessageBox.Show(
            "Удалить сохранённый Hugging Face token? Локальная диаризация перестанет работать, пока вы не сохраните новый token.",
            "Удаление Hugging Face token", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes) return;
        try
        {
            _localAudioHuggingFaceTokenStore.Delete();
            LocalAudioHuggingFaceTokenBox.Clear();
            LocalAudioHuggingFaceTokenStatusText.Text = "Hugging Face token удалён.";
        }
        catch (Exception exception)
        {
            LocalAudioHuggingFaceTokenStatusText.Text = $"Не удалось удалить token: {exception.Message}";
        }
    }

    private async void InstallLocalAudioRuntime_Click(object sender, RoutedEventArgs e)
    {
        LocalAudioRuntimeStatusText.Text = "Загружаем изолированный Python 3.11.9…";
        try
        {
            var progress = new Progress<long>(bytes =>
                LocalAudioRuntimeStatusText.Text = $"Загружен архив Python: {bytes / 1024 / 1024} MB.");
            var installed = await new LocalAudioRuntimeInstaller().InstallAsync(progress);
            var settings = await _localAudioSettingsStore.LoadAsync();
            await _localAudioSettingsStore.SaveAsync(settings with { PythonExecutable = installed.PythonExecutable });
            LocalAudioRuntimeStatusText.Text = installed.AlreadyInstalled
                ? $"Python {installed.PythonVersion} уже установлен: {installed.PythonExecutable}"
                : $"Python {installed.PythonVersion} установлен и проверен: {installed.PythonExecutable}";
            await RefreshLocalAudioModelStatusAsync(installed.PythonExecutable);
        }
        catch (Exception exception)
        {
            LocalAudioRuntimeStatusText.Text = $"Не удалось установить Python runtime: {exception.Message}";
        }
    }

    private async void CheckLocalAudioRuntime_Click(object sender, RoutedEventArgs e)
    {
        LocalAudioRuntimeStatusText.Text = "Проверяем изолированный runtime…";
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            var health = await new LocalAudioRuntimeClient(settings.PythonExecutable).GetHealthAsync();
            var gpu = await new LocalAudioRuntimeClient(settings.PythonExecutable).GetGpuDiagnosticsAsync();
            LocalAudioRuntimeStatusText.Text =
                $"Runtime {health.RuntimeVersion}; Python {health.PythonVersion}; протокол {health.ProtocolVersion}. " +
                $"GPU: {gpu.GpuName ?? (gpu.NvidiaSmi ? "NVIDIA обнаружена" : "не обнаружена")}; драйвер: {gpu.DriverVersion ?? "нет данных"}; " +
                $"PyTorch CUDA: {(gpu.TorchCudaAvailable is true ? "доступна" : gpu.TorchCudaAvailable is false ? "недоступна" : "PyTorch не установлен")}. " +
                $"Каталог моделей: {health.ModelDirectory}.";
            await RefreshLocalAudioModelStatusAsync(settings.PythonExecutable);
        }
        catch (Exception exception)
        {
            LocalAudioRuntimeStatusText.Text = $"Локальный runtime недоступен: {exception.Message}";
        }
    }

    private async Task RefreshLocalAudioModelStatusAsync(string? pythonExecutable = null)
    {
        try
        {
            var models = await new LocalAudioRuntimeClient(pythonExecutable).ListModelsAsync();
            var model = models.FirstOrDefault();
            LocalAudioModelStatusText.Text = model is null
                ? "Streaming-модель не зарегистрирована."
                : model.Installed
                    ? $"T-one Russian streaming установлена ({model.Provider}, {model.SampleRateHz} Hz): {model.Path}"
                    : "T-one Russian streaming не установлена. Для live-распознавания требуется около 140 MB свободного места.";
        }
        catch (Exception exception)
        {
            LocalAudioModelStatusText.Text = $"Не удалось проверить модель: {exception.Message}";
        }
    }

    private async void InstallLocalAudioModel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            LocalAudioModelStatusText.Text = "Загружаем T-one Russian streaming (около 140 MB)…";
            var settings = await _localAudioSettingsStore.LoadAsync();
            var model = await new LocalAudioRuntimeClient(settings.PythonExecutable)
                .InstallRussianStreamingModelAsync();
            LocalAudioModelStatusText.Text = $"Модель установлена: {model.Path}";
        }
        catch (Exception exception)
        {
            LocalAudioModelStatusText.Text = $"Не удалось установить модель: {exception.Message}";
        }
    }

    private async void RemoveLocalAudioModel_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = System.Windows.MessageBox.Show(
            "Удалить только streaming-модель DayBell T-one? Runtime и другие модели не затрагиваются.",
            "Удаление модели", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes) return;
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            await new LocalAudioRuntimeClient(settings.PythonExecutable).RemoveRussianStreamingModelAsync();
            LocalAudioModelStatusText.Text = "Модель удалена.";
        }
        catch (Exception exception)
        {
            LocalAudioModelStatusText.Text = $"Не удалось удалить модель: {exception.Message}";
        }
    }

    private async void CheckLocalWhisperModel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            var model = await new LocalAudioRuntimeClient(settings.PythonExecutable).GetWhisperModelStatusAsync();
            LocalWhisperStatusText.Text = model.Installed
                ? $"Whisper {model.Id} установлена ({model.Provider}, {model.ComputeType}): {model.Path}"
                : "Whisper small не установлена. Для загрузки модели потребуется интернет и около 500 MB свободного места.";
        }
        catch (Exception exception)
        {
            LocalWhisperStatusText.Text = $"Не удалось проверить Whisper: {exception.Message}";
        }
    }

    private async void InstallLocalWhisperModel_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = System.Windows.MessageBox.Show(
            "Загрузить модель faster-whisper small для локальной русской транскрибации? Модель будет сохранена в каталоге DayBell. Сейчас распознавание выполняется на CPU (int8); серверная обработка записей не меняется.",
            "Установка Whisper small", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (confirmation != MessageBoxResult.Yes) return;
        try
        {
            LocalWhisperStatusText.Text = "Загружаем faster-whisper small из Hugging Face…";
            var settings = await _localAudioSettingsStore.LoadAsync();
            var model = await new LocalAudioRuntimeClient(settings.PythonExecutable).InstallWhisperModelAsync();
            LocalWhisperStatusText.Text = $"Whisper {model.Id} установлена: {model.Path}";
        }
        catch (Exception exception)
        {
            LocalWhisperStatusText.Text = $"Не удалось установить Whisper: {exception.Message}";
        }
    }

    private async void RemoveLocalWhisperModel_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = System.Windows.MessageBox.Show(
            "Удалить только модель Whisper small, установленную DayBell? Записи, транскрипты, streaming-модель и ML-окружение не затрагиваются.",
            "Удаление Whisper", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes) return;
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            await new LocalAudioRuntimeClient(settings.PythonExecutable).RemoveWhisperModelAsync();
            LocalWhisperStatusText.Text = "Модель Whisper small удалена.";
        }
        catch (Exception exception)
        {
            LocalWhisperStatusText.Text = $"Не удалось удалить Whisper: {exception.Message}";
        }
    }

    private async void InstallLocalAudioMlEnvironment_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = System.Windows.MessageBox.Show(
            "Установить изолированное ML-окружение DayBell? Будут загружены PyTorch с CUDA 12.6, faster-whisper, sherpa-onnx, pyannote.audio и SpeechBrain. Потребуется несколько гигабайт свободного места и время на загрузку.",
            "Установка локального ML-окружения", MessageBoxButton.YesNo, MessageBoxImage.Information);
        if (confirmation != MessageBoxResult.Yes) return;

        LocalAudioRuntimeStatusText.Text = "Создаём отдельное виртуальное окружение и устанавливаем закреплённые ML-зависимости. Это может занять продолжительное время…";
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            var client = new LocalAudioRuntimeClient(settings.PythonExecutable);
            var result = await client.InstallMlEnvironmentAsync();
            LocalAudioRuntimeStatusText.Text =
                $"ML-окружение установлено: {result.PythonExecutable}. " +
                $"PyTorch: {result.TorchVersion ?? "не определён"}; CUDA: {(result.CudaAvailable is true ? "доступна" : "не обнаружена")}.";
        }
        catch (Exception exception)
        {
            LocalAudioRuntimeStatusText.Text = $"Не удалось установить ML-окружение: {exception.Message}";
        }
    }

    private async void CheckLocalAudioGpuResources_Click(object sender, RoutedEventArgs e)
    {
        LocalAudioRuntimeStatusText.Text = "Проверяем свободную видеопамять и рассчитываем безопасный режим обработки…";
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            var client = new LocalAudioRuntimeClient(settings.PythonExecutable);
            var gpu = await client.GetGpuResourceStatusAsync();
            var plan = await client.GetGpuPlanAsync("diarization");
            var memory = gpu.TotalVramMb is not null
                ? $"{gpu.FreeVramMb ?? 0} МБ свободно из {gpu.TotalVramMb} МБ"
                : "объём VRAM не определён";
            LocalAudioRuntimeStatusText.Text =
                $"{gpu.Name ?? "GPU не обнаружен"}; CUDA: {(gpu.Available ? "доступна" : "недоступна")}; {memory}. " +
                $"Для диаризации выбран {plan.Device}; безопасный бюджет: {plan.AvailableBudgetMb} МБ. {plan.Reason}";
        }
        catch (Exception exception)
        {
            LocalAudioRuntimeStatusText.Text = $"Не удалось проверить GPU/VRAM: {exception.Message}";
        }
    }

    private async void RemoveLocalAudioMlEnvironment_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = System.Windows.MessageBox.Show(
            "Удалить только виртуальное ML-окружение DayBell? Это освободит место, но не удалит приватный Python runtime, модели, записи или данные PersonalHub.",
            "Удаление ML-окружения", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes) return;
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            await new LocalAudioRuntimeClient(settings.PythonExecutable).RemoveMlEnvironmentAsync();
            LocalAudioRuntimeStatusText.Text = "ML-окружение удалено. Приватный Python runtime и модели сохранены.";
        }
        catch (Exception exception)
        {
            LocalAudioRuntimeStatusText.Text = $"Не удалось удалить ML-окружение: {exception.Message}";
        }
    }

    private async void CheckLocalAudioMlEnvironment_Click(object sender, RoutedEventArgs e)
    {
        LocalAudioRuntimeStatusText.Text = "Проверяем ML-окружение и установленные библиотеки…";
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            var result = await new LocalAudioRuntimeClient(settings.PythonExecutable).GetMlEnvironmentStatusAsync();
            LocalAudioRuntimeStatusText.Text = !result.Installed
                ? "Изолированное ML-окружение ещё не установлено."
                : $"ML-окружение готово: {result.PythonExecutable}. " +
                  $"PyTorch: {result.TorchVersion ?? "не определён"}; CUDA: {(result.CudaAvailable is true ? "доступна" : "не обнаружена")}. " +
                  $"Пакеты: {string.Join(", ", (result.Versions ?? []).Select(pair => $"{pair.Key} {pair.Value}"))}.";
        }
        catch (Exception exception)
        {
            LocalAudioRuntimeStatusText.Text = $"Не удалось проверить ML-окружение: {exception.Message}";
        }
    }

    private void LoadAlarmSounds()
    {
        _loadingAlarmSounds = true;
        try
        {
            var sounds = WindowsAlarmSoundSettings.GetAvailableSounds();
            AlarmSoundBox.ItemsSource = sounds;
            var selectedName = WindowsAlarmSoundSettings.GetSelectedSoundFileName();
            AlarmSoundBox.SelectedItem = sounds.FirstOrDefault(sound =>
                string.Equals(sound.FileName, selectedName, StringComparison.OrdinalIgnoreCase));
            AlarmSoundStatusText.Text = AlarmSoundBox.SelectedItem is null
                ? $"Файл {selectedName} не найден. Будет использован системный сигнал."
                : $"Текущий звук: {selectedName}";
        }
        finally { _loadingAlarmSounds = false; }
    }

    private void AlarmSound_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingAlarmSounds || AlarmSoundBox.SelectedItem is not AlarmSoundOption selected)
            return;

        try
        {
            WindowsAlarmSoundSettings.SaveSelectedSoundFileName(selected.FileName);
            AlarmSoundStatusText.Text = $"Сохранено: {selected.FileName}";
            StopAlarmPreview();
        }
        catch (Exception exception)
        {
            AlarmSoundStatusText.Text = $"Не удалось сохранить звук: {exception.Message}";
            LoadAlarmSounds();
        }
    }

    private void PreviewAlarmSound_Click(object sender, RoutedEventArgs e)
    {
        if (AlarmSoundBox.SelectedItem is not AlarmSoundOption selected)
        {
            AlarmSoundStatusText.Text = "Сначала выберите доступный системный звук.";
            return;
        }

        try
        {
            StopAlarmPreview();
            _previewPlayer = new SoundPlayer(selected.FullPath);
            _previewPlayer.Load();
            _previewPlayer.Play();
            AlarmSoundStatusText.Text = $"Прослушивание: {selected.FileName}";
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            StopAlarmPreview();
            AlarmSoundStatusText.Text = $"Не удалось воспроизвести звук: {exception.Message}";
        }
    }

    private void StopAlarmPreview()
    {
        if (_previewPlayer is null)
            return;

        _previewPlayer.Stop();
        _previewPlayer.Dispose();
        _previewPlayer = null;
    }

    private async Task LoadGoogleCalendarSettingsAsync()
    {
        try
        {
            var settings = await _googleSettingsStore.LoadAsync();
            if (settings is null)
            {
                GoogleCalendarStatusText.Text = "Google Calendar не подключён.";
                return;
            }

            GoogleClientSecretsPathBox.Text = settings.ClientSecretsPath;
            GoogleCalendarProjectionEnabledCheckBox.IsChecked = settings.ProjectionEnabled;
            GoogleCalendarStatusText.Text =
                $"Сохранён календарь «{settings.CalendarName}». Нажмите «Обновить календари», чтобы проверить доступ к аккаунту.";
        }
        catch (Exception exception)
        {
            GoogleCalendarStatusText.Text = $"Не удалось прочитать настройки Google Calendar: {exception.Message}";
        }
    }

    private PersonalHubCredentials ReadManualCredentials() =>
        new(PersonalHubEndpoint.Normalize(BaseUrlBox.Text), TokenBox.Password.Trim());

    private async Task<PersonalHubCredentials> GetCredentialsAsync()
    {
        if (!string.IsNullOrWhiteSpace(TokenBox.Password))
        {
            var manual = ReadManualCredentials();
            await _credentialStore.SaveAsync(manual);
            return await _credentialStore.LoadAsync()
                ?? throw new InvalidOperationException("Не удалось загрузить сохранённые учётные данные.");
        }
        return await _credentialStore.LoadAsync()
            ?? throw new InvalidOperationException("Сначала укажите долгоживущий токен Personal Hub.");
    }

    private async void TestConnection_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusText.Text = "Проверяем доступ к PersonalHub…";
            var credentials = await GetCredentialsAsync();
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            await client.TestConnectionAsync();
            StatusText.Text = "Подключение успешно. Сервер доступен, токен принят.";
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
    }

    private async void LoadSnapshot_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusText.Text = "Загружаем серверный снимок…";
            var credentials = await GetCredentialsAsync();
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            var snapshot = await client.GetSnapshotAsync();
            await _store.InitializeAsync();
            var result = await _store.ApplyServerSnapshotAsync(snapshot.ToDomainSnapshot());
            await _onSnapshotApplied();
            StatusText.Text = $"Синхронизация снимка завершена. Встреч применено: {result.MeetingsApplied}, " +
                $"пропущено из-за локальных изменений: {result.MeetingsSkippedWithPendingMutations}. Серий применено: {result.SeriesApplied}, пропущено: {result.SeriesSkippedWithPendingMutations}.";
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
    }

    private void BrowseGoogleClientSecrets_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите OAuth client secrets для Google Calendar",
            Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            GoogleClientSecretsPathBox.Text = dialog.FileName;
    }

    private async void ConnectGoogleCalendar_Click(object sender, RoutedEventArgs e) =>
        await ConnectAndValidateGoogleCalendarAsync();

    private async void RefreshGoogleCalendars_Click(object sender, RoutedEventArgs e) =>
        await ConnectAndValidateGoogleCalendarAsync();

    private async Task ConnectAndValidateGoogleCalendarAsync()
    {
        try
        {
            var clientSecretsPath = GoogleClientSecretsPathBox.Text.Trim();
            if (!File.Exists(clientSecretsPath))
                throw new FileNotFoundException("Выберите существующий OAuth client secrets JSON для Desktop application.");

            GoogleCalendarStatusText.Text = "Открываем Google OAuth и проверяем доступ к календарям…";
            var credential = await GoogleCalendarAuthorization.AuthorizeAsync(
                clientSecretsPath, _googleTokenDirectory);
            var calendars = await GoogleCalendarAccountService.ListWritableCalendarsAsync(credential);
            if (calendars.Count == 0)
                throw new InvalidOperationException(
                    "Аккаунт авторизован, но не найдено календарей с правами владельца или редактора.");

            var savedSettings = await _googleSettingsStore.LoadAsync();
            var selected = calendars.FirstOrDefault(calendar => calendar.Id == savedSettings?.CalendarId)
                ?? calendars.FirstOrDefault(calendar => calendar.IsPrimary)
                ?? calendars[0];

            _loadingGoogleCalendars = true;
            try
            {
                GoogleCalendarBox.ItemsSource = calendars;
                GoogleCalendarBox.SelectedItem = selected;
            }
            finally { _loadingGoogleCalendars = false; }

            await _googleSettingsStore.SaveAsync(new GoogleCalendarConnectionSettings(
                clientSecretsPath, selected.Id, selected.DisplayName,
                savedSettings?.ProjectionEnabled ?? GoogleCalendarProjectionEnabledCheckBox.IsChecked == true));
            GoogleCalendarStatusText.Text =
                $"Аккаунт проверен. Доступно календарей для записи: {calendars.Count}. Выбран: «{selected.DisplayName}» ({selected.AccessRole}).";
            if (savedSettings?.ProjectionEnabled == true)
            {
                var result = await _syncCalendarProjection();
                GoogleCalendarStatusText.Text +=
                    $" Проекция обновлена: создано {result.Created}, обновлено {result.Updated}, конфликтов {result.Conflicts}.";
            }
        }
        catch (Exception exception)
        {
            GoogleCalendarStatusText.Text = $"Не удалось подключить Google Calendar: {exception.Message}";
        }
    }

    private async void GoogleCalendar_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingGoogleCalendars || GoogleCalendarBox.SelectedItem is not GoogleCalendarInfo selected)
            return;

        try
        {
            var clientSecretsPath = GoogleClientSecretsPathBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(clientSecretsPath)) return;
            var savedSettings = await _googleSettingsStore.LoadAsync();
            var projectionEnabled = savedSettings?.ProjectionEnabled ?? GoogleCalendarProjectionEnabledCheckBox.IsChecked == true;
            await _googleSettingsStore.SaveAsync(new GoogleCalendarConnectionSettings(
                clientSecretsPath, selected.Id, selected.DisplayName, projectionEnabled));
            GoogleCalendarStatusText.Text = $"Выбран календарь «{selected.DisplayName}» ({selected.AccessRole}).";
            if (projectionEnabled)
            {
                var result = await _syncCalendarProjection();
                GoogleCalendarStatusText.Text +=
                    $" Проекция обновлена: создано {result.Created}, обновлено {result.Updated}, конфликтов {result.Conflicts}.";
            }
        }
        catch (Exception exception)
        {
            GoogleCalendarStatusText.Text = $"Не удалось сохранить выбор календаря: {exception.Message}";
        }
    }

    private async void GoogleCalendarProjectionEnabled_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = await _googleSettingsStore.LoadAsync();
            if (settings is null || !File.Exists(settings.ClientSecretsPath))
            {
                GoogleCalendarProjectionEnabledCheckBox.IsChecked = false;
                throw new InvalidOperationException("Сначала подключите Google Calendar и выберите OAuth client secrets JSON.");
            }

            var updated = settings with
            {
                ProjectionEnabled = GoogleCalendarProjectionEnabledCheckBox.IsChecked == true
            };
            await _googleSettingsStore.SaveAsync(updated);
            if (updated.ProjectionEnabled)
            {
                GoogleCalendarStatusText.Text = "Включаем проекцию и выполняем первую синхронизацию…";
                var result = await _syncCalendarProjection();
                GoogleCalendarStatusText.Text =
                    $"Автопроекция включена. Первая синхронизация: создано {result.Created}, " +
                    $"обновлено {result.Updated}, удалено {result.Deleted}, конфликтов {result.Conflicts}.";
            }
            else
            {
                GoogleCalendarStatusText.Text = "Автоматическая проекция приостановлена. Ручная синхронизация остаётся доступна.";
            }
        }
        catch (Exception exception)
        {
            GoogleCalendarProjectionEnabledCheckBox.IsChecked = false;
            GoogleCalendarStatusText.Text = exception.Message;
            var settings = await _googleSettingsStore.LoadAsync();
            if (settings is not null && settings.ProjectionEnabled)
                await _googleSettingsStore.SaveAsync(settings with { ProjectionEnabled = false });
        }
    }

    private async void SyncGoogleCalendarNow_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            GoogleCalendarStatusText.Text = "Синхронизируем подтверждённые события с Google Calendar…";
            var result = await _syncCalendarProjection();
            GoogleCalendarStatusText.Text =
                $"Синхронизация завершена: создано {result.Created}, обновлено {result.Updated}, " +
                $"удалено {result.Deleted}, без изменений {result.Unchanged}, конфликтов {result.Conflicts}.";
        }
        catch (Exception exception)
        {
            GoogleCalendarStatusText.Text = $"Синхронизация не выполнена: {exception.Message}";
        }
    }

    private async void ImportGoogleCalendarEvents_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            GoogleCalendarStatusText.Text = "Ищем события DayBell и проверяем их идентификаторы…";
            var result = await _importCalendarEvents();
            GoogleCalendarStatusText.Text =
                $"Импорт завершён: добавлено {result.Imported}, уже существуют {result.AlreadyPresent}, " +
                $"обычных событий пропущено {result.Ignored}, кандидатов отклонено проверкой {result.Rejected}. " +
                "Новые записи поставлены в обычную очередь PersonalHub.";
        }
        catch (Exception exception)
        {
            GoogleCalendarStatusText.Text = $"Импорт не выполнен: {exception.Message}";
        }
    }

    private async void DisconnectGoogleCalendar_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await new DpapiTokenDataStore(_googleTokenDirectory).ClearAsync();
            await _googleSettingsStore.DeleteAsync();
            _loadingGoogleCalendars = true;
            try
            {
                GoogleCalendarBox.ItemsSource = null;
                GoogleCalendarBox.SelectedItem = null;
            }
            finally { _loadingGoogleCalendars = false; }
            GoogleClientSecretsPathBox.Clear();
            GoogleCalendarProjectionEnabledCheckBox.IsChecked = false;
            GoogleCalendarStatusText.Text = "Google Calendar отключён. OAuth-токены и выбранный календарь удалены с этого компьютера.";
        }
        catch (Exception exception)
        {
            GoogleCalendarStatusText.Text = $"Не удалось отключить Google Calendar: {exception.Message}";
        }
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _credentialStore.SaveAsync(ReadManualCredentials());
            var credentials = await _credentialStore.LoadAsync();
            if (credentials is null) throw new InvalidOperationException("Не удалось сохранить учётные данные.");
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            await client.TestConnectionAsync();
            await _onSnapshotApplied();
            StatusText.Text = "Токен сохранён, подключение проверено, синхронизация запущена.";
        }
        catch (Exception exception) { StatusText.Text = exception.Message; }
    }

    private void StartupEnabled_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var enabled = StartupEnabledCheckBox.IsChecked == true;
            WindowsStartupRegistration.SetEnabled(enabled);
            StartupStatusText.Text = enabled ? "DayBell будет запускаться вместе с Windows." : "Автозапуск отключён.";
        }
        catch (Exception exception)
        {
            StartupEnabledCheckBox.IsChecked = WindowsStartupRegistration.IsEnabled();
            StartupStatusText.Text = $"Не удалось изменить автозапуск: {exception.Message}";
        }
    }

    private void AppearanceMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || AppearanceModeBox.SelectedItem is not ComboBoxItem { Tag: string mode })
            return;
        ThemeManager.SaveMode(mode);
        ThemeManager.Apply(mode);
    }

    private void OpenDiagnosticLogs_Click(object sender, RoutedEventArgs e)
    {
        DiagnosticLog.Write("UI", "Пользователь открыл просмотрщик диагностических логов.");
        var window = new DiagnosticLogWindow { Owner = Window.GetWindow(this) };
        window.ShowDialog();
    }

    private void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        _credentialStore.Delete(); TokenBox.Clear();
        StatusText.Text = "Учётные данные удалены с этого компьютера. Серверную сессию можно отозвать отдельно в PersonalHub.";
    }
}
