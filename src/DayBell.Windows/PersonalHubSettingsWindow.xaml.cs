using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using DayBell.Core.Persistence;
using DayBell.Windows.Sync;
using DayBell.Windows.Runtime;
using DayBell.Windows.Diagnostics;
using Microsoft.Win32;
using ComboBox = System.Windows.Controls.ComboBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using MessageBox = System.Windows.MessageBox;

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
        DiagnosticLogsEnabledCheckBox.IsChecked = DiagnosticLog.IsEnabled;
        AppearanceModeBox.SelectedIndex = ThemeManager.LoadMode() == "Dark" ? 1 : 0;
        SetAccentColor(ThemeManager.LoadAccent(), true);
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
            await LoadHuggingFaceTokenAsync();
            await RefreshMlEnvironmentStatusAsync();
            await RefreshManagedModelStatusesAsync();
        };
    }

    private async Task LoadLocalAudioSettingsAsync()
    {
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            LocalAudioEnabledCheckBox.IsChecked = settings.Enabled;
            LiveAsrEnabledCheckBox.IsChecked = settings.LiveAsrEnabled;
            LiveDiarizationEnabledCheckBox.IsChecked = settings.LiveDiarizationEnabled;
            FinalAsrEnabledCheckBox.IsChecked = settings.FinalAsrEnabled;
            FinalDiarizationEnabledCheckBox.IsChecked = settings.FinalDiarizationEnabled;
            SpeakerEmbeddingEnabledCheckBox.IsChecked =
                settings.FinalDiarizationEnabled && settings.SpeakerEmbeddingEnabled;
            SpeakerEmbeddingEnabledCheckBox.IsEnabled = settings.FinalDiarizationEnabled;
            LoadLocalAudioExecutionControls(settings);
            LocalAudioRuntimeStatusText.Text = settings.Enabled
                ? "Локальная обработка включена. При отсутствии необходимых профилей запись будет обработана через PersonalHub."
                : "Локальный режим выключен. Используется стандартная обработка PersonalHub.";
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
                ? "Локальная обработка включена. При отсутствии необходимых профилей запись будет обработана через PersonalHub."
                : "Локальная обработка отключена. Стандартная отправка записей в PersonalHub остаётся доступной.";
        }
        catch (Exception exception)
        {
            LocalAudioEnabledCheckBox.IsChecked = false;
            LocalAudioRuntimeStatusText.Text = $"Не удалось сохранить настройку: {exception.Message}";
        }
    }

    private void FinalDiarizationEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (SpeakerEmbeddingEnabledCheckBox is null || FinalDiarizationEnabledCheckBox is null) return;
        SpeakerEmbeddingEnabledCheckBox.IsEnabled = FinalDiarizationEnabledCheckBox.IsChecked == true;
        if (!SpeakerEmbeddingEnabledCheckBox.IsEnabled)
            SpeakerEmbeddingEnabledCheckBox.IsChecked = false;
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
        LocalAudioGpuMemoryReserveBox.Text = settings.GpuMemoryReservePercent.ToString();
        LocalAudioWhisperBatchSizeBox.Text = settings.WhisperBatchSize.ToString();
        LocalAudioMaxConcurrentModelsBox.Text = settings.MaxConcurrentModels.ToString();
        LocalAudioWhisperBeamSizeBox.Text = settings.WhisperBeamSize.ToString();
        LocalAudioWhisperWorkersBox.Text = settings.WhisperWorkers.ToString();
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
            if (!int.TryParse(LocalAudioCpuThreadsBox.Text, out var cpuThreads) || cpuThreads < 1)
                throw new InvalidOperationException("Число потоков CPU должно быть положительным целым числом.");
            if (!int.TryParse(LocalAudioGpuMemoryReserveBox.Text, out var gpuReserve) || gpuReserve is < 0 or > 100)
                throw new InvalidOperationException("Резерв VRAM должен быть от 0 до 100 процентов.");
            if (!int.TryParse(LocalAudioWhisperBatchSizeBox.Text, out var batchSize) || batchSize < 1)
                throw new InvalidOperationException("Размер батча Whisper должен быть положительным целым числом.");
            if (!int.TryParse(LocalAudioMaxConcurrentModelsBox.Text, out var maxConcurrentModels) || maxConcurrentModels < 0)
                throw new InvalidOperationException("Число одновременных обработок должно быть неотрицательным целым числом (0 — без ограничения).");
            if (!int.TryParse(LocalAudioWhisperBeamSizeBox.Text, out var whisperBeamSize) || whisperBeamSize < 1)
                throw new InvalidOperationException("Beam size Whisper должен быть положительным целым числом.");
            if (!int.TryParse(LocalAudioWhisperWorkersBox.Text, out var whisperWorkers) || whisperWorkers < 1)
                throw new InvalidOperationException("Workers Whisper должно быть положительным целым числом.");

            if (SpeakerEmbeddingEnabledCheckBox.IsChecked == true &&
                FinalDiarizationEnabledCheckBox.IsChecked != true)
                throw new InvalidOperationException("ECAPA требует включённую финальную диаризацию pyannote.");

            var current = await _localAudioSettingsStore.LoadAsync();
            var updated = current with
            {
                LiveAsrEnabled = LiveAsrEnabledCheckBox.IsChecked == true,
                LiveDiarizationEnabled = LiveDiarizationEnabledCheckBox.IsChecked == true,
                FinalAsrEnabled = FinalAsrEnabledCheckBox.IsChecked == true,
                FinalDiarizationEnabled = FinalDiarizationEnabledCheckBox.IsChecked == true,
                SpeakerEmbeddingEnabled = SpeakerEmbeddingEnabledCheckBox.IsChecked == true,
                LiveAsrModel = LiveAsrModelBox.SelectedValue?.ToString() ?? current.LiveAsrModel,
                LiveAsrDevice = LiveAsrDeviceBox.SelectedValue?.ToString() ?? current.LiveAsrDevice,
                FinalAsrModel = FinalAsrModelBox.SelectedValue?.ToString() ?? current.FinalAsrModel,
                FinalAsrDevice = FinalAsrDeviceBox.SelectedValue?.ToString() ?? current.FinalAsrDevice,
                DiarizationModel = DiarizationModelBox.SelectedValue?.ToString() ?? current.DiarizationModel,
                DiarizationDevice = DiarizationDeviceBox.SelectedValue?.ToString() ?? current.DiarizationDevice,
                SpeakerEmbeddingModel = SpeakerEmbeddingModelBox.SelectedValue?.ToString() ?? current.SpeakerEmbeddingModel,
                SpeakerEmbeddingDevice = SpeakerEmbeddingDeviceBox.SelectedValue?.ToString() ?? current.SpeakerEmbeddingDevice,
                CpuThreads = cpuThreads,
                GpuMemoryReservePercent = gpuReserve,
                WhisperBatchSize = batchSize,
                MaxConcurrentModels = maxConcurrentModels,
                WhisperBeamSize = whisperBeamSize,
                WhisperWorkers = whisperWorkers,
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
    private async void InstallLocalAudioRuntime_Click(object sender, RoutedEventArgs e)
    {
        InstallLocalAudioRuntimeButton.IsEnabled = false;
        CheckLocalAudioRuntimeButton.IsEnabled = false;
        InstallLocalAudioModelButton.IsEnabled = false;
        try
        {
            LocalAudioRuntimeStatusText.Text = "Подготавливаем установку Python 3.11.9…";
            var progress = new Progress<long>(bytes =>
            {
                LocalAudioRuntimeStatusText.Text =
                    $"Скачиваем официальный установщик Python… {bytes / 1024d / 1024d:F1} MB";
            });
            var result = await new LocalAudioRuntimeInstaller().InstallAsync(progress);
            var settings = await _localAudioSettingsStore.LoadAsync();
            await _localAudioSettingsStore.SaveAsync(settings with { PythonExecutable = result.PythonExecutable });

            LocalAudioRuntimeStatusText.Text = result.AlreadyInstalled
                ? $"Python Runtime уже установлен: {result.PythonVersion}. Проверяем доступность…"
                : $"Python {result.PythonVersion} установлен и проверен. Проверяем локальный runtime…";

            var client = new LocalAudioRuntimeClient(result.PythonExecutable);
            var health = await client.GetHealthAsync();
            LocalAudioRuntimeStatusText.Text =
                $"Python {result.PythonVersion}; runtime {health.RuntimeVersion}; протокол {health.ProtocolVersion}. " +
                $"Каталог моделей: {health.ModelDirectory}.";
            await RefreshLocalAudioModelStatusAsync(result.PythonExecutable);
            await RefreshManagedModelStatusesAsync();
        }
        catch (Exception exception)
        {
            LocalAudioRuntimeStatusText.Text = $"Не удалось установить Python Runtime: {exception.Message}";
        }
        finally
        {
            InstallLocalAudioRuntimeButton.IsEnabled = true;
            CheckLocalAudioRuntimeButton.IsEnabled = true;
            InstallLocalAudioModelButton.IsEnabled = true;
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
            await RefreshManagedModelStatusesAsync();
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
        var confirmation = MessageBox.Show(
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

    private async Task LoadHuggingFaceTokenAsync()
    {
        try
        {
            var token = await new LocalAudioHuggingFaceTokenStore().LoadAsync();
            if (!string.IsNullOrWhiteSpace(token))
            {
                HuggingFaceTokenBox.Password = token;
                HuggingFaceTokenStatusText.Text = "Токен сохранён в DPAPI для текущего пользователя Windows.";
            }
            else
            {
                HuggingFaceTokenStatusText.Text = "Токен не сохранён. Для скачивания pyannote потребуется read token Hugging Face.";
            }
        }
        catch (Exception exception)
        {
            HuggingFaceTokenStatusText.Text = $"Не удалось прочитать Hugging Face token: {exception.Message}";
        }
    }

    private async void SaveHuggingFaceToken_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await new LocalAudioHuggingFaceTokenStore().SaveAsync(HuggingFaceTokenBox.Password);
            HuggingFaceTokenStatusText.Text = "Токен зашифрован и сохранён для текущего пользователя Windows.";
        }
        catch (Exception exception)
        {
            HuggingFaceTokenStatusText.Text = $"Не удалось сохранить token: {exception.Message}";
        }
    }

    private async void InstallLiveDependencies_Click(object sender, RoutedEventArgs e)
        => await InstallDependencyProfileAsync("live");

    private async void InstallAsrDependencies_Click(object sender, RoutedEventArgs e)
        => await InstallDependencyProfileAsync("asr");

    private async void InstallSpeakerDependencies_Click(object sender, RoutedEventArgs e)
        => await InstallDependencyProfileAsync("speaker");

    private async Task InstallDependencyProfileAsync(string profile)
    {
        CheckMlEnvironmentButton.IsEnabled = false;
        SetDependencyProfileActionsEnabled(false);
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            if (string.IsNullOrWhiteSpace(settings.PythonExecutable) || !File.Exists(settings.PythonExecutable))
                throw new InvalidOperationException("Сначала установите Python Runtime во вкладке «Локальное аудио».");

            var label = profile switch
            {
                "live" => "Live-транскрибация (NumPy + sherpa-onnx)",
                "asr" => "распознавание аудио (faster-whisper + PyAV)",
                "speaker" => "анализ спикеров (PyTorch + pyannote + SpeechBrain + DIART)",
                _ => profile
            };
            MlEnvironmentStatusText.Text = $"Устанавливаем профиль «{label}». Остальные профили не затрагиваются…";
            await new LocalAudioRuntimeClient(settings.PythonExecutable)
                .InstallDependencyProfileAsync(profile);
            await RefreshMlEnvironmentStatusAsync();
            await RefreshManagedModelStatusesAsync();
        }
        catch (Exception exception)
        {
            MlEnvironmentStatusText.Text = $"Не удалось установить профиль {profile}: {exception.Message}";
        }
        finally
        {
            CheckMlEnvironmentButton.IsEnabled = true;
            SetDependencyProfileActionsEnabled(true);
        }
    }

    private void SetDependencyProfileActionsEnabled(bool enabled)
    {
        InstallLiveDependenciesButton.IsEnabled = enabled;
        RemoveLiveDependenciesButton.IsEnabled = enabled;
        InstallAsrDependenciesButton.IsEnabled = enabled;
        RemoveAsrDependenciesButton.IsEnabled = enabled;
        InstallSpeakerDependenciesButton.IsEnabled = enabled;
        RemoveSpeakerDependenciesButton.IsEnabled = enabled;
    }

    private async void CheckMlEnvironment_Click(object sender, RoutedEventArgs e)
    {
        CheckMlEnvironmentButton.IsEnabled = false;
        try { await RefreshMlEnvironmentStatusAsync(); }
        finally { CheckMlEnvironmentButton.IsEnabled = true; }
    }

    private async Task RefreshMlEnvironmentStatusAsync()
    {
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            var status = await new LocalAudioRuntimeClient(settings.PythonExecutable).GetDependencyProfilesAsync();
            MlEnvironmentStatusText.Text = FormatDependencyProfiles(status);
        }
        catch (Exception exception)
        {
            MlEnvironmentStatusText.Text = $"Не удалось проверить профили зависимостей: {exception.Message}";
        }
    }

    private async void RemoveLiveDependencies_Click(object sender, RoutedEventArgs e)
        => await RemoveDependencyProfileAsync("live");

    private async void RemoveAsrDependencies_Click(object sender, RoutedEventArgs e)
        => await RemoveDependencyProfileAsync("asr");

    private async void RemoveSpeakerDependencies_Click(object sender, RoutedEventArgs e)
        => await RemoveDependencyProfileAsync("speaker");

    private async Task RemoveDependencyProfileAsync(string profile)
    {
        var label = profile switch { "live" => "Live", "asr" => "распознавания аудио", "speaker" => "анализа спикеров", _ => profile };
        var confirmation = MessageBox.Show(
            $"Удалить только профиль зависимостей «{label}»? Остальные профили, веса моделей, Python Runtime и пользовательские данные останутся.",
            "Удаление профиля", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes) return;
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            await new LocalAudioRuntimeClient(settings.PythonExecutable).RemoveDependencyProfileAsync(profile);
            await RefreshMlEnvironmentStatusAsync();
        }
        catch (Exception exception)
        {
            MlEnvironmentStatusText.Text = $"Не удалось удалить профиль {profile}: {exception.Message}";
        }
    }

    private static string FormatDependencyProfiles(System.Text.Json.JsonElement status)
    {
        if (!status.TryGetProperty("profiles", out var profiles))
            return "Runtime не вернул список профилей зависимостей.";
        var labels = new[] { ("live", "Live"), ("asr", "Распознавание аудио"), ("speaker", "Анализ спикеров") };
        var lines = new List<string>();
        foreach (var (key, label) in labels)
        {
            if (!profiles.TryGetProperty(key, out var profile)) continue;
            var installing = profile.TryGetProperty("installing", out var installingValue) && installingValue.ValueKind == System.Text.Json.JsonValueKind.True;
            var installed = profile.TryGetProperty("installed", out var value) && value.ValueKind == System.Text.Json.JsonValueKind.True;
            var source = profile.TryGetProperty("source", out var sourceValue) && sourceValue.ValueKind == System.Text.Json.JsonValueKind.String
                ? sourceValue.GetString() : null;
            var error = profile.TryGetProperty("error", out var errorValue) && errorValue.ValueKind != System.Text.Json.JsonValueKind.Null
                ? errorValue.ToString() : null;
            lines.Add($"{label}: {(installing ? "устанавливается…" : installed ? "готов" : "не установлен/неполон")}" +
                (!installing && source == "legacy" ? " (старое общее окружение)" : string.Empty) +
                (!installing && !string.IsNullOrWhiteSpace(error) ? $" — {error}" : string.Empty));
            if (key == "speaker")
            {
                var diartInstalled = profile.TryGetProperty("diart_installed", out var diartInstalledValue)
                    && diartInstalledValue.ValueKind == System.Text.Json.JsonValueKind.True;
                var diartAvailable = profile.TryGetProperty("diart_available", out var diartAvailableValue)
                    && diartAvailableValue.ValueKind == System.Text.Json.JsonValueKind.True;
                var diartError = profile.TryGetProperty("diart_error", out var diartErrorValue)
                    && diartErrorValue.ValueKind != System.Text.Json.JsonValueKind.Null
                    ? diartErrorValue.ToString() : null;
                lines.Add("Live DIART: " + (!installed ? "требуется профиль анализа спикеров"
                    : diartAvailable ? "готова (CUDA при запуске live-сессии)"
                    : diartInstalled ? $"установлена, но несовместима: {diartError ?? "ошибка импорта"}"
                    : "не установлена — нажмите «Установить профиль анализа спикеров»"));
            }
        }
        return string.Join(Environment.NewLine, lines);
    }

    private async void RefreshManagedModels_Click(object sender, RoutedEventArgs e)
        => await RefreshManagedModelStatusesAsync();

    private async Task RefreshManagedModelStatusesAsync()
    {
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            var models = await new LocalAudioRuntimeClient(settings.PythonExecutable).ListManagedModelsAsync();
            var whisperId = FinalAsrModelBox.SelectedValue?.ToString() ?? settings.FinalAsrModel;
            var whisper = models.FirstOrDefault(model => model.Id == whisperId);
            var diarization = models.FirstOrDefault(model => model.Id == settings.DiarizationModel);
            var speaker = models.FirstOrDefault(model => model.Id == settings.SpeakerEmbeddingModel);

            WhisperModelStatusText.Text = FormatManagedModelStatus(whisper);
            DiarizationModelStatusText.Text = FormatManagedModelStatus(diarization);
            SpeakerModelStatusText.Text = FormatManagedModelStatus(speaker);
            ManagedModelsOperationStatusText.Text = "Статусы обновлены. Наличие весов не означает, что соответствующий этап локального inference уже включён.";
        }
        catch (Exception exception)
        {
            ManagedModelsOperationStatusText.Text = $"Не удалось проверить каталог моделей: {exception.Message}";
        }
    }

    private static string FormatManagedModelStatus(LocalAudioManagedModelStatus? model)
    {
        if (model is null) return "Модель не найдена в каталоге.";
        var size = model.EstimatedSizeGb.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        return model.Installed
            ? $"Установлена · {model.Name} · {model.Path}"
            : $"Не загружена · около {size} GB · {model.Repository}";
    }

    private async Task RunManagedModelOperationAsync(string modelId, bool install)
    {
        try
        {
            var settings = await _localAudioSettingsStore.LoadAsync();
            var client = new LocalAudioRuntimeClient(settings.PythonExecutable);
            if (install)
            {
                ManagedModelsOperationStatusText.Text = $"Подготавливаем загрузчик и скачиваем {modelId}. Это может занять несколько минут…";
                string? token = null;
                if (modelId == "pyannote-speaker-diarization-community-1")
                {
                    token = await new LocalAudioHuggingFaceTokenStore().LoadAsync();
                    if (string.IsNullOrWhiteSpace(token))
                        throw new InvalidOperationException("Сначала сохраните Hugging Face token. Также примите условия pyannote Community-1 на странице модели.");
                }
                var model = await client.InstallManagedModelAsync(modelId, token);
                ManagedModelsOperationStatusText.Text = $"{model.Name} успешно загружена: {model.Path}";
            }
            else
            {
                var confirmation = MessageBox.Show(
                    $"Удалить локальную модель {modelId}? Это не затронет Python Runtime и другие модели.",
                    "Удаление модели", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirmation != MessageBoxResult.Yes) return;
                await client.RemoveManagedModelAsync(modelId);
                ManagedModelsOperationStatusText.Text = $"Модель {modelId} удалена.";
            }
            await RefreshManagedModelStatusesAsync();
        }
        catch (Exception exception)
        {
            ManagedModelsOperationStatusText.Text = $"Операция с моделью не выполнена: {exception.Message}";
        }
    }

    private async void InstallWhisperModel_Click(object sender, RoutedEventArgs e)
    {
        var modelId = FinalAsrModelBox.SelectedValue?.ToString() ?? "faster-whisper-large-v3-turbo";
        await RunManagedModelOperationAsync(modelId, install: true);
    }

    private async void RemoveWhisperModel_Click(object sender, RoutedEventArgs e)
    {
        var modelId = FinalAsrModelBox.SelectedValue?.ToString() ?? "faster-whisper-large-v3-turbo";
        await RunManagedModelOperationAsync(modelId, install: false);
    }

    private async void InstallDiarizationModel_Click(object sender, RoutedEventArgs e)
        => await RunManagedModelOperationAsync("pyannote-speaker-diarization-community-1", install: true);

    private async void RemoveDiarizationModel_Click(object sender, RoutedEventArgs e)
        => await RunManagedModelOperationAsync("pyannote-speaker-diarization-community-1", install: false);

    private async void InstallSpeakerModel_Click(object sender, RoutedEventArgs e)
        => await RunManagedModelOperationAsync("speechbrain-spkrec-ecapa-voxceleb", install: true);

    private async void RemoveSpeakerModel_Click(object sender, RoutedEventArgs e)
        => await RunManagedModelOperationAsync("speechbrain-spkrec-ecapa-voxceleb", install: false);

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


    private bool _updatingAccentColor, _selectingAccentSpectrum;
    private double _accentSaturation=.62, _accentBrightness=.88;
    private void AccentColorButton_Click(object sender,RoutedEventArgs e)
    {
        if(!AccentColorPopup.IsOpen){SetAccentColor(ThemeManager.LoadAccent(),true);AccentColorPopup.IsOpen=true;}
        else AccentColorPopup.IsOpen=false;
    }
    private void AccentHueSlider_MouseUp(object sender,MouseButtonEventArgs e)=>PersistAccentColor();
    private void AccentHueSlider_KeyUp(object sender,KeyEventArgs e)=>PersistAccentColor();
    private void AccentHueSlider_ValueChanged(object sender,RoutedPropertyChangedEventArgs<double> e)
    {
        if(_updatingAccentColor||!IsLoaded)return;
        AccentHueSurface.Background=new SolidColorBrush(HsvToColor(AccentHueSlider.Value,1,1)); UpdateAccentFromSpectrum();
    }
    private void AccentSpectrum_MouseDown(object sender,MouseButtonEventArgs e){_selectingAccentSpectrum=true;AccentSaturationValueBorder.CaptureMouse();UpdateAccentSpectrumSelection(e);}
    private void AccentSpectrum_MouseMove(object sender,MouseEventArgs e){if(_selectingAccentSpectrum&&e.LeftButton==MouseButtonState.Pressed)UpdateAccentSpectrumSelection(e);}
    private void AccentSpectrum_MouseUp(object sender,MouseButtonEventArgs e){UpdateAccentSpectrumSelection(e);_selectingAccentSpectrum=false;AccentSaturationValueBorder.ReleaseMouseCapture();PersistAccentColor();}
    private void UpdateAccentSpectrumSelection(MouseEventArgs e)
    {
        var p=e.GetPosition(AccentSaturationValueBorder);
        _accentSaturation=Math.Clamp(p.X/Math.Max(1,AccentSaturationValueBorder.ActualWidth),0,1);
        _accentBrightness=1-Math.Clamp(p.Y/Math.Max(1,AccentSaturationValueBorder.ActualHeight),0,1);
        AccentColorSelector.Margin=new Thickness(_accentSaturation*AccentSaturationValueBorder.ActualWidth-6,(1-_accentBrightness)*AccentSaturationValueBorder.ActualHeight-6,0,0);
        UpdateAccentFromSpectrum();
    }
    private void AccentPreset_Click(object sender,RoutedEventArgs e){if((sender as FrameworkElement)?.Tag is string hex)SetAccentColor(hex,true);}
    private void AccentHexBox_TextChanged(object sender,TextChangedEventArgs e){if(!_updatingAccentColor&&IsLoaded&&TryParseAccent(AccentHexBox.Text,out var color))SetAccentColor(color,true,false);}
    private void AccentHexBox_LostFocus(object sender,RoutedEventArgs e){if(TryParseAccent(AccentHexBox.Text,out var color))SetAccentColor(color,true);}
    private void SetAccentColor(string hex,bool updateHue){if(TryParseAccent(hex,out var color))SetAccentColor(color,updateHue);}
    private void SetAccentColor(Color color,bool updateHue,bool updateHex=true,bool persist=true)
    {
        var(h,s,v)=ColorToHsv(color);_accentSaturation=s;_accentBrightness=v;_updatingAccentColor=true;
        if(updateHue)AccentHueSlider.Value=h;
        if(updateHex)AccentHexBox.Text=$"#{color.R:X2}{color.G:X2}{color.B:X2}";
        var brush=new SolidColorBrush(color);AccentColorSwatch.Fill=brush;AccentColorPreview.Background=brush;
        AccentColorHexLabel.Text=$"#{color.R:X2}{color.G:X2}{color.B:X2}";
        AccentHueSurface.Background=new SolidColorBrush(HsvToColor(AccentHueSlider.Value,1,1));
        AccentColorSelector.Margin=new Thickness(_accentSaturation*Math.Max(1,AccentSaturationValueBorder.ActualWidth)-6,(1-_accentBrightness)*Math.Max(1,AccentSaturationValueBorder.ActualHeight)-6,0,0);
        _updatingAccentColor=false;
        if(IsLoaded){var mode=ThemeManager.LoadMode();var hex=$"#{color.R:X2}{color.G:X2}{color.B:X2}";ThemeManager.Apply(mode,hex);if(persist)ThemeManager.SaveSettings(mode,hex);}
    }
    private void UpdateAccentFromSpectrum()=>SetAccentColor(HsvToColor(AccentHueSlider.Value,_accentSaturation,_accentBrightness),false,persist:false);
    private void PersistAccentColor(){if(!TryParseAccent(AccentHexBox.Text,out var color))return;ThemeManager.SaveSettings(ThemeManager.LoadMode(),$"#{color.R:X2}{color.G:X2}{color.B:X2}");}
    private static Color HsvToColor(double h,double s,double v)
    {
        var c=v*s;var x=c*(1-Math.Abs((h/60d%2)-1));var m=v-c;
        (double r,double g,double b)=h switch{<60=>(c,x,0d),<120=>(x,c,0d),<180=>(0d,c,x),<240=>(0d,x,c),<300=>(x,0d,c),_=>(c,0d,x)};
        return Color.FromRgb((byte)Math.Round((r+m)*255),(byte)Math.Round((g+m)*255),(byte)Math.Round((b+m)*255));
    }
    private static (double Hue,double Saturation,double Value) ColorToHsv(Color c)
    {
        var r=c.R/255d;var g=c.G/255d;var b=c.B/255d;var max=Math.Max(r,Math.Max(g,b));var min=Math.Min(r,Math.Min(g,b));var d=max-min;
        var h=d==0?0:max==r?60*(((g-b)/d)%6):max==g?60*(((b-r)/d)+2):60*(((r-g)/d)+4);if(h<0)h+=360;
        return(h,max==0?0:d/max,max);
    }
    private static bool TryParseAccent(string? value,out Color color)
    {
        color=default;if(string.IsNullOrWhiteSpace(value))return false;
        try{var parsed=ColorConverter.ConvertFromString(value.Trim());if(parsed is not Color result||result.A!=255)return false;color=result;return true;}catch{return false;}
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
        if (!IsLoaded || AppearanceModeBox.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        var accent=ThemeManager.LoadAccent();
        ThemeManager.SaveSettings(mode,accent);
        ThemeManager.Apply(mode,accent);
    }

    private void DiagnosticLogsEnabled_Click(object sender, RoutedEventArgs e)
    {
        var enabled = DiagnosticLogsEnabledCheckBox.IsChecked == true;
        try
        {
            DiagnosticLog.SetEnabled(enabled);
        }
        catch (Exception exception)
        {
            DiagnosticLogsEnabledCheckBox.IsChecked = DiagnosticLog.IsEnabled;
            MessageBox.Show(
                $"Не удалось изменить настройку диагностических логов: {exception.Message}",
                "Диагностические логи",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void CopyDiagnosticLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var log = DiagnosticLog.ReadAll();
            if (string.IsNullOrWhiteSpace(log))
            {
                MessageBox.Show(Window.GetWindow(this), "В диагностическом журнале пока нет записей.",
                    "Диагностические логи", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            System.Windows.Clipboard.SetText(log);
            MessageBox.Show(Window.GetWindow(this), "Диагностический журнал скопирован в буфер обмена.",
                "Диагностические логи", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("Diagnostics.Clipboard", "Failed to copy diagnostic log to clipboard.", exception);
            MessageBox.Show(Window.GetWindow(this), $"Не удалось скопировать журнал: {exception.Message}",
                "Диагностические логи", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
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
