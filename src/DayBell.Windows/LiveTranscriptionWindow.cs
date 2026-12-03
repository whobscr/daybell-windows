using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DayBell.Windows.Runtime;
using DayBell.Windows.Diagnostics;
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
    private readonly WpfCheckBox _microphone = new() { Content = "Микрофон", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly WpfComboBox _microphoneDevicePicker = new() { MinWidth = 280, Margin = new WpfThickness(12, 0, 0, 0), DisplayMemberPath = "Name" };
    private readonly WpfCheckBox _systemAudio = new() { Content = "Системный звук", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly WpfComboBox _systemDevicePicker = new() { MinWidth = 280, Margin = new WpfThickness(12, 0, 0, 0), DisplayMemberPath = "Name" };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new WpfThickness(0, 8, 0, 8) };
    private readonly WpfTextBox _diagnostics = new()
    {
        IsReadOnly = true,
        AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontFamily = new System.Windows.Media.FontFamily("Consolas"),
        FontSize = 11,
        Padding = new WpfThickness(8),
        BorderThickness = new WpfThickness(1)
    };
    private readonly WpfButton _showDiagnostics = new() { Content = "Журнал", Padding = new WpfThickness(12, 8, 12, 8), Margin = new WpfThickness(8, 0, 0, 0), ToolTip = "Показать журнал обработки" };
    private readonly Grid _diagnosticsOverlay = new() { Visibility = Visibility.Collapsed };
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
    private readonly WpfButton _start = CreateTransportButton("M 2,1 L 14,9 L 2,17 Z", "Начать запись");
    private readonly WpfButton _pause = CreateTransportButton("M 3,2 H 7 V 16 H 3 Z M 11,2 H 15 V 16 H 11 Z", "Пауза", false);
    private readonly WpfButton _stop = CreateTransportButton("M 3,3 H 15 V 15 H 3 Z", "Завершить запись", false);
    private readonly WpfButton _retry = new() { Visibility = Visibility.Collapsed, IsEnabled = false };
    private readonly WpfButton _queueToggle = new() { Content = "Очередь (0)", MinWidth = 110, Padding = new WpfThickness(14, 8, 14, 8), Margin = new WpfThickness(8, 0, 0, 0), IsEnabled = true };
    private readonly Border _queuePanel = new() { Width = 340, Padding = new WpfThickness(12), Margin = new WpfThickness(12, 0, 0, 0), Visibility = Visibility.Collapsed };
    private readonly StackPanel _queueRows = new();
    private readonly LiveRecordingQueueService _recordingQueue;
    private readonly StringBuilder _finalized = new();
    private LocalAudioStreamingSession? _session;
    private WasapiLiveAudioCapture? _capture;
    private Task? _captureTask;
    private Task? _recordingTask;
    private CancellationTokenSource? _captureCancellation;
    private string _partial = "";
    private LiveAudioWavRecorder? _recorder;
    private string? _recordingPath;
    private Guid? _occurrenceId;
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials"));
    private DateTimeOffset _sessionStartedAt;
    private bool _stopping;
    private Task? _stopSessionTask;
    private bool _useLocalTranscription = true;
    private readonly System.Windows.Threading.DispatcherTimer _audioDeviceRefreshTimer =
        new(System.Windows.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private string? _lastDefaultMicrophoneId;
    private string? _lastDefaultOutputId;
    private string _lastMicrophoneInventory = "";
    private string _lastOutputInventory = "";
    private bool _updatingAudioDevices;
    private readonly SemaphoreSlim _captureReconfigureLock = new(1, 1);
    private readonly string _processingStatePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DayBell", "live-transcription-state.json");
    private Guid? _trackedOccurrenceId;
    private Guid? _trackedTranscriptionJobId;
    private Guid? _trackedIntelligenceJobId;
    private Guid? _trackedTranscriptId;
    private CancellationTokenSource? _jobTrackingCancellation;
    private Task? _jobTrackingTask;
    private bool _windowInitialized;
    private bool _meetingsLoaded;
    private bool _processingStateRestored;
    private Guid? _requestedOccurrenceId;
    private string? _requestedMeetingDisplay;

    public LiveTranscriptionWindow(Guid? initialOccurrenceId = null, string? initialMeetingDisplay = null)
    {
        _requestedOccurrenceId = initialOccurrenceId;
        _requestedMeetingDisplay = initialMeetingDisplay;
        Title = "DayBell — живая транскрибация";
        Width = 900;
        Height = 680;
        MinWidth = 620;
        MinHeight = 440;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        // Use dynamic palette resources so this independently-created window follows theme changes.
        SetResourceReference(BackgroundProperty, "DayBellSurface");
        SetResourceReference(ForegroundProperty, "DayBellText");
        _transcript.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "DayBellCard");
        _transcript.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "DayBellText");

        var root = new Grid { Margin = new WpfThickness(22) };
        root.SetResourceReference(System.Windows.Controls.Panel.BackgroundProperty, "DayBellSurface");
        var mainLayout = new DockPanel();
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
            Text = "Выберите источники. Системный звук захватывается целиком с устройства вывода Windows, а не из отдельного приложения.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new WpfThickness(0, 5, 0, 12),
            Foreground = System.Windows.Application.Current.TryFindResource("DayBellMuted") as WpfBrush ?? WpfBrushes.Gray
        });
        controls.Children.Add(new TextBlock { Text = "Встреча PersonalHub", Margin = new WpfThickness(0, 0, 0, 4), FontWeight = FontWeights.SemiBold });
        controls.Children.Add(_meetingPicker);
        controls.Children.Add(CreateDeviceRow(_microphone, _microphoneDevicePicker));
        controls.Children.Add(CreateDeviceRow(_systemAudio, _systemDevicePicker));
        var buttons = new StackPanel { Orientation = WpfOrientation.Horizontal, Margin = new WpfThickness(0, 4, 0, 0) };
        buttons.Children.Add(_start);
        buttons.Children.Add(_pause);
        buttons.Children.Add(_stop);
        buttons.Children.Add(_queueToggle);
        _queueToggle.Click += (_, _) => _queuePanel.Visibility = _queuePanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        buttons.Children.Add(_showDiagnostics);
        _showDiagnostics.Click += (_, _) => _diagnosticsOverlay.Visibility = Visibility.Visible;
        controls.Children.Add(buttons);
        controls.Children.Add(_status);
        DockPanel.SetDock(controls, Dock.Top);
        mainLayout.Children.Add(controls);
        var queueLayout = new DockPanel();
        var queueHeader = new TextBlock { Text = "Очередь записей", FontWeight = FontWeights.SemiBold, FontSize = 16, Margin = new WpfThickness(0, 0, 0, 8) };
        DockPanel.SetDock(queueHeader, Dock.Top);
        queueLayout.Children.Add(queueHeader);
        queueLayout.Children.Add(new ScrollViewer { Content = _queueRows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        _queuePanel.Child = queueLayout;
        _queuePanel.SetResourceReference(Border.BackgroundProperty, "DayBellCard");
        DockPanel.SetDock(_queuePanel, Dock.Right);
        mainLayout.Children.Add(_queuePanel);
        mainLayout.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = System.Windows.Application.Current.TryFindResource("DayBellCard") as WpfBrush ?? WpfBrushes.WhiteSmoke,
            Child = _transcript
        });
        root.Children.Add(mainLayout);

        // Keep the diagnostic log in a dismissible overlay without taking space from the live transcript.
        _diagnostics.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "DayBellReadOnly");
        _diagnostics.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "DayBellText");
        _diagnostics.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "DayBellLine");
        _diagnosticsOverlay.Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0));
        var logPanel = new Border
        {
            Margin = new WpfThickness(18),
            Padding = new WpfThickness(12),
            CornerRadius = new CornerRadius(10),
            Background = System.Windows.Application.Current.TryFindResource("DayBellSurface") as WpfBrush ?? WpfBrushes.White,
            BorderBrush = System.Windows.Application.Current.TryFindResource("DayBellLine") as WpfBrush ?? WpfBrushes.Gray,
            BorderThickness = new WpfThickness(1),
            MaxWidth = 1100,
            MaxHeight = 900,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        var logLayout = new DockPanel();
        var logHeader = new DockPanel { LastChildFill = false, Margin = new WpfThickness(0, 0, 0, 10) };
        var logTitle = new TextBlock { Text = "Журнал обработки", FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(logTitle, Dock.Left);
        logHeader.Children.Add(logTitle);
        var logActions = new StackPanel { Orientation = WpfOrientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var copyLogButton = CreateOverlayIconButton("M 5,3 H 14 V 14 H 5 Z M 2,6 H 1 V 17 H 11 V 16", "Копировать журнал");
        copyLogButton.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_diagnostics.Text))
                System.Windows.Clipboard.SetText(_diagnostics.Text);
        };
        var closeLogButton = CreateOverlayIconButton("M 3,3 L 15,15 M 15,3 L 3,15", "Закрыть журнал");
        closeLogButton.Click += (_, _) => _diagnosticsOverlay.Visibility = Visibility.Collapsed;
        logActions.Children.Add(copyLogButton);
        logActions.Children.Add(closeLogButton);
        DockPanel.SetDock(logActions, Dock.Right);
        logHeader.Children.Add(logActions);
        DockPanel.SetDock(logHeader, Dock.Top);
        logLayout.Children.Add(logHeader);
        logLayout.Children.Add(_diagnostics);
        logPanel.Child = logLayout;
        _diagnosticsOverlay.Children.Add(logPanel);
        Panel.SetZIndex(_diagnosticsOverlay, 100);
        root.Children.Add(_diagnosticsOverlay);
        Content = root;

        _recordingQueue = new LiveRecordingQueueService(_credentialStore);
        _recordingQueue.Changed += RefreshQueuePanel;
        _recordingQueue.Diagnostic += (level, message) =>
        {
            if (!Dispatcher.CheckAccess())
                _ = Dispatcher.InvokeAsync(() => AppendDiagnostic(level, message, persist: false));
            else
                AppendDiagnostic(level, message, persist: false);
        };
        RefreshQueuePanel();
        _meetingPicker.SelectionChanged += (_, _) =>
        {
            if (_meetingPicker.SelectedItem is LiveMeetingOption selectedMeeting)
            {
                _requestedOccurrenceId = selectedMeeting.Id;
                _requestedMeetingDisplay = selectedMeeting.Display;
            }
        };
        _start.Click += Start_Click;
        _pause.Click += PauseResume_Click;
        _stop.Click += Stop_Click;
        SetStatus("Выберите встречу. Для запуска нужен включённый локальный режим, ML-окружение и модель T-one.");
        _microphoneDevicePicker.SelectionChanged += (_, _) => OnAudioSelectionChanged();
        _systemDevicePicker.SelectionChanged += (_, _) => OnAudioSelectionChanged();
        _microphone.Checked += (_, _) => OnAudioSelectionChanged();
        _microphone.Unchecked += (_, _) => OnAudioSelectionChanged();
        _systemAudio.Checked += (_, _) => OnAudioSelectionChanged();
        _systemAudio.Unchecked += (_, _) => OnAudioSelectionChanged();
        Loaded += async (_, _) =>
        {
            if (!_windowInitialized)
            {
                _windowInitialized = true;
                LoadAudioDevices();
                _audioDeviceRefreshTimer.Tick += (_, _) => RefreshAudioDevicesIfChanged();
                await LoadMeetingsAsync();
                await RestoreProcessingStateAsync();
            }
            _audioDeviceRefreshTimer.Start();
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                _audioDeviceRefreshTimer.Stop();
                return;
            }

            _audioDeviceRefreshTimer.Start();
            if (_windowInitialized && _processingStateRestored &&
                _trackedOccurrenceId is Guid occurrenceId &&
                _trackedTranscriptionJobId is not null &&
                (_jobTrackingTask is null || _jobTrackingTask.IsCompleted))
            {
                AppendDiagnostic("INFO", "Окно снова открыто; проверяем актуальный статус серверных задач.");
                StartProcessingJobTracking(
                    occurrenceId, _trackedTranscriptionJobId, _trackedIntelligenceJobId, _trackedTranscriptId);
            }
        };
        Closing += Window_Closing;
    }

    public bool TrySelectMeeting(Guid occurrenceId, string display)
    {
        if (_meetingPicker.SelectedItem is LiveMeetingOption selected && selected.Id == occurrenceId)
            return true;

        if (_stopping || _stopSessionTask is { IsCompleted: false } ||
            _capture is not null || _recorder is not null || _session is not null || _recordingPath is not null)
            return false;

        _requestedOccurrenceId = occurrenceId;
        _requestedMeetingDisplay = display;
        if (!_meetingsLoaded)
            return true;

        var options = (_meetingPicker.ItemsSource as IEnumerable<LiveMeetingOption>)?.ToList() ?? [];
        var target = options.FirstOrDefault(x => x.Id == occurrenceId);
        if (target is null)
        {
            target = new LiveMeetingOption(occurrenceId, display);
            options.Add(target);
            _meetingPicker.ItemsSource = options;
        }
        _meetingPicker.SelectedItem = target;
        _start.IsEnabled = true;
        SetStatus($"Выбрана встреча: {target.Display}. Запись можно начать вручную.");
        return true;
    }

    private void SetStatus(string message)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => SetStatus(message));
            return;
        }

        _status.Text = message;
        AppendDiagnostic("INFO", message);
        if (_processingStateRestored)
            PersistProcessingState();
    }

    private void LogException(string context, Exception exception)
    {
        var details = $"{context}{Environment.NewLine}{exception}";
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => AppendDiagnostic("ERROR", details));
            return;
        }
        AppendDiagnostic("ERROR", details);
    }

    private void AppendDiagnostic(string level, string message, bool persist = true)
    {
        var entry = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}] [{level}] {message}{Environment.NewLine}";
        _diagnostics.AppendText(entry);
        // The recognition journal must survive closing/reopening the window and app.
        // Persist every entry (including the full exception text written by LogException)
        // to the diagnostics journal so local-processing failures remain inspectable
        // after the automatic server fallback has started.
        if (persist)
            DiagnosticLog.Write($"Recognition/{level}", message);
        // Keep the in-window log bounded during long recording sessions.
        const int maxCharacters = 180_000;
        if (_diagnostics.Text.Length > maxCharacters)
            _diagnostics.Text = _diagnostics.Text[^maxCharacters..];
        _diagnostics.CaretIndex = _diagnostics.Text.Length;
        _diagnostics.ScrollToEnd();
    }

    private static WpfButton CreateOverlayIconButton(string geometry, string tooltip)
    {
        var icon = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometry),
            Width = 17,
            Height = 17,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            IsHitTestVisible = false
        };
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "DayBellText");
        var button = new WpfButton
        {
            Content = icon,
            Width = 36,
            Height = 34,
            Padding = new WpfThickness(8),
            Margin = new WpfThickness(6, 0, 0, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        button.ToolTip = tooltip;
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private static void SetTransportIcon(WpfButton button, string geometry, string tooltip)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometry),
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            IsHitTestVisible = false
        };
        path.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "DayBellText");
        button.Content = path;
        button.ToolTip = tooltip;
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
    }

    private static WpfButton CreateTransportButton(string geometry, string tooltip, bool enabled = true)
    {
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(geometry),
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            IsHitTestVisible = false
        };
        path.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "DayBellText");
        var button = new WpfButton
        {
            Content = path,
            ToolTip = tooltip,
            Width = 42,
            Height = 38,
            Padding = new WpfThickness(0),
            Margin = new WpfThickness(0, 0, 8, 0),
            IsEnabled = enabled,
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center
        };
        System.Windows.Automation.AutomationProperties.SetName(button, tooltip);
        return button;
    }

    private static DockPanel CreateDeviceRow(WpfCheckBox checkBox, WpfComboBox picker)
    {
        var row = new DockPanel { LastChildFill = true, Margin = new WpfThickness(0, 0, 0, 8) };
        DockPanel.SetDock(checkBox, Dock.Left);
        row.Children.Add(checkBox);
        row.Children.Add(picker);
        return row;
    }

    private void LoadAudioDevices()
    {
        RefreshAudioDevices(force: true);
    }

    private void RefreshAudioDevicesIfChanged()
    {
        try
        {
            var microphones = WasapiLiveAudioCapture.EnumerateCaptureDevices();
            var outputs = WasapiLiveAudioCapture.EnumerateRenderDevices();
            var defaultMicrophone = WasapiLiveAudioCapture.GetDefaultCaptureDeviceId();
            var defaultOutput = WasapiLiveAudioCapture.GetDefaultRenderDeviceId();
            var microphoneSignature = string.Join("\n", microphones.Select(x => $"{x.Id}\t{x.Name}"));
            var outputSignature = string.Join("\n", outputs.Select(x => $"{x.Id}\t{x.Name}"));

            if (microphoneSignature == _lastMicrophoneInventory &&
                outputSignature == _lastOutputInventory &&
                defaultMicrophone == _lastDefaultMicrophoneId &&
                defaultOutput == _lastDefaultOutputId)
                return;

            RefreshAudioDevices(force: true, microphones, outputs, defaultMicrophone, defaultOutput);
        }
        catch (Exception exception)
        {
            LogException("Не удалось обновить список аудиоустройств Windows.", exception);
            SetStatus($"Не удалось обновить список аудиоустройств Windows: {exception.Message}");
        }
    }

    private void RefreshAudioDevices(
        bool force,
        IReadOnlyList<AudioEndpointInfo>? microphones = null,
        IReadOnlyList<AudioEndpointInfo>? outputs = null,
        string? defaultMicrophone = null,
        string? defaultOutput = null)
    {
        try
        {
            microphones ??= WasapiLiveAudioCapture.EnumerateCaptureDevices();
            outputs ??= WasapiLiveAudioCapture.EnumerateRenderDevices();
            defaultMicrophone ??= WasapiLiveAudioCapture.GetDefaultCaptureDeviceId();
            defaultOutput ??= WasapiLiveAudioCapture.GetDefaultRenderDeviceId();

            var previousMicrophone = (_microphoneDevicePicker.SelectedItem as AudioEndpointInfo)?.Id;
            var previousOutput = (_systemDevicePicker.SelectedItem as AudioEndpointInfo)?.Id;
            _updatingAudioDevices = true;
            var followMicrophoneDefault = previousMicrophone is null || previousMicrophone == _lastDefaultMicrophoneId;
            var followOutputDefault = previousOutput is null || previousOutput == _lastDefaultOutputId;

            _microphoneDevicePicker.ItemsSource = microphones;
            var selectedMicrophone = microphones.FirstOrDefault(x => x.Id == previousMicrophone);
            if (selectedMicrophone is null || (followMicrophoneDefault && defaultMicrophone != _lastDefaultMicrophoneId))
                selectedMicrophone = microphones.FirstOrDefault(x => x.Id == defaultMicrophone) ?? microphones.FirstOrDefault();
            _microphoneDevicePicker.SelectedItem = selectedMicrophone;
            _microphone.IsEnabled = microphones.Count > 0;
            _microphoneDevicePicker.IsEnabled = microphones.Count > 0;
            if (microphones.Count == 0)
            {
                _microphone.IsChecked = false;
                _microphoneDevicePicker.ToolTip = "Windows не обнаружил активных устройств записи.";
            }
            else _microphoneDevicePicker.ToolTip = "Список автоматически обновляется при подключении и отключении устройств.";

            _systemDevicePicker.ItemsSource = outputs;
            var selectedOutput = outputs.FirstOrDefault(x => x.Id == previousOutput);
            if (selectedOutput is null || (followOutputDefault && defaultOutput != _lastDefaultOutputId))
                selectedOutput = outputs.FirstOrDefault(x => x.Id == defaultOutput) ?? outputs.FirstOrDefault();
            _systemDevicePicker.SelectedItem = selectedOutput;
            _systemAudio.IsEnabled = outputs.Count > 0;
            _systemDevicePicker.IsEnabled = outputs.Count > 0;
            if (outputs.Count == 0)
            {
                _systemAudio.IsChecked = false;
                _systemDevicePicker.ToolTip = "Windows не обнаружил активных устройств вывода.";
            }
            else _systemDevicePicker.ToolTip = "Список автоматически обновляется при подключении и отключении устройств.";

            _lastDefaultMicrophoneId = defaultMicrophone;
            _lastDefaultOutputId = defaultOutput;
            _lastMicrophoneInventory = string.Join("\n", microphones.Select(x => $"{x.Id}\t{x.Name}"));
            _lastOutputInventory = string.Join("\n", outputs.Select(x => $"{x.Id}\t{x.Name}"));
            _updatingAudioDevices = false;
            if (_capture is not null &&
                (previousMicrophone != selectedMicrophone?.Id || previousOutput != selectedOutput?.Id))
                _ = ReconfigureCaptureAsync("Устройство было отключено или изменилось устройство по умолчанию");
        }
        catch (Exception exception)
        {
            _updatingAudioDevices = false;
            LogException("Не удалось получить список аудиоустройств Windows.", exception);
            SetStatus($"Не удалось получить список аудиоустройств Windows: {exception.Message}");
        }
    }

    private void OnAudioSelectionChanged()
    {
        if (_updatingAudioDevices || _capture is null) return;
        if (_microphone.IsChecked != true && _systemAudio.IsChecked != true)
        {
            SetStatus("Оставьте включённым хотя бы один источник аудио.");
            return;
        }
        _ = ReconfigureCaptureAsync("Пользователь изменил источник аудио");
    }

    private async Task ReconfigureCaptureAsync(string reason)
    {
        if (_capture is null || _stopping) return;
        await _captureReconfigureLock.WaitAsync();
        try
        {
            if (_capture is null || _stopping) return;
            SetStatus($"{reason}. Переподключаем аудиозахват…");
            await StopCaptureAsync();
            if (_microphone.IsChecked != true && _systemAudio.IsChecked != true)
                throw new InvalidOperationException("Не выбран ни один источник аудио.");
            await StartCaptureAsync();
            SetStatus("Аудиозахват переключён. Запись продолжается; возможен короткий разрыв на стыке устройств.");
        }
        catch (Exception exception)
        {
            LogException("Не удалось переподключить аудиоустройство.", exception);
            SetStatus($"Не удалось переподключить аудио: {exception.Message}. Запись WAV сохранена; проверьте выбранные устройства.");
        }
        finally { _captureReconfigureLock.Release(); }
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        _start.IsEnabled = false;
        try
        {
            if (_stopping || _stopSessionTask is { IsCompleted: false } ||
                _capture is not null || _recorder is not null || _session is not null || _recordingPath is not null)
            {
                throw new InvalidOperationException(
                    "Предыдущая запись ещё завершается или ожидает обработки. Дождитесь её сохранения в очереди, затем начинайте новую.");
            }
            if (_meetingPicker.SelectedItem is not LiveMeetingOption meeting)
                throw new InvalidOperationException("Выберите встречу PersonalHub, к которой будет прикреплён транскрипт.");
            _occurrenceId = meeting.Id;
            _trackedOccurrenceId = meeting.Id;
            _trackedTranscriptionJobId = null;
            _trackedIntelligenceJobId = null;
            _trackedTranscriptId = null;
            _jobTrackingCancellation?.Cancel();
            PersistProcessingState();
            if (_microphone.IsChecked != true && _systemAudio.IsChecked != true)
                throw new InvalidOperationException("Выберите хотя бы один источник аудио.");

            var settings = await new LocalAudioProcessingSettingsStore().LoadAsync();
            _useLocalTranscription = settings.Enabled;
            if (_useLocalTranscription)
            {
                var runtime = new LocalAudioRuntimeClient(settings.PythonExecutable);
                var liveProfile = await runtime.GetDependencyProfileStatusAsync("live");
                if (!liveProfile.GetProperty("installed").GetBoolean())
                    throw new InvalidOperationException("Не установлен профиль Live (NumPy + sherpa-onnx). Установите его в настройках локальной обработки.");
                var models = await runtime.ListModelsAsync();
                if (!models.Any(x => x.Id == LocalAudioRuntimeClient.RussianStreamingModelId && x.Installed))
                    throw new InvalidOperationException("Модель T-one Russian streaming не установлена. Установите её в настройках локальной обработки.");

                SetStatus("Загружаем потоковую модель…");
                _session = await LocalAudioStreamingSession.StartAsync(settings.PythonExecutable);
            }
            else
            {
                SetStatus("Локальная транскрипция выключена. Записываем аудио для отправки на сервер…");
            }
            _sessionStartedAt = DateTimeOffset.UtcNow;
            var recordingDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "live-recordings");
            Directory.CreateDirectory(recordingDirectory);
            _recordingPath = Path.Combine(recordingDirectory, $"live-{_occurrenceId:N}-{Guid.NewGuid():N}.wav");
            _recorder = new LiveAudioWavRecorder(_recordingPath);
            if (!_useLocalTranscription)
                await File.WriteAllTextAsync(_recordingPath + ".server", "1");
            await StartCaptureAsync();
            // Keep source selectors enabled while recording; selection changes reopen WASAPI.
            _microphone.IsEnabled = true;
            _microphoneDevicePicker.IsEnabled = true;
            _systemAudio.IsEnabled = true;
            _systemDevicePicker.IsEnabled = true;
            _meetingPicker.IsEnabled = false;
            SetTransportIcon(_start, "M 2,1 L 14,9 L 2,17 Z", "Запись запущена");
            _pause.IsEnabled = true;
            _stop.IsEnabled = true;
            SetStatus(_useLocalTranscription ? "Идёт локальное распознавание. Метки голосов предварительные; финальная диаризация выполняется после остановки." : "Идёт запись аудио. После завершения файл будет отправлен в PersonalHub для серверной транскрибации.");
        }
        catch (Exception exception)
        {
            try { await StopSessionAsync(); }
            catch (Exception cleanupException) { LogException("Не удалось выполнить очистку после ошибки запуска.", cleanupException); }
            _start.IsEnabled = true;
            SetTransportIcon(_start, "M 2,1 L 14,9 L 2,17 Z", "Начать запись");
            _microphone.IsEnabled = true;
            _microphoneDevicePicker.IsEnabled = true;
            _systemAudio.IsEnabled = true;
            _systemDevicePicker.IsEnabled = true;
            _meetingPicker.IsEnabled = true;
            _pause.IsEnabled = false;
            _stop.IsEnabled = false;
            LogException("Ошибка запуска live-транскрибации.", exception);
            SetStatus($"Не удалось начать транскрибацию: {exception.Message}");
        }
    }

    private async Task StartCaptureAsync()
    {
        // A timed-out live sidecar is deliberately discarded rather than reused.
        // Resume/reconfigure starts a fresh stream while the WAV recorder remains the
        // durable source of truth for the complete recording.
        if (_useLocalTranscription && _session is null)
        {
            var settings = await new LocalAudioProcessingSettingsStore().LoadAsync();
            _session = await LocalAudioStreamingSession.StartAsync(settings.PythonExecutable);
            AppendDiagnostic("INFO", "Локальная live-сессия повторно запущена после восстановления аудиозахвата.");
        }
        _captureCancellation = new CancellationTokenSource();
        var microphoneDeviceId = (_microphoneDevicePicker.SelectedItem as AudioEndpointInfo)?.Id;
        var systemDeviceId = (_systemDevicePicker.SelectedItem as AudioEndpointInfo)?.Id;
        var capture = new WasapiLiveAudioCapture(
            _microphone.IsChecked == true,
            _systemAudio.IsChecked == true,
            microphoneDeviceId,
            systemDeviceId);
        _capture = capture;
        capture.CaptureError += exception => Dispatcher.InvokeAsync(async () =>
        {
            if (ReferenceEquals(_capture, capture))
            {
                LogException("Ошибка WASAPI аудиоустройства.", exception);
                SetStatus($"Аудиоустройство сообщило об ошибке: {exception.Message}. Пытаемся восстановить захват…");
                await ReconfigureCaptureAsync("Потеряно соединение с аудиоустройством");
            }
        });
        await capture.StartAsync();
        var session = _session;
        var recorder = _recorder ?? throw new InvalidOperationException("WAV-рекордер не создан перед запуском аудиозахвата.");
        var cancellation = _captureCancellation.Token;
        _recordingTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var frame in capture.RecordingFrames.ReadAllAsync())
                    recorder.Write(frame);
            }
            catch (Exception exception)
            {
                // A failed disk writer must stop capture; otherwise its lossless queue
                // would grow without bound while the UI still appears to be recording.
                try { await capture.StopAsync(); } catch { }
                await Dispatcher.InvokeAsync(() =>
                {
                    LogException("Не удалось записать аудиокадры в WAV; захват остановлен.", exception);
                    SetStatus($"Ошибка записи WAV: {exception.Message}. Исходный файл сохранён для восстановления, если это возможно.");
                    _pause.IsEnabled = false;
                });
                throw;
            }
        });
        _captureTask = Task.Run(async () =>
        {
            var liveSession = session;
            await foreach (var frame in capture.Frames.ReadAllAsync(cancellation))
            {
                if (liveSession is null) continue;
                try
                {
                    var update = await liveSession.SendAudioAsync(frame, cancellationToken: cancellation);
                    await Dispatcher.InvokeAsync(() => ApplyUpdate(update));
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    var failedSession = liveSession;
                    liveSession = null;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (ReferenceEquals(_session, failedSession)) _session = null;
                        _pause.IsEnabled = _recorder is not null;
                        LogException("Потоковое распознавание остановилось; запись аудио продолжается.", exception);
                        SetStatus($"Потоковое распознавание остановилось: {exception.Message}. Запись аудио продолжается и будет сохранена для финальной обработки после завершения.");
                    });
                    try { await failedSession.DisposeAsync(); }
                    catch (Exception disposeException)
                    {
                        await Dispatcher.InvokeAsync(() => LogException("Не удалось освободить ресурсы завершившейся live-сессии.", disposeException));
                    }
                }
            }
        }, cancellation);
    }

    private void ApplyUpdate(LiveTranscriptionUpdate update)
    {
        if (!string.IsNullOrWhiteSpace(update.FinalText))
        {
            AppendFinalText(update.FinalText);
            _partial = "";
        }
        else
        {
            _partial = update.PartialText;
        }
        _transcript.Text = _finalized.ToString() + _partial;
        _transcript.CaretIndex = _transcript.Text.Length;
        _transcript.ScrollToEnd();
    }

    private void AppendFinalText(string text)
    {
        var elapsed = DateTimeOffset.UtcNow - _sessionStartedAt;
        var timestamp = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        _finalized.Append('[').Append(timestamp).Append("] ").AppendLine(text);
    }

    private async void PauseResume_Click(object sender, RoutedEventArgs e)
    {
        _pause.IsEnabled = false;
        try
        {
            if (_capture is not null)
            {
                await StopCaptureAsync();
                SetTransportIcon(_pause, "M 2,1 L 14,9 L 2,17 Z", "Продолжить");
                SetStatus("Пауза. Сессия распознавания сохранена; новые аудиоданные не поступают.");
            }
            else
            {
                await StartCaptureAsync();
                SetTransportIcon(_pause, "M 3,2 H 7 V 16 H 3 Z M 11,2 H 15 V 16 H 11 Z", "Пауза");
                SetStatus("Распознавание продолжено.");
            }
        }
        catch (Exception exception)
        {
            LogException("Не удалось изменить состояние аудиозахвата (пауза/продолжение).", exception);
            SetStatus($"Не удалось изменить состояние захвата: {exception.Message}");
        }
        finally { _pause.IsEnabled = _recorder is not null; }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        _stop.IsEnabled = false;
        try
        {
            await StopSessionAsync();
        }
        catch (Exception exception)
        {
            LogException("Необработанная ошибка при остановке live-записи.", exception);
            _retry.IsEnabled = _recordingPath is not null && File.Exists(_recordingPath);
            SetStatus($"Остановка завершилась с ошибкой: {exception.Message}" +
                (_recordingPath is not null ? $" Исходная запись сохранена: {_recordingPath}" : string.Empty));
        }
        finally
        {
            _start.IsEnabled = true;
            SetTransportIcon(_start, "M 2,1 L 14,9 L 2,17 Z", "Начать запись");
            _pause.IsEnabled = false;
            SetTransportIcon(_pause, "M 3,2 H 7 V 16 H 3 Z M 11,2 H 15 V 16 H 11 Z", "Пауза");
            _microphone.IsEnabled = true;
            _microphoneDevicePicker.IsEnabled = true;
            _systemAudio.IsEnabled = true;
            _systemDevicePicker.IsEnabled = true;
            _meetingPicker.IsEnabled = true;
            _stop.IsEnabled = false;
        }
    }

    private async Task StopCaptureAsync()
    {
        var capture = _capture;
        _capture = null;
        // Complete the capture channel first and let every already-written audio frame
        // receive its matching sidecar response before sending live.stop. Cancelling an
        // in-flight JSON-lines request could leave an unread response and desynchronize
        // the request/response stream.
        if (capture is not null)
        {
            try { await capture.DisposeAsync(); }
            catch (Exception exception)
            {
                LogException("Не удалось корректно завершить WASAPI аудиозахват.", exception);
                throw;
            }
        }
        Exception? recordingFailure = null;
        if (_recordingTask is not null)
        {
            try { await _recordingTask; }
            catch (Exception exception)
            {
                recordingFailure = exception;
                LogException("Ошибка записи аудиокадров в WAV.", exception);
            }
        }
        _recordingTask = null;
        LocalAudioStreamingSession? abortedSession = null;
        if (_captureTask is not null)
        {
            // Let the closed capture channel drain normally first. A slow but healthy
            // local inference may need a little time to return its final queued frame.
            var drain = await Task.WhenAny(_captureTask, Task.Delay(TimeSpan.FromSeconds(5)));
            if (drain != _captureTask)
            {
                LogException("Локальная модель не завершила обработку очереди за 5 секунд. Прерываем sidecar; WAV уже записывается независимым контуром.",
                    new TimeoutException("Live audio sidecar did not drain before the stop deadline."));
                // Do not cancel a JSON-lines read and then reuse that stream: its late
                // response could be mistaken for the next command's response. Kill the
                // sidecar instead, which also unblocks the pending read deterministically.
                abortedSession = _session;
                _session = null;
                abortedSession?.Abort();
                _captureCancellation?.Cancel();
                await Task.WhenAny(_captureTask, Task.Delay(TimeSpan.FromSeconds(2)));
            }
            try
            {
                if (_captureTask.IsCompleted) await _captureTask;
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                LogException("Ошибка при завершении фоновой задачи аудиозахвата.", exception);
                SetStatus($"Ошибка обработки live-аудио: {exception.Message}. WAV продолжает сохраняться отдельно.");
            }
        }
        if (abortedSession is not null)
        {
            try { await abortedSession.DisposeAsync(); }
            catch (Exception exception) { LogException("Не удалось освободить аварийно завершённый live sidecar.", exception); }
        }
        _captureTask = null;
        _captureCancellation?.Cancel();
        _captureCancellation?.Dispose();
        _captureCancellation = null;
        if (recordingFailure is not null)
            throw new IOException("Не удалось сохранить все аудиокадры в WAV.", recordingFailure);
    }

    private Task StopSessionAsync()
    {
        // Multiple stop requests must join the same finalization. Returning early while
        // another stop is running could let the UI re-enable Start and overwrite session state.
        if (_stopSessionTask is { IsCompleted: false } running)
            return running;

        var stopTask = StopSessionCoreAsync();
        _stopSessionTask = stopTask;
        return stopTask;
    }

    private async Task StopSessionCoreAsync()
    {
        _stopping = true;
        try
        {
            SetStatus("Останавливаем аудиозахват, сохраняем WAV и завершаем обработку…");
            Exception? captureFailure = null;
            try { await StopCaptureAsync(); }
            catch (Exception exception)
            {
                captureFailure = exception;
                LogException("Аудиозахват завершился с ошибкой записи; сохраняем уже принятые WAV-данные.", exception);
            }
            if (_recorder is not null)
            {
                try { await _recorder.DisposeAsync(); }
                catch (Exception exception)
                {
                    captureFailure ??= exception;
                    LogException("Не удалось окончательно сбросить WAV на диск.", exception);
                }
                finally { _recorder = null; }
            }
            if (captureFailure is not null)
                SetStatus($"Запись остановлена с ошибкой сохранения: {captureFailure.Message}. Будет обработана только подтверждённая часть WAV.");
            if (_session is not null)
            {
                var session = _session;
                _session = null;
                try
                {
                    var stopTask = session.StopAsync();
                    // T-one runs on CPU and may need longer than a short UI timeout
                    // to flush its final decoding window. The independent WAV recorder
                    // remains authoritative, but give live.stop enough time to finish.
                    if (await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(30))) != stopTask)
                    {
                        session.Abort();
                        await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromSeconds(2)));
                        throw new TimeoutException("Local live.stop did not finish within 30 seconds; the worker was terminated and the WAV remains available for final processing.");
                    }
                    var final = await stopTask;
                    if (!string.IsNullOrWhiteSpace(final))
                    {
                        AppendFinalText(final);
                        _partial = "";
                        _transcript.Text = _finalized.ToString();
                        _transcript.CaretIndex = _transcript.Text.Length;
                        _transcript.ScrollToEnd();
                    }
                }
                catch (Exception exception)
                {
                    LogException("Не удалось выполнить live.stop.", exception);
                    SetStatus($"Не удалось завершить live-сессию: {exception.Message}");
                }
                finally
                {
                    try { await session.DisposeAsync(); }
                    catch (Exception disposeException)
                    {
                        LogException("Не удалось освободить ресурсы live-сессии после остановки.", disposeException);
                    }
                }
            }
            if (_recordingPath is not null && File.Exists(_recordingPath) && _occurrenceId is Guid occurrenceId)
            {
                var recording = new FileInfo(_recordingPath);
                if (recording.Length <= 44)
                {
                    _recordingQueue.Enqueue(occurrenceId, _recordingPath, _useLocalTranscription);
                    _recordingPath = null;
                    _occurrenceId = null;
                    AppendDiagnostic("ERROR", $"Записанный WAV пуст. occurrenceId={occurrenceId}; path={recording.FullName}. Файл оставлен в очереди для диагностики.");
                    AppendDiagnostic("WARN", "Пустой WAV оставлен в очереди для диагностики.");
                    SetStatus("Запись остановлена. Можно начинать следующую встречу.");
                    return;
                }
                AppendDiagnostic("INFO", $"Запись сохранена: {recording.FullName}; размер: {recording.Length:N0} байт; длительность сессии: {DateTimeOffset.UtcNow - _sessionStartedAt}. Маршрут: {(_useLocalTranscription ? "локальный" : "серверный")}.");
                _recordingQueue.Enqueue(occurrenceId, _recordingPath, _useLocalTranscription);
                _recordingPath = null;
                _occurrenceId = null;
                AppendDiagnostic("INFO", "Завершённая запись передана в фоновую очередь; можно начинать следующую встречу.");
                SetStatus("Запись остановлена. Можно начинать следующую встречу.");
            }
            else if (_recordingPath is not null)
            {
                _retry.IsEnabled = File.Exists(_recordingPath);
                var reason = File.Exists(_recordingPath)
                    ? "не удалось определить встречу PersonalHub"
                    : "WAV-файл не найден";
                SetStatus($"Финальная обработка не запущена: {reason} ({_recordingPath}).");
                AppendDiagnostic("ERROR", $"Cannot start final processing: {reason}. occurrenceId={_occurrenceId}; path={_recordingPath}");
            }
            else
            {
                SetStatus("Сессия остановлена. Запись для финальной обработки отсутствует.");
            }
        }
        finally { _stopping = false; }
    }


    private void RefreshQueuePanel()
    {
        // The queue panel is also useful when empty, so its toggle must never be disabled.
        _queueToggle.IsEnabled = true;
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.InvokeAsync(RefreshQueuePanel); return; }
        _queueRows.Children.Clear();
        var items = _recordingQueue.Items;
        var active = items.Count(item => item.IsWorking);
        var waiting = items.Count - active;
        _queueToggle.Content = $"Очередь ({items.Count}) · {active} в работе";
        // The queue button also controls panel visibility, so it must remain usable when the queue is empty.
        if (items.Count == 0)
        {
            _queueRows.Children.Add(new TextBlock { Text = "Нет записей, требующих внимания.", TextWrapping = TextWrapping.Wrap });
            return;
        }
        _queueRows.Children.Add(new TextBlock { Text = $"Всего: {items.Count} · обрабатывается: {active} · ожидает: {waiting}", FontWeight = FontWeights.SemiBold, Margin = new WpfThickness(0, 0, 0, 8) });
        foreach (var item in items.OrderByDescending(x => x.CreatedAt))
        {
            var row = new StackPanel { Margin = new WpfThickness(0, 0, 0, 12) };
            row.Children.Add(new TextBlock { Text = $"{item.CreatedAt:dd.MM.yyyy HH:mm:ss} · {item.OccurrenceId.ToString("N")[..8]}", FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            row.Children.Add(new TextBlock { Text = $"{item.Duration:hh\\:mm\\:ss} · {item.SizeBytes:N0} байт · {(item.UseLocal ? "локальная GPU" : "сервер")}", Foreground = WpfBrushes.Gray });
            row.Children.Add(new TextBlock { Text = item.Status, TextWrapping = TextWrapping.Wrap, Margin = new WpfThickness(0, 3, 0, 3) });
            if (!string.IsNullOrWhiteSpace(item.Error)) row.Children.Add(new TextBlock { Text = item.Error, TextWrapping = TextWrapping.Wrap, Foreground = WpfBrushes.IndianRed });
            var actions = new StackPanel { Orientation = WpfOrientation.Horizontal };
            var actionLabel = item.Status.StartsWith("Восстановлена после аварийного завершения", StringComparison.OrdinalIgnoreCase)
                ? "Обработать"
                : "Отправить / повторить";
            var retry = new WpfButton { Content = actionLabel, Padding = new WpfThickness(8, 4, 8, 4), IsEnabled = !item.IsProcessing && File.Exists(item.AudioPath) && new FileInfo(item.AudioPath).Length > 44 };
            retry.Click += (_, _) => _recordingQueue.Retry(item);
            actions.Children.Add(retry);
            var remove = new WpfButton { Content = "Удалить локально", Padding = new WpfThickness(8, 4, 8, 4), Margin = new WpfThickness(6, 0, 0, 0), IsEnabled = !item.IsProcessing };
            remove.Click += (_, _) => { if (MessageBox.Show("Удалить WAV и маркеры этой записи? Это действие нельзя отменить.", "DayBell", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) _recordingQueue.RemoveLocal(item); };
            actions.Children.Add(remove);
            row.Children.Add(actions);
            row.Children.Add(new Separator { Margin = new WpfThickness(0, 8, 0, 0) });
            _queueRows.Children.Add(row);
        }
    }

    private async Task LoadMeetingsAsync()
    {
        // Repair local recordings before any network/credential dependency. Recovery
        // must still happen when PersonalHub is unavailable or not yet connected.
        await _recordingQueue.RestoreAsync();
        try
        {
            var credentials = await _credentialStore.LoadAsync()
                ?? throw new InvalidOperationException("Сначала подключите PersonalHub в настройках DayBell.");
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            var meetings = await client.GetMeetingsAsync();
            var options = meetings.Where(x => x.DeletedAt is null && !x.Cancelled)
                .OrderByDescending(x => x.StartsAt).Take(100)
                .Select(x => new LiveMeetingOption(x.Id, $"{x.StartsAt.ToLocalTime():dd.MM.yyyy HH:mm} · {x.Title}"))
                .ToList();
            if (_requestedOccurrenceId is Guid requestedId && options.All(x => x.Id != requestedId))
                options.Add(new LiveMeetingOption(requestedId, _requestedMeetingDisplay ?? "Выбранная встреча"));
            _meetingPicker.ItemsSource = options;
            if (_requestedOccurrenceId is Guid selectedId)
                _meetingPicker.SelectedItem = options.FirstOrDefault(x => x.Id == selectedId);
            else if (options.Count > 0)
                _meetingPicker.SelectedIndex = 0;
            _meetingsLoaded = true;
            RefreshQueuePanel();
            var selected = _meetingPicker.SelectedItem as LiveMeetingOption;
            SetStatus(selected is null
                ? "В PersonalHub нет доступных встреч."
                : $"Выбрана встреча: {selected.Display}. Найдено встреч: {options.Count}.");
        }
        catch (Exception exception)
        {
            LogException("Не удалось загрузить встречи из PersonalHub.", exception);
            SetStatus($"Не удалось загрузить встречи из PersonalHub: {exception.Message}. Локальная очередь сохранена и продолжит повторы после восстановления соединения.");
            _meetingsLoaded = true;
            if (_requestedOccurrenceId is Guid requestedId)
            {
                _meetingPicker.ItemsSource = new[] { new LiveMeetingOption(requestedId, _requestedMeetingDisplay ?? "Выбранная встреча") };
                _meetingPicker.SelectedIndex = 0;
                _start.IsEnabled = true;
            }
            else
            {
                _start.IsEnabled = false;
            }
        }
    }

    private async Task LoadNextPendingRecordingAsync(string completionMessage)
    {
        await LoadMeetingsAsync();
        if (_recordingPath is not null)
            SetStatus($"{completionMessage} Найдена ещё одна незавершённая запись: {_recordingPath}. Нажмите «Повторить сохранение», чтобы продолжить.");
        else
            SetStatus(completionMessage);
    }

    private async Task SubmitRecordingAsync(Guid occurrenceId, string audioPath)
    {
        if (_useLocalTranscription)
        {
            await FinalizeAndSubmitAsync(occurrenceId, audioPath);
            return;
        }

        try
        {
            SetStatus("Отправляем запись в PersonalHub…");
            AppendDiagnostic("INFO", $"Серверный маршрут: occurrenceId={occurrenceId}; audio={Path.GetFullPath(audioPath)}; size={new FileInfo(audioPath).Length:N0} bytes.");
            var credentials = await _credentialStore.LoadAsync()
                ?? throw new InvalidOperationException("Сначала подключите PersonalHub в настройках DayBell.");
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            var assetIdPath = audioPath + ".asset-id";
            Guid assetId;
            if (File.Exists(assetIdPath) && Guid.TryParse(await File.ReadAllTextAsync(assetIdPath), out var savedAssetId))
            {
                assetId = savedAssetId;
            }
            else
            {
                SetStatus("Загружаем WAV в PersonalHub…");
                var uploaded = await client.UploadMeetingAssetAsync(occurrenceId, audioPath);
                assetId = ReadUploadedAssetId(uploaded);
                await File.WriteAllTextAsync(assetIdPath, assetId.ToString());
            }
            SetStatus($"WAV загружен (asset {assetId}). Ставим транскрибацию в очередь PersonalHub…");
            var enqueueResult = await client.EnqueueTranscriptionAsync(assetId, assetId);
            var transcriptionJobId = ReadGuidProperty(enqueueResult, "job_id")
                ?? throw new InvalidOperationException("PersonalHub принял запрос, но не вернул job_id задачи транскрибации.");
            _trackedOccurrenceId = occurrenceId;
            _trackedTranscriptionJobId = transcriptionJobId;
            _trackedIntelligenceJobId = null;
            _trackedTranscriptId = null;
            SetStatus($"PersonalHub поставил транскрибацию в очередь (задача {transcriptionJobId}). Отслеживаем выполнение…");
            // Keep retry metadata until the local WAV is actually removed. If cleanup
            // fails, the next attempt must reuse the already-uploaded asset and job key.
            var audioDeleted = TryDeleteFile(audioPath, "PersonalHub принял запись, но не удалось удалить локальный WAV.");
            var assetIdDeleted = audioDeleted && TryDeleteFile(assetIdPath, "Не удалось удалить локальный маркер assetId после принятия записи сервером.");
            var serverMarkerDeleted = audioDeleted && TryDeleteFile(audioPath + ".server", "Не удалось удалить локальный маркер серверного маршрута.");
            _recordingPath = null;
            _retry.IsEnabled = false;
            AppendDiagnostic("INFO", $"PersonalHub подтвердил постановку задачи. assetId={assetId}.");
            var cleanupWarning = assetIdDeleted && serverMarkerDeleted && audioDeleted
                ? string.Empty
                : $" Локальная очистка завершилась не полностью; проверьте файлы рядом с {audioPath}.";
            SetStatus("Отправлено: PersonalHub принял запись и поставил транскрибацию в очередь. Фактическая обработка ещё выполняется." + cleanupWarning);
            StartProcessingJobTracking(occurrenceId, transcriptionJobId, null, null);
            await LoadNextPendingRecordingAsync("Предыдущая запись успешно передана в PersonalHub.");
        }
        catch (Exception exception)
        {
            _retry.IsEnabled = true;
            LogException($"Серверная отправка не завершилась. WAV сохранён: {audioPath}", exception);
            SetStatus($"Ошибка отправки в PersonalHub: {exception.Message}. WAV сохранён локально: {audioPath}");
        }
    }

    private static Guid ReadUploadedAssetId(System.Text.Json.JsonElement uploaded)
    {
        if (uploaded.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var propertyName in new[] { "asset_id", "id" })
            {
                if (uploaded.TryGetProperty(propertyName, out var value) &&
                    value.ValueKind == System.Text.Json.JsonValueKind.String &&
                    Guid.TryParse(value.GetString(), out var id))
                    return id;
            }

            foreach (var property in uploaded.EnumerateObject())
            {
                if (property.Value.ValueKind is System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Array)
                {
                    try { return ReadUploadedAssetId(property.Value); }
                    catch (InvalidOperationException) { }
                }
            }
        }
        else if (uploaded.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in uploaded.EnumerateArray())
            {
                try { return ReadUploadedAssetId(item); }
                catch (InvalidOperationException) { }
            }
        }

        throw new InvalidOperationException("PersonalHub загрузил файл, но не вернул идентификатор аудио-ресурса для постановки транскрибации в очередь.");
    }

    private bool TryDeleteFile(string path, string context)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch (Exception exception)
        {
            LogException($"{context} Путь: {path}", exception);
            return false;
        }
    }

    private async Task FinalizeAndSubmitAsync(Guid occurrenceId, string audioPath)
    {
        try
        {
            SetStatus("Финальная обработка: проверяем локальный runtime, профили зависимостей и модели…");
            AppendDiagnostic("INFO", $"Локальный pipeline стартует. occurrenceId={occurrenceId}; audio={Path.GetFullPath(audioPath)}; size={new FileInfo(audioPath).Length:N0} bytes.");
            var credentials = await _credentialStore.LoadAsync() ?? throw new InvalidOperationException("PersonalHub credentials are unavailable.");
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            var processingSettings = await new LocalAudioProcessingSettingsStore().LoadAsync();
            AppendDiagnostic("INFO",
                $"Параметры финальной обработки: Whisper={processingSettings.FinalAsrModel}; ASR device={processingSettings.FinalAsrDevice}; " +
                $"diarization device={processingSettings.DiarizationDevice}; speaker embedding device={processingSettings.SpeakerEmbeddingDevice}; " +
                $"compute={processingSettings.WhisperComputeType}; CPU threads={processingSettings.CpuThreads}; " +
                $"batch={processingSettings.WhisperBatchSize}; beam={processingSettings.WhisperBeamSize}; workers={processingSettings.WhisperWorkers}; " +
                $"VRAM reserve={processingSettings.GpuMemoryReservePercent}%; CPU fallback={processingSettings.AllowCpuFallback}; " +
                $"Python={processingSettings.PythonExecutable ?? "(default)"}.");
            var processor = new LocalAudioRecordingProcessor();
            AppendDiagnostic("INFO", "Передаём WAV в LocalAudioRecordingProcessor.ProcessAsync. Внутри процессора будут проверены runtime, профили и модели, затем запущены Whisper, диаризация и speaker embeddings.");
            var outcome = await processor.ProcessAsync(occurrenceId, audioPath, client);
            var transcriptId = outcome.TranscriptId;
            if (transcriptId is null)
            {
                var existingTranscripts = await client.GetTranscriptsAsync(occurrenceId);
                transcriptId = existingTranscripts.OrderByDescending(item => item.Version).FirstOrDefault()?.Id;
            }
            // The local route ends when the GPU pipeline finishes and its result is
            // persisted in PersonalHub. Do not wait for or poll a server-side AI job here.
            _trackedOccurrenceId = occurrenceId;
            _trackedTranscriptionJobId = null;
            _trackedTranscriptId = transcriptId;
            _trackedIntelligenceJobId = null;
            var audioDeleted = TryDeleteFile(audioPath, "Локальная обработка завершилась, но не удалось удалить исходный WAV.");
            _recordingPath = null;
            _retry.IsEnabled = false;
            AppendDiagnostic("INFO", outcome.TranscriptId is Guid submittedTranscriptId ? $"Локальная обработка завершилась успешно. transcriptId={submittedTranscriptId}." : "Идемпотентный результат уже был завершён ранее.");
            var cleanupWarning = audioDeleted ? string.Empty : $" Исходный WAV оставлен на диске: {audioPath}";
            SetStatus((transcriptId is Guid id
                ? $"Локальная обработка на этом компьютере завершена. Транскрипт сохранён в PersonalHub ({id})."
                : "Локальная обработка уже была завершена ранее.") + cleanupWarning);
            PersistProcessingState();
            await LoadNextPendingRecordingAsync("Локальная транскрибация завершена.");
        }
        catch (LocalAudioFallbackAllowedException exception)
        {
            _useLocalTranscription = false;
            // Persist the selected route before attempting network I/O so a crash
            // during fallback cannot cause the same WAV to be retried locally.
            await File.WriteAllTextAsync(audioPath + ".server", "1");
            LogException("Локальная обработка недоступна или завершилась ошибкой; переключаемся на серверный маршрут.", exception);
            SetStatus($"{exception.Message} Для завершения обработки отправляем исходную запись в PersonalHub…");
            await SubmitRecordingAsync(occurrenceId, audioPath);
        }
        catch (LocalAudioSubmissionPendingException exception)
        {
            _retry.IsEnabled = true;
            LogException("Локальная транскрибация завершена, но отправка результата в PersonalHub ожидает повтора.", exception);
            SetStatus(exception.Message + " Зашифрованный результат сохранён; исходный WAV оставлен локально для повторной отправки.");
        }
        catch (Exception exception)
        {
            _retry.IsEnabled = true;
            LogException($"Не удалось выполнить локальную финализацию или отправить результат. WAV сохранён: {audioPath}", exception);
            SetStatus($"Не удалось прикрепить транскрипт: {exception.Message} Исходный live WAV сохранён локально: {audioPath}");
        }
    }


    private static Guid? ReadGuidProperty(JsonElement value, string propertyName)
    {
        if (value.ValueKind == JsonValueKind.Object &&
            value.TryGetProperty(propertyName, out var property) &&
            property.ValueKind == JsonValueKind.String &&
            Guid.TryParse(property.GetString(), out var id))
            return id;
        return null;
    }

    private sealed record PersistedProcessingState(
        Guid? OccurrenceId,
        Guid? TranscriptionJobId,
        Guid? IntelligenceJobId,
        Guid? TranscriptId,
        string Status,
        DateTimeOffset UpdatedAt);

    private void PersistProcessingState()
    {
        try
        {
            var directory = Path.GetDirectoryName(_processingStatePath)!;
            Directory.CreateDirectory(directory);
            var state = new PersistedProcessingState(
                _trackedOccurrenceId,
                _trackedTranscriptionJobId,
                _trackedIntelligenceJobId,
                _trackedTranscriptId,
                _status.Text,
                DateTimeOffset.Now);
            var temporaryPath = _processingStatePath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(state));
            File.Move(temporaryPath, _processingStatePath, overwrite: true);
        }
        catch (Exception exception)
        {
            AppendDiagnostic("ERROR", $"Не удалось сохранить состояние обработки: {exception}");
        }
    }

    private async Task RestoreProcessingStateAsync()
    {
        _processingStateRestored = true;
        if (!File.Exists(_processingStatePath))
            return;

        try
        {
            var json = await File.ReadAllTextAsync(_processingStatePath);
            var state = JsonSerializer.Deserialize<PersistedProcessingState>(json);
            if (state is null)
                return;

            if (_recordingPath is null)
            {
                _trackedOccurrenceId = state.OccurrenceId;
                _trackedTranscriptionJobId = state.TranscriptionJobId;
                _trackedIntelligenceJobId = state.IntelligenceJobId;
                _trackedTranscriptId = state.TranscriptId;

                if (!string.IsNullOrWhiteSpace(state.Status))
                {
                    SetStatus(state.Status);
                    AppendDiagnostic("INFO", $"Восстановлено состояние, сохранённое {state.UpdatedAt.ToLocalTime():dd.MM.yyyy HH:mm:ss}.");
                }
            }
            else
            {
                // A pending WAV is a newer, actionable item. Do not let an older job
                // snapshot replace its status or start tracking the wrong meeting.
                _trackedOccurrenceId = null;
                _trackedTranscriptionJobId = null;
                _trackedIntelligenceJobId = null;
                _trackedTranscriptId = null;
                AppendDiagnostic("INFO", "Обнаружена незавершённая локальная WAV-запись; её состояние приоритетнее старого статуса.");
            }

            if (_recordingPath is null && state.OccurrenceId is Guid occurrenceId &&
                state.TranscriptionJobId is not null)
            {
                AppendDiagnostic("INFO", "Восстанавливаем отслеживание серверной обработки из сохранённого состояния.");
                StartProcessingJobTracking(
                    occurrenceId, state.TranscriptionJobId, state.IntelligenceJobId, state.TranscriptId);
            }
        }
        catch (Exception exception)
        {
            LogException("Не удалось восстановить сохранённое состояние обработки.", exception);
        }
    }

    private void StartProcessingJobTracking(
        Guid occurrenceId, Guid? transcriptionJobId, Guid? intelligenceJobId, Guid? transcriptId)
    {
        _jobTrackingCancellation?.Cancel();
        _jobTrackingCancellation?.Dispose();
        _jobTrackingCancellation = new CancellationTokenSource();
        _trackedOccurrenceId = occurrenceId;
        _trackedTranscriptionJobId = transcriptionJobId;
        _trackedIntelligenceJobId = intelligenceJobId;
        _trackedTranscriptId = transcriptId;
        PersistProcessingState();
        _jobTrackingTask = TrackProcessingJobsAsync(
            occurrenceId, transcriptionJobId, intelligenceJobId, transcriptId,
            _jobTrackingCancellation.Token);
    }

    private async Task TrackProcessingJobsAsync(
        Guid occurrenceId, Guid? transcriptionJobId, Guid? intelligenceJobId,
        Guid? transcriptId, CancellationToken cancellationToken)
    {
        try
        {
            var credentials = await _credentialStore.LoadAsync(cancellationToken)
                ?? throw new InvalidOperationException("Нет подключения к PersonalHub для отслеживания обработки.");
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);

            if (transcriptionJobId is Guid asrJobId)
            {
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var job = await client.GetMediaJobAsync(asrJobId, cancellationToken);
                    SetStatus(FormatMediaJobStatus("Серверная транскрибация", job));
                    if (IsTerminalJobStatus(job.Status))
                    {
                        if (!string.Equals(job.Status, "completed", StringComparison.OrdinalIgnoreCase))
                        {
                            SetStatus($"Серверная транскрибация завершилась со статусом «{job.Status}»: {job.ErrorMessage ?? job.ErrorCode ?? "подробности отсутствуют"}");
                            return;
                        }
                        break;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                }
            }

            if (transcriptId is null)
            {
                var transcripts = await client.GetTranscriptsAsync(occurrenceId, cancellationToken);
                var latest = transcripts.OrderByDescending(item => item.Version).FirstOrDefault();
                transcriptId = latest?.Id;
                _trackedTranscriptId = transcriptId;
                PersistProcessingState();
            }

            if (transcriptId is null)
            {
                SetStatus("Серверная транскрибация завершилась, но PersonalHub пока не вернул сохранённый транскрипт.");
                return;
            }

            if (intelligenceJobId is null)
            {
                // The transcription worker may enqueue analysis just after it commits the transcript.
                // Give that follow-up job a short discovery window before declaring the workflow done.
                for (var attempt = 0; attempt < 20 && intelligenceJobId is null; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var jobs = await client.GetMeetingIntelligenceJobsAsync(occurrenceId, cancellationToken);
                    intelligenceJobId = jobs.FirstOrDefault(job => job.TranscriptId == transcriptId)?.Id
                        ?? jobs.FirstOrDefault()?.Id;
                    if (intelligenceJobId is null)
                        await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                }
            }

            if (intelligenceJobId is null)
            {
                var intelligence = await client.GetMeetingIntelligenceAsync(occurrenceId, cancellationToken);
                var hasAnalysis = intelligence.Any(item => item.TranscriptId == transcriptId);
                SetStatus(hasAnalysis
                    ? "Готово: транскрибация и AI-анализ сохранены в PersonalHub."
                    : "Транскрибация завершена и сохранена. Задача AI-анализа не обнаружена; проверьте настройки AI в PersonalHub.");
                return;
            }

            _trackedIntelligenceJobId = intelligenceJobId;
            PersistProcessingState();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var job = await client.GetMediaJobAsync(intelligenceJobId.Value, cancellationToken);
                SetStatus(FormatMediaJobStatus("AI-анализ встречи", job));
                if (IsTerminalJobStatus(job.Status))
                {
                    if (string.Equals(job.Status, "completed", StringComparison.OrdinalIgnoreCase))
                        SetStatus("Готово: транскрибация и AI-анализ встречи завершены и сохранены в PersonalHub.");
                    else
                        SetStatus($"AI-анализ встречи завершился со статусом «{job.Status}»: {job.ErrorMessage ?? job.ErrorCode ?? "подробности отсутствуют"}");
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            AppendDiagnostic("INFO", "Отслеживание фоновой обработки остановлено.");
        }
        catch (Exception exception)
        {
            LogException("Не удалось получить актуальный статус фоновой обработки PersonalHub.", exception);
            SetStatus($"Не удалось обновить статус обработки: {exception.Message}. Идентификаторы задач сохранены; повторная проверка будет выполнена при следующем открытии окна.");
        }
    }

    private static bool IsTerminalJobStatus(string status) =>
        string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase);

    private static string FormatMediaJobStatus(string title, PersonalHubMediaJobDto job)
    {
        var stage = !string.IsNullOrWhiteSpace(job.StageMessage) ? job.StageMessage : job.Stage;
        var detail = string.IsNullOrWhiteSpace(stage) ? string.Empty : $" — {stage}";
        return job.Status.ToLowerInvariant() switch
        {
            "queued" => $"{title}: задача в очереди{detail}",
            "running" => $"{title}: выполняется, {job.Progress}%{detail}",
            "waiting_for_window" => $"{title}: ожидает разрешённого временного окна{detail}",
            "waiting_for_capacity" => $"{title}: ожидает свободных ресурсов{detail}",
            "completed" => $"{title}: завершена",
            "failed" => $"{title}: ошибка — {job.ErrorMessage ?? job.ErrorCode ?? "причина не указана"}",
            "cancelled" => $"{title}: отменена",
            _ => $"{title}: {job.Status}{detail}"
        };
    }

    private sealed record LiveMeetingOption(Guid Id, string Display);
    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // Closing this view is presentation-only. Capture, WAV writing, streaming ASR,
        // and queue processing belong to the still-running tray application and continue.
        e.Cancel = true;
        Hide();
        AppendDiagnostic("INFO", "Окно скрыто. Запись и фоновая обработка продолжаются без отображения окна.");
    }
}
