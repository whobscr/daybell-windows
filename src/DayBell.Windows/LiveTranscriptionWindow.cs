using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DayBell.Windows.Runtime;
using DayBell.Windows.Sync;
using System.IO;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfButton = System.Windows.Controls.Button;
using WpfBrush = System.Windows.Media.Brush;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfThickness = System.Windows.Thickness;

namespace DayBell.Windows;

public sealed class LiveTranscriptionWindow : Window
{
    private readonly WpfComboBox _meetingPicker = new() { MinWidth = 360, Margin = new WpfThickness(0, 0, 0, 10), DisplayMemberPath = "Display" };
    private readonly WpfCheckBox _microphone = new() { Content = "Микрофон (устройство по умолчанию)", IsChecked = true, Margin = new WpfThickness(0, 0, 0, 8) };
    private readonly WpfCheckBox _systemAudio = new() { Content = "Системный звук", IsChecked = true, Margin = new WpfThickness(0, 0, 0, 4) };
    private readonly WpfComboBox _microphoneDevice = new() { MinWidth = 360, Margin = new WpfThickness(22, 0, 0, 8), DisplayMemberPath = "Display" };
    private readonly WpfComboBox _systemDevice = new() { MinWidth = 360, Margin = new WpfThickness(22, 0, 0, 10), DisplayMemberPath = "Display" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new WpfThickness(0, 8, 0, 8) };
    private readonly StackPanel _speakerPanel = new() { Orientation = WpfOrientation.Vertical, Margin = new WpfThickness(0, 0, 0, 10) };
    private readonly Dictionary<string, string> _speakerNames = new();
    private readonly Dictionary<string, List<TextBlock>> _speakerOccurrenceLabels = new();
    private readonly List<LiveSpeakerUpdate> _speakerSegments = new();
    private readonly List<LiveTranscriptLine> _transcriptLines = new();
    private readonly WpfTextBox _transcript = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        FontSize = 15,
        Padding = new WpfThickness(14),
        BorderThickness = new WpfThickness(0)
    };
    private readonly WpfButton _start = new() { Content = "Начать", MinWidth = 100, Padding = new WpfThickness(14, 8, 14, 8), Margin = new WpfThickness(0, 0, 8, 0) };
    private readonly WpfButton _pause = new() { Content = "Пауза", MinWidth = 100, Padding = new WpfThickness(14, 8, 14, 8), Margin = new WpfThickness(0, 0, 8, 0), IsEnabled = false };
    private readonly WpfButton _stop = new() { Content = "Завершить", MinWidth = 100, Padding = new WpfThickness(14, 8, 14, 8), IsEnabled = false };
    private readonly WpfButton _retry = new() { Content = "Повторить сохранение", MinWidth = 150, Padding = new WpfThickness(14, 8, 14, 8), Margin = new WpfThickness(8, 0, 0, 0), IsEnabled = false };
    private LocalAudioStreamingSession? _session;
    private WasapiLiveAudioCapture? _capture;
    private Task? _captureTask;
    private CancellationTokenSource? _captureCancellation;
    private string _partial = "";
    private LiveAudioWavRecorder? _recorder;
    private string? _recordingPath;
    private Guid? _occurrenceId;
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials"));
    private DateTimeOffset _sessionStartedAt;
    private bool _closing;
    private bool _stopping;

    public LiveTranscriptionWindow()
    {
        Title = "DayBell — живая транскрибация";
        Width = 900;
        Height = 680;
        MinWidth = 620;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = System.Windows.Application.Current.TryFindResource("DayBellBackground") as WpfBrush ?? WpfBrushes.White;
        Foreground = System.Windows.Application.Current.TryFindResource("DayBellText") as WpfBrush ?? WpfBrushes.Black;

        var root = new DockPanel { Margin = new WpfThickness(22) };
        var controls = new StackPanel();
        controls.Children.Add(new TextBlock
        {
            Text = "Потоковое распознавание речи",
            FontSize = 21,
            FontWeight = FontWeights.SemiBold,
            Foreground = System.Windows.Application.Current.TryFindResource("DayBellText") as WpfBrush ?? WpfBrushes.Black
        });
        controls.Children.Add(new TextBlock
        {
            Text = "Выберите микрофон и устройство вывода. Системный звук захватывается целиком с выбранного устройства, а не из отдельного приложения.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new WpfThickness(0, 5, 0, 12),
            Foreground = System.Windows.Application.Current.TryFindResource("DayBellMuted") as WpfBrush ?? WpfBrushes.Gray
        });
        controls.Children.Add(new TextBlock { Text = "Встреча PersonalHub", Margin = new WpfThickness(0, 0, 0, 4), FontWeight = FontWeights.SemiBold });
        controls.Children.Add(_meetingPicker);
        controls.Children.Add(_microphone);
        controls.Children.Add(_microphoneDevice);
        controls.Children.Add(_systemAudio);
        controls.Children.Add(_systemDevice);
        _microphone.Checked += (_, _) => _microphoneDevice.IsEnabled = true;
        _microphone.Unchecked += (_, _) => _microphoneDevice.IsEnabled = false;
        _systemAudio.Checked += (_, _) => _systemDevice.IsEnabled = true;
        _systemAudio.Unchecked += (_, _) => _systemDevice.IsEnabled = false;
        var buttons = new StackPanel { Orientation = WpfOrientation.Horizontal, Margin = new WpfThickness(0, 4, 0, 0) };
        buttons.Children.Add(_start);
        buttons.Children.Add(_pause);
        buttons.Children.Add(_stop);
        buttons.Children.Add(_retry);
        _retry.Click += async (_, _) =>
        {
            if (_recordingPath is null || _occurrenceId is null || !File.Exists(_recordingPath)) return;
            _retry.IsEnabled = false;
            await FinalizeAndSubmitAsync(_occurrenceId.Value, _recordingPath);
        };
        var copyButton = new WpfButton
        {
            Content = "Копировать",
            MinWidth = 100,
            Padding = new WpfThickness(14, 8, 14, 8),
            Margin = new WpfThickness(8, 0, 0, 0)
        };
        buttons.Children.Add(copyButton);
        copyButton.Click += (_, _) =>
        {
            var transcript = BuildTranscriptText();
            if (!string.IsNullOrWhiteSpace(transcript))
                System.Windows.Clipboard.SetText(transcript);
        };
        controls.Children.Add(buttons);
        controls.Children.Add(_status);
        controls.Children.Add(new TextBlock { Text = "Обнаруженные голоса (предварительно)", FontWeight = FontWeights.SemiBold, Margin = new WpfThickness(0, 0, 0, 4) });
        controls.Children.Add(new ScrollViewer { Content = _speakerPanel, MaxHeight = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        DockPanel.SetDock(controls, Dock.Top);
        root.Children.Add(controls);
        root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = System.Windows.Application.Current.TryFindResource("DayBellCard") as WpfBrush ?? WpfBrushes.WhiteSmoke,
            Child = _transcript
        });
        Content = root;

        _start.Click += Start_Click;
        _pause.Click += PauseResume_Click;
        _stop.Click += Stop_Click;
        _status.Text = "Выберите встречу. Для запуска нужен включённый локальный режим, ML-окружение и модель T-one.";
        Loaded += async (_, _) => { LoadAudioDevices(); await LoadMeetingsAsync(); };
        Closing += Window_Closing;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        _start.IsEnabled = false;
        try
        {
            if (_meetingPicker.SelectedItem is not LiveMeetingOption meeting)
                throw new InvalidOperationException("Выберите встречу PersonalHub, к которой будет прикреплён транскрипт.");
            _occurrenceId = meeting.Id;
            if (_microphone.IsChecked != true && _systemAudio.IsChecked != true)
                throw new InvalidOperationException("Выберите хотя бы один источник аудио.");

            var settings = await new LocalAudioProcessingSettingsStore().LoadAsync();
            if (!settings.Enabled)
                throw new InvalidOperationException("Сначала включите локальную обработку в настройках DayBell.");
            var runtime = new LocalAudioRuntimeClient(settings.PythonExecutable);
            var environment = await runtime.GetMlEnvironmentStatusAsync();
            if (!environment.Installed)
                throw new InvalidOperationException("ML-окружение не установлено или повреждено. Проверьте его в настройках локальной обработки.");
            var models = await runtime.ListModelsAsync();
            if (!models.Any(x => x.Id == LocalAudioRuntimeClient.RussianStreamingModelId && x.Installed))
                throw new InvalidOperationException("Модель T-one Russian streaming не установлена. Установите её в настройках локальной обработки.");

            _status.Text = "Загружаем потоковую модель…";
            if (settings.LiveAsrModel != LocalAudioRuntimeClient.RussianStreamingModelId)
                throw new InvalidOperationException("Выбранная модель live ASR пока не поддерживается runtime.");
            if (settings.LiveAsrDevice != "cpu")
                throw new InvalidOperationException("T-one streaming ASR в текущей сборке работает только на CPU.");
            _session = await LocalAudioStreamingSession.StartAsync(settings.PythonExecutable, settings);
            _sessionStartedAt = DateTimeOffset.UtcNow;
            var recordingDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "live-recordings");
            Directory.CreateDirectory(recordingDirectory);
            _recordingPath = Path.Combine(recordingDirectory, $"live-{_occurrenceId:N}-{Guid.NewGuid():N}.wav");
            _recorder = new LiveAudioWavRecorder(_recordingPath);
            await StartCaptureAsync();
            _microphone.IsEnabled = false;
            _systemAudio.IsEnabled = false;
            _microphoneDevice.IsEnabled = false;
            _systemDevice.IsEnabled = false;
            _meetingPicker.IsEnabled = false;
            _start.Content = "Запущено";
            _pause.IsEnabled = true;
            _stop.IsEnabled = true;
            _speakerPanel.Children.Clear();
            _speakerNames.Clear();
            _speakerOccurrenceLabels.Clear();
            _speakerSegments.Clear();
            _transcriptLines.Clear();
            _partial = "";
            RenderTranscript();
            _status.Text = "Идёт распознавание. Метки голосов предварительные; финальная диаризация выполняется после остановки.";
        }
        catch (Exception exception)
        {
            await StopSessionAsync();
            _start.IsEnabled = true;
            _start.Content = "Начать";
            _microphone.IsEnabled = true;
            _systemAudio.IsEnabled = true;
            _microphoneDevice.IsEnabled = _microphone.IsChecked == true;
            _systemDevice.IsEnabled = _systemAudio.IsChecked == true;
            _meetingPicker.IsEnabled = true;
            _pause.IsEnabled = false;
            _stop.IsEnabled = false;
            _status.Text = $"Не удалось начать транскрибацию: {exception.Message}";
        }
    }

    private async Task StartCaptureAsync()
    {
        _captureCancellation = new CancellationTokenSource();
        var microphoneDevice = _microphoneDevice.SelectedItem as AudioDeviceOption;
        var systemDevice = _systemDevice.SelectedItem as AudioDeviceOption;
        _capture = new WasapiLiveAudioCapture(_microphone.IsChecked == true, _systemAudio.IsChecked == true,
            microphoneDevice?.Id, systemDevice?.Id);
        _capture.CaptureError += exception => Dispatcher.InvokeAsync(() =>
            _status.Text = $"Ошибка захвата аудио: {exception.Message}");
        await _capture.StartAsync();
        var capture = _capture;
        var session = _session!;
        var cancellation = _captureCancellation.Token;
        _captureTask = Task.Run(async () =>
        {
            await foreach (var frame in capture.Frames.ReadAllAsync(cancellation))
            {
                _recorder?.Write(frame);
                var update = await session.SendAudioAsync(frame, cancellationToken: cancellation);
                await Dispatcher.InvokeAsync(() => ApplyUpdate(update));
            }
        }, cancellation);
    }

    private void ApplyUpdate(LiveTranscriptionUpdate update)
    {
        foreach (var speaker in update.SpeakerUpdates) ApplySpeakerUpdate(speaker);
        if (!string.IsNullOrWhiteSpace(update.FinalText))
        {
            AppendFinalText(update.FinalText, update.AudioTimeSeconds);
            _partial = "";
        }
        else
        {
            _partial = update.PartialText;
        }
        RenderTranscript();
    }

    private void ApplySpeakerUpdate(LiveSpeakerUpdate speaker)
    {
        if (!string.IsNullOrWhiteSpace(speaker.Error))
        {
            _status.Text = $"Не удалось определить голос: {speaker.Error}";
            return;
        }
        if (string.IsNullOrWhiteSpace(speaker.SpeakerId)) return;
        _speakerSegments.Add(speaker);
        foreach (var line in _transcriptLines.Where(x => x.SpeakerId is null && IsSpeakerTimeMatch(x.AudioTimeSeconds, speaker)))
            line.SpeakerId = speaker.SpeakerId;
        var isNew = !_speakerNames.ContainsKey(speaker.SpeakerId);
        if (isNew)
        {
            _speakerNames[speaker.SpeakerId] = string.IsNullOrWhiteSpace(speaker.Label) ? speaker.SpeakerId : speaker.Label;
            _speakerOccurrenceLabels[speaker.SpeakerId] = new List<TextBlock>();
        }
        var row = new StackPanel { Orientation = WpfOrientation.Horizontal, Margin = new WpfThickness(0, 2, 0, 2) };
        row.Children.Add(new TextBlock
        {
            Text = $"{FormatSpeakerTime(speaker.StartSeconds)}–{FormatSpeakerTime(speaker.EndSeconds)}",
            Width = 112,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (isNew)
        {
            var editor = new WpfTextBox
            {
                Text = _speakerNames[speaker.SpeakerId],
                Tag = speaker.SpeakerId,
                Width = 180,
                Padding = new WpfThickness(6, 3, 6, 3),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            editor.TextChanged += (_, _) =>
            {
                if (editor.Tag is string id)
                {
                    _speakerNames[id] = editor.Text;
                    foreach (var label in _speakerOccurrenceLabels[id]) label.Text = editor.Text;
                    RenderTranscript();
                }
            };
            row.Children.Add(editor);
        }
        else
        {
            var label = new TextBlock
            {
                Text = _speakerNames[speaker.SpeakerId],
                VerticalAlignment = VerticalAlignment.Center
            };
            _speakerOccurrenceLabels[speaker.SpeakerId].Add(label);
            row.Children.Add(label);
        }
        row.Children.Add(new TextBlock
        {
            Text = speaker.Similarity is double score ? $"  сходство {score:F2}" : (isNew ? "  новый голос" : ""),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = System.Windows.Application.Current.TryFindResource("DayBellMuted") as WpfBrush ?? WpfBrushes.Gray
        });
        _speakerPanel.Children.Add(row);
        RenderTranscript();
    }

    private static string FormatSpeakerTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)time.TotalMinutes:00}:{time.Seconds:00}";
    }

    private void AppendFinalText(string text, double audioTimeSeconds)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (audioTimeSeconds <= 0)
            audioTimeSeconds = Math.Max(0, (DateTimeOffset.UtcNow - _sessionStartedAt).TotalSeconds);
        var line = new LiveTranscriptLine { AudioTimeSeconds = audioTimeSeconds, Text = text };
        var match = _speakerSegments
            .Where(x => IsSpeakerTimeMatch(audioTimeSeconds, x))
            .OrderBy(x => Math.Abs(audioTimeSeconds - x.EndSeconds))
            .FirstOrDefault();
        if (match is not null) line.SpeakerId = match.SpeakerId;
        _transcriptLines.Add(line);
        RenderTranscript();
    }

    private static bool IsSpeakerTimeMatch(double audioTimeSeconds, LiveSpeakerUpdate speaker) =>
        audioTimeSeconds >= Math.Max(0, speaker.StartSeconds - 0.5) &&
        audioTimeSeconds <= speaker.EndSeconds + 1.5;

    private string BuildTranscriptText()
    {
        var builder = new StringBuilder();
        foreach (var line in _transcriptLines)
        {
            builder.Append('[').Append(FormatSpeakerTime(line.AudioTimeSeconds)).Append("] ");
            if (line.SpeakerId is not null && _speakerNames.TryGetValue(line.SpeakerId, out var speakerName))
                builder.Append('[').Append(speakerName).Append("] ");
            builder.AppendLine(line.Text);
        }
        builder.Append(_partial);
        return builder.ToString();
    }

    private void RenderTranscript()
    {
        _transcript.Text = BuildTranscriptText();
        _transcript.CaretIndex = _transcript.Text.Length;
        _transcript.ScrollToEnd();
    }

    private async void PauseResume_Click(object sender, RoutedEventArgs e)
    {
        _pause.IsEnabled = false;
        try
        {
            if (_capture is not null)
            {
                await StopCaptureAsync();
                _pause.Content = "Продолжить";
                _status.Text = "Пауза. Сессия распознавания сохранена; новые аудиоданные не поступают.";
            }
            else
            {
                await StartCaptureAsync();
                _pause.Content = "Пауза";
                _status.Text = "Распознавание продолжено.";
            }
        }
        catch (Exception exception)
        {
            _status.Text = $"Не удалось изменить состояние захвата: {exception.Message}";
        }
        finally { _pause.IsEnabled = _session is not null; }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        _stop.IsEnabled = false;
        await StopSessionAsync();
        _start.IsEnabled = true;
        _start.Content = "Начать";
        _pause.IsEnabled = false;
        _pause.Content = "Пауза";
        _microphone.IsEnabled = true;
        _systemAudio.IsEnabled = true;
        _microphoneDevice.IsEnabled = _microphone.IsChecked == true;
        _systemDevice.IsEnabled = _systemAudio.IsChecked == true;
        _meetingPicker.IsEnabled = true;
        _stop.IsEnabled = false;
        _status.Text = "Транскрибация завершена. Текст остался в этом окне.";
    }

    private async Task StopCaptureAsync()
    {
        var capture = _capture;
        _capture = null;
        // Complete the capture channel first and let every already-written audio frame
        // receive its matching sidecar response before sending live.stop. Cancelling an
        // in-flight JSON-lines request could leave an unread response and desynchronize
        // the request/response stream.
        if (capture is not null) await capture.DisposeAsync();
        if (_captureTask is not null)
        {
            try { await _captureTask; }
            catch (OperationCanceledException) { }
            catch (Exception exception) { _status.Text = $"Ошибка обработки аудиопотока: {exception.Message}"; }
        }
        _captureTask = null;
        _captureCancellation?.Cancel();
        _captureCancellation?.Dispose();
        _captureCancellation = null;
    }

    private async Task StopSessionAsync()
    {
        if (_stopping) return;
        _stopping = true;
        try
        {
            await StopCaptureAsync();
            if (_recorder is not null)
            {
                await _recorder.DisposeAsync();
                _recorder = null;
            }
            if (_session is not null)
            {
                var session = _session;
                _session = null;
                try
                {
                    var finalUpdate = await session.StopAsync();
                    ApplyUpdate(finalUpdate);
                    _partial = "";
                    RenderTranscript();
                }
                catch (Exception exception)
                {
                    _status.Text = $"Не удалось завершить live-сессию: {exception.Message}";
                }
                finally { await session.DisposeAsync(); }
            }
            if (_recordingPath is not null && File.Exists(_recordingPath) && _occurrenceId is Guid occurrenceId)
                await FinalizeAndSubmitAsync(occurrenceId, _recordingPath);
        }
        finally { _stopping = false; }
    }

    private void LoadAudioDevices()
    {
        try
        {
            var microphones = new List<AudioDeviceOption> { new(null, "По умолчанию Windows") };
            microphones.AddRange(WasapiLiveAudioCapture.EnumerateCaptureDevices()
                .Select(x => new AudioDeviceOption(x.Id, x.Name)));
            var outputs = new List<AudioDeviceOption> { new(null, "По умолчанию Windows") };
            outputs.AddRange(WasapiLiveAudioCapture.EnumerateRenderDevices()
                .Select(x => new AudioDeviceOption(x.Id, x.Name)));
            _microphoneDevice.ItemsSource = microphones;
            _systemDevice.ItemsSource = outputs;
            _microphoneDevice.SelectedIndex = 0;
            _systemDevice.SelectedIndex = 0;
            _microphoneDevice.IsEnabled = _microphone.IsChecked == true;
            _systemDevice.IsEnabled = _systemAudio.IsChecked == true;
        }
        catch (Exception exception)
        {
            _microphoneDevice.IsEnabled = false;
            _systemDevice.IsEnabled = false;
            _status.Text = $"Не удалось получить список аудиоустройств Windows: {exception.Message}";
        }
    }

    private sealed record AudioDeviceOption(string? Id, string Display);

    private async Task LoadMeetingsAsync()
    {
        try
        {
            var credentials = await _credentialStore.LoadAsync()
                ?? throw new InvalidOperationException("Сначала подключите PersonalHub в настройках DayBell.");
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            var meetings = await client.GetMeetingsAsync();
            var options = meetings.Where(x => x.DeletedAt is null && !x.Cancelled)
                .OrderByDescending(x => x.StartsAt).Take(100)
                .Select(x => new LiveMeetingOption(x.Id, $"{x.StartsAt.ToLocalTime():dd.MM.yyyy HH:mm} · {x.Title}"))
                .ToArray();
            _meetingPicker.ItemsSource = options;
            if (options.Length > 0) _meetingPicker.SelectedIndex = 0;
            var recordingDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "live-recordings");
            if (Directory.Exists(recordingDirectory))
            {
                foreach (var candidate in Directory.GetFiles(recordingDirectory, "live-*.wav")
                             .OrderBy(File.GetLastWriteTimeUtc))
                {
                    var parts = Path.GetFileNameWithoutExtension(candidate).Split('-');
                    if (parts.Length < 3 || !Guid.TryParse(parts[1], out var pendingOccurrence))
                        continue;
                    try
                    {
                        // A hard process termination can interrupt the final WAV header
                        // update. Repair and validate the durable PCM payload before
                        // exposing the recording to the normal final-processing pipeline.
                        LiveAudioWavRecorder.RecoverInterruptedRecording(candidate);
                        _recordingPath = candidate;
                        _occurrenceId = pendingOccurrence;
                        var match = options.FirstOrDefault(x => x.Id == pendingOccurrence);
                        if (match is not null) _meetingPicker.SelectedItem = match;
                        _retry.IsEnabled = true;
                        _status.Text = "Найдена восстановленная live-запись. Аудио сохранено локально; нажмите «Повторить сохранение», чтобы выполнить финальную обработку и отправить результат.";
                        return;
                    }
                    catch (Exception recoveryError)
                    {
                        _status.Text = $"Не удалось восстановить live-запись {Path.GetFileName(candidate)}: {recoveryError.Message}";
                    }
                }
            }
            _status.Text = options.Length == 0 ? "В PersonalHub нет доступных встреч." : $"Выберите встречу и источники звука. Найдено встреч: {options.Length}.";
        }
        catch (Exception exception) { _status.Text = $"Не удалось загрузить встречи из PersonalHub: {exception.Message}"; _start.IsEnabled = false; }
    }

    private async Task FinalizeAndSubmitAsync(Guid occurrenceId, string audioPath)
    {
        try
        {
            _status.Text = "Финальная обработка: faster-whisper, pyannote Community-1 и ECAPA…";
            var credentials = await _credentialStore.LoadAsync() ?? throw new InvalidOperationException("PersonalHub credentials are unavailable.");
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            var processor = new LocalAudioRecordingProcessor();
            var outcome = await processor.ProcessAsync(occurrenceId, audioPath, client);
            File.Delete(audioPath);
            _recordingPath = null;
            _retry.IsEnabled = false;
            _status.Text = outcome.TranscriptId is Guid id ? $"Транскрипт сохранён в PersonalHub ({id}). Сервер запустил асинхронный AI-анализ." : "Результат уже обработан ранее. Временное аудио удалено.";
        }
        catch (LocalAudioSubmissionPendingException exception)
        {
            _retry.IsEnabled = true;
            _status.Text = exception.Message + " Зашифрованный результат сохранён; исходный WAV оставлен локально для повторной отправки.";
        }
        catch (Exception exception)
        {
            _retry.IsEnabled = true;
            _status.Text = $"Не удалось прикрепить транскрипт: {exception.Message} Исходный live WAV сохранён локально: {audioPath}";
        }
    }

    private sealed class LiveTranscriptLine
    {
        public double AudioTimeSeconds { get; init; }
        public string Text { get; init; } = "";
        public string? SpeakerId { get; set; }
    }

    private sealed record LiveMeetingOption(Guid Id, string Display);
    private async void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        _closing = true;
        await StopSessionAsync();
        Close();
    }
}
