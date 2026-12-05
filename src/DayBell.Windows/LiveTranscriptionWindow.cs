using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DayBell.Windows.Runtime;
using DayBell.Windows.Diagnostics;
using DayBell.Windows.Sync;
using System.IO;
using NAudio.Wave;
using Microsoft.Win32;
using System.Buffers.Binary;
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
    private readonly WpfCheckBox _deleteLocalAfterUpload = new()
    {
        Content = "Удалять локальную запись после отправки в PersonalHub",
        IsChecked = false,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new WpfThickness(0, 8, 0, 0),
        ToolTip = "Если выключено, оригинальный WAV останется на этом компьютере после передачи в PersonalHub."
    };
    private readonly string _recordingRetentionPreferencePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DayBell", "recording-retention.txt");
    private readonly WpfCheckBox _experimentalAec = new()
    {
        Content = "Экспериментально: WebRTC AEC",
        IsChecked = false,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new WpfThickness(0, 8, 0, 0),
        ToolTip = "Подавляет акустическое эхо в микрофонном канале по синхронному loopback-reference. Live-распознавание микрофона и системного звука выполняется раздельно."
    };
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
    private readonly WpfButton _replayWav = new() { Content = "Прогнать WAV", Padding = new WpfThickness(12, 7, 12, 7), Margin = new WpfThickness(0, 8, 8, 0) };
    private readonly WpfCheckBox _replayWithAec = new() { Content = "С WebRTC AEC", IsChecked = false, VerticalAlignment = VerticalAlignment.Center, Margin = new WpfThickness(0, 8, 0, 0), ToolTip = "Включает WebRTC AEC при повторном прогоне стереозаписи: левый канал — микрофон, правый — системный звук." };
    private bool _replayingWav;
    private readonly WpfButton _retry = new() { Visibility = Visibility.Collapsed, IsEnabled = false };
    private readonly WpfButton _queueToggle = new() { Content = "Очередь (0)", MinWidth = 110, Padding = new WpfThickness(14, 8, 14, 8), Margin = new WpfThickness(8, 0, 0, 0), IsEnabled = true };
    private readonly Border _queuePanel = new() { Width = 340, Padding = new WpfThickness(12), Margin = new WpfThickness(12, 0, 0, 0), Visibility = Visibility.Collapsed };
    private readonly StackPanel _queueRows = new();
    private readonly LiveRecordingQueueService _recordingQueue;
    private sealed record FinalizedTranscriptLine(double StartSeconds, long Sequence,
        string SourceId, string SpeakerLabel, string Text);
    private readonly List<FinalizedTranscriptLine> _finalized = [];
    private long _finalizedSequence;
    private LocalAudioStreamingSession? _session;
    private WasapiLiveAudioCapture? _capture;
    private Task? _captureTask;
    private Task? _recordingTask;
    private CancellationTokenSource? _captureCancellation;
    private string _partial = "";
    private readonly Dictionary<string, string> _partialsBySource = new(StringComparer.Ordinal);
    private PersonalHubSpeakerProfileCacheDto? _speakerProfileCache;
    private string? _lastSpeakerIdentityError;
    private int _lastReportedDiarizationQueueRejections;
    private long _lastReportedCaptureQueueDrops;
    private LiveAudioWavRecorder? _recorder;
    private string? _recordingPath;
    private Guid? _occurrenceId;
    private readonly PersonalHubCredentialStore _credentialStore = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "personalhub.credentials"));
    private DateTimeOffset _sessionStartedAt;
    private bool _stopping;
    private Task? _stopSessionTask;
    private bool _useLocalTranscription = true;
    private bool _runLiveAsr;
    private bool _runLiveDiarization;
    private bool _runLivePipeline;
    private readonly System.Windows.Threading.DispatcherTimer _audioDeviceRefreshTimer =
        new(System.Windows.Threading.DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private string? _lastDefaultMicrophoneId;
    private string? _lastDefaultOutputId;
    private string _lastMicrophoneInventory = "";
    private string _lastOutputInventory = "";
    private bool _updatingAudioDevices;
    private readonly SemaphoreSlim _captureReconfigureLock = new(1, 1);
    private bool _windowInitialized;
    private bool _meetingsLoaded;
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
        controls.Children.Add(_experimentalAec);
        try
        {
            _deleteLocalAfterUpload.IsChecked =
                File.Exists(_recordingRetentionPreferencePath) &&
                File.ReadAllText(_recordingRetentionPreferencePath).Trim() == "1";
        }
        catch { _deleteLocalAfterUpload.IsChecked = false; }
        _deleteLocalAfterUpload.Checked += SaveRecordingRetentionPreference;
        _deleteLocalAfterUpload.Unchecked += SaveRecordingRetentionPreference;
        controls.Children.Add(_deleteLocalAfterUpload);
        controls.Children.Add(new TextBlock
        {
            Text = "В режиме AEC нужны оба источника. Запись WAV: левый канал — микрофон, правый — системный звук. Обычный режим не меняется.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new WpfThickness(22, 2, 0, 8),
            Foreground = System.Windows.Application.Current.TryFindResource("DayBellMuted") as WpfBrush ?? WpfBrushes.Gray
        });
        var buttons = new StackPanel { Orientation = WpfOrientation.Horizontal, Margin = new WpfThickness(0, 4, 0, 0) };
        buttons.Children.Add(_start);
        buttons.Children.Add(_pause);
        buttons.Children.Add(_stop);
        buttons.Children.Add(_queueToggle);
        _queueToggle.Click += (_, _) => _queuePanel.Visibility = _queuePanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        buttons.Children.Add(_showDiagnostics);
        _showDiagnostics.Click += (_, _) => _diagnosticsOverlay.Visibility = Visibility.Visible;
        controls.Children.Add(buttons);
        var replayControls = new StackPanel { Orientation = WpfOrientation.Horizontal };
        replayControls.Children.Add(_replayWav);
        replayControls.Children.Add(_replayWithAec);
        controls.Children.Add(replayControls);
        controls.Children.Add(new TextBlock
        {
            Text = "Повторный прогон: поддерживаются WAV PCM16, 16 кГц, mono и stereo. Стерео сохраняет микрофон и системный звук отдельно; для AEC нужен stereo.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new WpfThickness(0, 2, 0, 6),
            Foreground = System.Windows.Application.Current.TryFindResource("DayBellMuted") as WpfBrush ?? WpfBrushes.Gray
        });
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
        _replayWav.Click += ReplayWav_Click;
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

    private async void ReplayWav_Click(object sender, RoutedEventArgs e)
    {
        if (_replayingWav || _capture is not null || _recorder is not null ||
            _session is not null || _stopSessionTask is { IsCompleted: false })
        {
            SetStatus("Сначала завершите текущую запись или обработку.");
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Выберите стерео-WAV для повторной live-обработки",
            Filter = "WAV audio (*.wav)|*.wav",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true) return;

        _replayingWav = true;
        _replayWav.IsEnabled = false;
        _replayWithAec.IsEnabled = false;
        LocalAudioStreamingSession? replaySession = null;
        try
        {
            var aec = _replayWithAec.IsChecked == true;
            int sourceChannels;
            using (var probe = new WaveFileReader(dialog.FileName))
            {
                var format = probe.WaveFormat;
                if (format.Encoding != WaveFormatEncoding.Pcm || format.BitsPerSample != 16 ||
                    format.Channels is not (1 or 2) || format.SampleRate != WasapiLiveAudioCapture.OutputSampleRate)
                {
                    throw new InvalidDataException(
                        $"Неподдерживаемый WAV: {format.Encoding}, {format.BitsPerSample} бит, " +
                        $"{format.SampleRate} Гц, каналов: {format.Channels}. " +
                        "Поддерживаются PCM16, 16 кГц, mono или stereo.");
                }
                sourceChannels = format.Channels;
                if (aec && sourceChannels != 2)
                    throw new InvalidDataException(
                        "Для AEC нужен стерео WAV: левый канал — микрофон, правый — системный звук. " +
                        "Этот файл монофонический и уже не содержит раздельных источников. " +
                        "Снимите галочку «С WebRTC AEC», чтобы прогнать его без AEC.");
                if (probe.Length <= 44)
                    throw new InvalidDataException("WAV не содержит аудиоданных.");
            }

            var settings = await new LocalAudioProcessingSettingsStore().LoadAsync();
            _runLiveAsr = settings.LiveAsrEnabled;
            _runLiveDiarization = settings.LiveDiarizationEnabled;
            if (!_runLiveAsr && !_runLiveDiarization)
                throw new InvalidOperationException("В настройках локального аудио включите Live T-one и/или Live DIART.");

            _speakerProfileCache = _runLiveDiarization
                ? await LoadSpeakerProfileCacheAsync()
                : null;
            var runtime = new LocalAudioRuntimeClient(settings.PythonExecutable);
            if (_runLiveAsr)
            {
                var liveProfile = await runtime.GetDependencyProfileStatusAsync("live");
                if (!liveProfile.GetProperty("installed").GetBoolean())
                    throw new InvalidOperationException("Не установлен профиль Live. Установите его в настройках локального аудио.");
                var models = await runtime.ListModelsAsync();
                if (!models.Any(x => x.Id == LocalAudioRuntimeClient.RussianStreamingModelId && x.Installed))
                    throw new InvalidOperationException("Модель T-one Russian streaming не установлена. Установите её в настройках локального аудио.");
            }

            _sessionStartedAt = DateTimeOffset.UtcNow;
            _finalized.Clear();
            _finalizedSequence = 0;
            _partialsBySource.Clear();
            _partial = "";
            _lastReportedDiarizationQueueRejections = 0;
            _lastSpeakerIdentityError = null;
            _transcript.Clear();
            SetStatus(aec
                ? "Запускаем повторный прогон WAV через WebRTC AEC, T-one и DIART…"
                : "Запускаем повторный прогон WAV через T-one и DIART без AEC…");

            replaySession = await LocalAudioStreamingSession.StartAsync(
                settings.PythonExecutable,
                enableAsr: _runLiveAsr,
                enableDiarization: _runLiveDiarization,
                enableAec: aec,
                speakerProfileCache: _speakerProfileCache);
            _session = replaySession;
            AppendDiagnostic("INFO",
                $"Повторный WAV-прогон: файл={Path.GetFullPath(dialog.FileName)}; AEC={aec}; " +
                $"T-one={_runLiveAsr}; DIART={_runLiveDiarization}; {_session.DiarizationStatus}");

            const int frameSamples = WasapiLiveAudioCapture.OutputSampleRate / 10;
            var bytesPerFrame = sourceChannels * sizeof(short);
            long samplePosition = 0;
            long totalFrames = 0;
            using (var reader = new WaveFileReader(dialog.FileName))
            {
                var bytes = new byte[frameSamples * bytesPerFrame];
                while (true)
                {
                    var bytesRead = await reader.ReadAsync(bytes.AsMemory(), CancellationToken.None);
                    if (bytesRead == 0) break;
                    if (bytesRead % bytesPerFrame != 0)
                        throw new InvalidDataException("Размер блока WAV не кратен размеру аудиокадра.");

                    var frames = bytesRead / bytesPerFrame;
                    var microphone = new float[frames];
                    var system = new float[frames];
                    var mixed = new float[frames];
                    for (var index = 0; index < frames; index++)
                    {
                        var offset = index * bytesPerFrame;
                        var left = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(offset, 2)) / 32768f;
                        var right = sourceChannels == 2
                            ? BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(offset + 2, 2)) / 32768f
                            : 0f;
                        microphone[index] = left;
                        system[index] = right;
                        mixed[index] = sourceChannels == 2
                            ? Math.Clamp((left + right) * 0.5f, -1f, 1f)
                            : left;
                    }

                    // Legacy mono recordings contain the pre-mixed signal. They can be
                    // replayed without AEC, but cannot provide a render reference.
                    var frame = new LiveAudioFrame(
                        microphone, system, mixed, true, sourceChannels == 2, 0, samplePosition);
                    var update = await replaySession.SendAudioAsync(
                        frame, enableAec: aec, cancellationToken: CancellationToken.None);
                    await Dispatcher.InvokeAsync(() => ApplyUpdate(update));
                    samplePosition += frames;
                    // Preserve live timing so DIART receives its rolling windows at
                    // approximately the same cadence as real WASAPI capture.
                    await Task.Delay(TimeSpan.FromMilliseconds(100));
                    totalFrames += frames;

                    if (totalFrames % (WasapiLiveAudioCapture.OutputSampleRate * 10) < frames)
                    {
                        var elapsed = TimeSpan.FromSeconds((double)totalFrames / WasapiLiveAudioCapture.OutputSampleRate);
                        await Dispatcher.InvokeAsync(() => _status.Text =
                            $"Повторный прогон: {elapsed:hh\\:mm\\:ss} из {TimeSpan.FromSeconds(reader.TotalTime.TotalSeconds):hh\\:mm\\:ss}. " +
                            (aec ? "WebRTC AEC включён." : "WebRTC AEC выключен."));
                    }
                }
            }

            var finalUpdate = await replaySession.StopWithUpdateAsync();
            await Dispatcher.InvokeAsync(() => ApplyUpdate(finalUpdate));
            _session = null;
            await replaySession.DisposeAsync();
            replaySession = null;
            _transcript.Text = BuildFinalizedTranscript();
            _transcript.CaretIndex = _transcript.Text.Length;
            _transcript.ScrollToEnd();
            var duration = TimeSpan.FromSeconds((double)totalFrames / WasapiLiveAudioCapture.OutputSampleRate);
            var replayDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DayBell", "live-replays");
            Directory.CreateDirectory(replayDirectory);
            var replayMode = aec ? "aec-on" : "aec-off";
            var replayOutputPath = Path.Combine(replayDirectory,
                $"{Path.GetFileNameWithoutExtension(dialog.FileName)}-{replayMode}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt");
            var replayReport =
                $"Исходный WAV: {Path.GetFullPath(dialog.FileName)}{Environment.NewLine}" +
                $"Режим: {(aec ? "WebRTC AEC включён" : "WebRTC AEC выключен")}{Environment.NewLine}" +
                $"Длительность: {duration}{Environment.NewLine}" +
                $"T-one: {(_runLiveAsr ? "включён" : "выключен")}; DIART: {(_runLiveDiarization ? "включена" : "выключена")}{Environment.NewLine}" +
                $"Дата прогона: {DateTimeOffset.Now:O}{Environment.NewLine}{Environment.NewLine}" +
                BuildFinalizedTranscript();
            await File.WriteAllTextAsync(replayOutputPath, replayReport, Encoding.UTF8);
            SetStatus($"Повторный прогон завершён: {duration:hh\\:mm\\:ss}. WAV не изменён. Результат сохранён: {replayOutputPath}");
            AppendDiagnostic("INFO", $"Повторный WAV-прогон завершён: {dialog.FileName}; длительность={duration}; AEC={aec}; результат={replayOutputPath}.");
        }
        catch (Exception exception)
        {
            LogException("Не удалось повторно прогнать WAV через live pipeline.", exception);
            SetStatus($"Ошибка повторной обработки WAV: {exception.Message}");
        }
        finally
        {
            if (replaySession is not null)
            {
                try { await replaySession.DisposeAsync(); }
                catch (Exception exception) { LogException("Не удалось освободить live runtime после повторного WAV-прогона.", exception); }
            }
            if (ReferenceEquals(_session, replaySession)) _session = null;
            _replayingWav = false;
            _replayWav.IsEnabled = true;
            _replayWithAec.IsEnabled = true;
        }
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
            // Meeting selection changes only the recording target. Server-side
            // transcription and AI progress are presented by the selected meeting.
            if (_microphone.IsChecked != true && _systemAudio.IsChecked != true)
                throw new InvalidOperationException("Выберите хотя бы один источник аудио.");
            if (_experimentalAec.IsChecked == true &&
                (_microphone.IsChecked != true || _systemAudio.IsChecked != true))
                throw new InvalidOperationException("Экспериментальный AEC требует одновременно включённые микрофон и системный звук.");

            var settings = await new LocalAudioProcessingSettingsStore().LoadAsync();
            // The final route and live preview are independent: live ASR may run
            // while the authoritative recording is still sent to PersonalHub.
            _useLocalTranscription = settings.Enabled && settings.FinalAsrEnabled;
            _runLiveAsr = settings.LiveAsrEnabled;
            _runLiveDiarization = settings.LiveDiarizationEnabled;
            _runLivePipeline = _runLiveAsr || _runLiveDiarization;
            if (_experimentalAec.IsChecked == true && !_runLivePipeline)
                throw new InvalidOperationException("Для экспериментального AEC включите live ASR или live-диаризацию в настройках локального аудио.");

            if (_runLivePipeline)
            {
                _speakerProfileCache = _runLiveDiarization
                    ? await LoadSpeakerProfileCacheAsync()
                    : null;
                var runtime = new LocalAudioRuntimeClient(settings.PythonExecutable);
                if (_runLiveAsr)
                {
                    var liveProfile = await runtime.GetDependencyProfileStatusAsync("live");
                    if (!liveProfile.GetProperty("installed").GetBoolean())
                        throw new InvalidOperationException("Не установлен профиль Live (NumPy + sherpa-onnx). Установите его в настройках локального аудио.");
                    var models = await runtime.ListModelsAsync();
                    if (!models.Any(x => x.Id == LocalAudioRuntimeClient.RussianStreamingModelId && x.Installed))
                        throw new InvalidOperationException("Модель T-one Russian streaming не установлена. Установите её в настройках локального аудио.");
                }

                SetStatus("Запускаем выбранные live-этапы…");
                _session = await LocalAudioStreamingSession.StartAsync(
                    settings.PythonExecutable,
                    enableAsr: _runLiveAsr,
                    enableDiarization: _runLiveDiarization,
                    enableAec: _experimentalAec.IsChecked == true,
                    speakerProfileCache: _speakerProfileCache);
                AppendDiagnostic("INFO", $"Live ASR: {(_runLiveAsr ? "включён (CPU)" : "выключен")}; DIART: {_session.DiarizationStatus}");
            }
            else
            {
                SetStatus(_useLocalTranscription
                    ? "Live-этапы отключены. Записываем WAV для финальной локальной обработки."
                    : "Live-этапы отключены. Записываем WAV для отправки в PersonalHub.");
            }
            _sessionStartedAt = DateTimeOffset.UtcNow;
            _partialsBySource.Clear();
            _partial = "";
            _lastReportedDiarizationQueueRejections = 0;
            _lastReportedCaptureQueueDrops = 0;
            _lastSpeakerIdentityError = null;
            var recordingDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell", "live-recordings");
            Directory.CreateDirectory(recordingDirectory);
            _recordingPath = Path.Combine(recordingDirectory, $"live-{_occurrenceId:N}-{Guid.NewGuid():N}.wav");
            _recorder = new LiveAudioWavRecorder(_recordingPath, stereo: _microphone.IsChecked == true && _systemAudio.IsChecked == true);
            if (!_useLocalTranscription)
                await File.WriteAllTextAsync(_recordingPath + ".server", "1");
            await StartCaptureAsync();
            // Keep source selectors enabled while recording; selection changes reopen WASAPI.
            _microphone.IsEnabled = _experimentalAec.IsChecked != true;
            _microphoneDevicePicker.IsEnabled = true;
            _systemAudio.IsEnabled = _experimentalAec.IsChecked != true;
            _systemDevicePicker.IsEnabled = true;
            _meetingPicker.IsEnabled = false;
            _experimentalAec.IsEnabled = false;
            SetTransportIcon(_start, "M 2,1 L 14,9 L 2,17 Z", "Запись запущена");
            _pause.IsEnabled = true;
            _stop.IsEnabled = true;
            SetStatus(_useLocalTranscription
                ? (_runLivePipeline ? "Идёт запись и выбранные live-этапы. Финальная обработка выполнится локально после остановки." : "Идёт запись. После остановки WAV будет обработан локально.")
                : (_runLivePipeline ? "Идёт live-просмотр. После остановки исходный WAV будет отправлен в PersonalHub для серверной обработки." : "Идёт только запись. После остановки WAV будет отправлен в PersonalHub."));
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
            _experimentalAec.IsEnabled = true;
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
        if (_runLivePipeline && _session is null)
        {
            var settings = await new LocalAudioProcessingSettingsStore().LoadAsync();
            _session = await LocalAudioStreamingSession.StartAsync(
                settings.PythonExecutable,
                enableAsr: _runLiveAsr,
                enableDiarization: _runLiveDiarization,
                enableAec: _experimentalAec.IsChecked == true,
                speakerProfileCache: _speakerProfileCache,
                initialOffsetSeconds: _recorder?.DurationSeconds ?? 0);
            AppendDiagnostic("INFO", $"Локальная live-сессия повторно запущена. {_session.DiarizationStatus}");
        }
        _captureCancellation = new CancellationTokenSource();
        var microphoneDeviceId = (_microphoneDevicePicker.SelectedItem as AudioEndpointInfo)?.Id;
        var systemDeviceId = (_systemDevicePicker.SelectedItem as AudioEndpointInfo)?.Id;
        var capture = new WasapiLiveAudioCapture(
            _microphone.IsChecked == true,
            _systemAudio.IsChecked == true,
            microphoneDeviceId,
            systemDeviceId,
            initialSampleOffset: checked((long)Math.Round((_recorder?.DurationSeconds ?? 0) * WasapiLiveAudioCapture.OutputSampleRate)));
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
        var useAec = _experimentalAec.IsChecked == true;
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
                if (frame.DroppedLiveFrames > _lastReportedCaptureQueueDrops)
                {
                    var dropped = frame.DroppedLiveFrames;
                    _lastReportedCaptureQueueDrops = dropped;
                    await Dispatcher.InvokeAsync(() => AppendDiagnostic(
                        "WARN", $"Live capture: отброшено устаревших кадров preview-очереди: {dropped}. WAV записывается независимо."));
                }
                if (liveSession is null) continue;
                try
                {
                    var update = await liveSession.SendAudioAsync(frame, enableAec: useAec, cancellationToken: cancellation);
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
        if (!string.IsNullOrWhiteSpace(update.DiarizationDiagnosticsJson))
        {
            try
            {
                using var diagnostics = JsonDocument.Parse(update.DiarizationDiagnosticsJson);
                if (diagnostics.RootElement.TryGetProperty("queue_rejections", out var rejected) &&
                    rejected.TryGetInt32(out var rejectionCount) &&
                    rejectionCount > _lastReportedDiarizationQueueRejections)
                {
                    AppendDiagnostic("WARN", $"DIART: отброшено устаревших кадров из-за отставания очереди: {rejectionCount}.");
                    _lastReportedDiarizationQueueRejections = rejectionCount;
                }
                if (diagnostics.RootElement.TryGetProperty("speaker_identity_error", out var identityError) &&
                    identityError.ValueKind == JsonValueKind.String)
                {
                    var error = identityError.GetString();
                    if (!string.IsNullOrWhiteSpace(error) &&
                        !string.Equals(error, _lastSpeakerIdentityError, StringComparison.Ordinal))
                    {
                        AppendDiagnostic("WARN", $"ECAPA: сопоставление говорящих недоступно: {error}");
                        _lastSpeakerIdentityError = error;
                    }
                }
            }
            catch (JsonException exception)
            {
                AppendDiagnostic("WARN", $"Не удалось прочитать диагностику DIART: {exception.Message}", persist: false);
            }
        }

        if (update.SourceUpdates is { Count: > 0 })
        {
            foreach (var source in update.SourceUpdates)
            {
                if (string.IsNullOrWhiteSpace(source.PartialText))
                    _partialsBySource.Remove(source.SourceId);
                else
                    _partialsBySource[source.SourceId] = source.PartialText;

                foreach (var final in source.Finals)
                    AppendFinalText(final.Text, final.SpeakerLabel, source.SourceId, final.StartSeconds);
            }

            _partial = string.Join(Environment.NewLine, _partialsBySource
                .OrderBy(item => item.Key, StringComparer.Ordinal)
                .Select(item => $"{GetSourceDisplayName(item.Key)}: {item.Value}"));
        }
        else
        {
            _partialsBySource.Clear();
            if (!string.IsNullOrWhiteSpace(update.FinalText))
            {
                AppendFinalText(update.FinalText, update.SpeakerLabel, "mixed", update.FinalStartSeconds);
                _partial = "";
            }
            else
            {
                _partial = update.PartialText;
            }
        }

        _transcript.Text = BuildFinalizedTranscript() + _partial;
        _transcript.CaretIndex = _transcript.Text.Length;
        _transcript.ScrollToEnd();
    }

    private static string GetSourceDisplayName(string sourceId) => sourceId switch
    {
        "microphone" => "Микрофон",
        "system" => "Системный звук",
        _ => "Общий поток"
    };

    private void AppendFinalText(string text, string? speakerLabel = null,
        string sourceId = "mixed", double? startSeconds = null)
    {
        var elapsedSeconds = startSeconds is >= 0
            ? startSeconds.Value
            : Math.Max(0, (DateTimeOffset.UtcNow - _sessionStartedAt).TotalSeconds);
        _finalized.Add(new FinalizedTranscriptLine(
            elapsedSeconds, _finalizedSequence++, sourceId, speakerLabel ?? "", text));
    }

    private string BuildFinalizedTranscript()
    {
        return string.Concat(_finalized
            .OrderBy(line => line.StartSeconds)
            .ThenBy(line => line.Sequence)
            .Select(line =>
            {
                var elapsed = TimeSpan.FromSeconds(line.StartSeconds);
                var timestamp = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
                var speaker = string.IsNullOrWhiteSpace(line.SpeakerLabel)
                    ? ""
                    : line.SpeakerLabel + ": ";
                return $"[{timestamp}] [{GetSourceDisplayName(line.SourceId)}] {speaker}{line.Text}{Environment.NewLine}";
            }));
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

    private void SaveRecordingRetentionPreference(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_recordingRetentionPreferencePath)!);
            File.WriteAllText(_recordingRetentionPreferencePath,
                _deleteLocalAfterUpload.IsChecked == true ? "1" : "0");
        }
        catch (Exception exception)
        {
            AppendDiagnostic("ERROR", $"Не удалось сохранить настройку локального хранения записи: {exception.Message}");
        }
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
            _experimentalAec.IsEnabled = true;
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
            if (capture.DroppedLiveFrames > _lastReportedCaptureQueueDrops)
            {
                _lastReportedCaptureQueueDrops = capture.DroppedLiveFrames;
                AppendDiagnostic("WARN", $"Live capture: всего отброшено preview-кадров: {_lastReportedCaptureQueueDrops}. WAV записывался независимо.");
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
                    // The WAV is the authoritative input for final ASR/diarization.
                    // T-one is only a live preview; flushing it can hang inside native
                    // sherpa-onnx decoding and must never block saving/queuing the WAV.
                    session.Abort();
                    AppendDiagnostic("INFO", "Потоковый worker остановлен без финального flush: итоговая транскрибация будет выполнена по сохранённому WAV.");
                }
                catch (Exception exception)
                {
                    LogException("Не удалось остановить live sidecar.", exception);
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
                    _recordingQueue.Enqueue(occurrenceId, _recordingPath, _useLocalTranscription, _deleteLocalAfterUpload.IsChecked == true);
                    _recordingPath = null;
                    _occurrenceId = null;
                    AppendDiagnostic("ERROR", $"Записанный WAV пуст. occurrenceId={occurrenceId}; path={recording.FullName}. Файл оставлен в очереди для диагностики.");
                    AppendDiagnostic("WARN", "Пустой WAV оставлен в очереди для диагностики.");
                    SetStatus("Запись остановлена. Можно начинать следующую встречу.");
                    return;
                }
                AppendDiagnostic("INFO", $"Запись сохранена: {recording.FullName}; размер: {recording.Length:N0} байт; длительность сессии: {DateTimeOffset.UtcNow - _sessionStartedAt}. Маршрут: {(_useLocalTranscription ? "локальный" : "серверный")}.");
                _recordingQueue.Enqueue(occurrenceId, _recordingPath, _useLocalTranscription, _deleteLocalAfterUpload.IsChecked == true);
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

    private async Task<PersonalHubSpeakerProfileCacheDto?> LoadSpeakerProfileCacheAsync()
    {
        try
        {
            var credentials = await _credentialStore.LoadAsync()
                ?? throw new InvalidOperationException("PersonalHub credentials are not configured.");
            using var client = new PersonalHubClient(credentials, credentialStore: _credentialStore);
            var cache = await client.GetSpeakerProfileCacheAsync();
            AppendDiagnostic("INFO", $"PersonalHub ECAPA cache: {cache.Profiles.Length} активных профилей.");
            return cache;
        }
        catch (Exception exception)
        {
            // Profile cache is an optional live enhancement. The recording and
            // source-separated ASR/DIART path must still work without media:read.
            LogException("Не удалось получить ECAPA profile cache PersonalHub; live-сопоставление известных профилей отключено.", exception);
            return null;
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
            // Record the intentional server route before network I/O. If the app exits
            // mid-upload, recovery must resume server delivery, never start GPU work.
            await File.WriteAllTextAsync(audioPath + ".server", "1");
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
            // Keep the same idempotency key across a crash between server acceptance
            // and writing the returned job id. A recovered server-route item can safely
            // repeat the enqueue request without creating a duplicate transcription.
            var jobKeyPath = audioPath + ".job-key";
            Guid jobKey;
            if (File.Exists(jobKeyPath) && Guid.TryParse(await File.ReadAllTextAsync(jobKeyPath), out var savedJobKey))
                jobKey = savedJobKey;
            else
            {
                jobKey = assetId;
                await File.WriteAllTextAsync(jobKeyPath, jobKey.ToString());
            }
            var enqueueResult = await client.EnqueueTranscriptionAsync(assetId, jobKey);
            var transcriptionJobId = ReadGuidProperty(enqueueResult, "job_id")
                ?? throw new InvalidOperationException("PersonalHub принял запрос, но не вернул job_id задачи транскрибации.");
            // Persist the acknowledgement before deleting local files. If the app
            // crashes during cleanup, RestoreAsync recognizes this marker and will
            // clean the server-owned recording without adding it to the local queue.
            await File.WriteAllTextAsync(audioPath + ".job-id", transcriptionJobId.ToString());
            SetStatus("Запись передана PersonalHub; локальная очередь освобождена.");
            // Keep retry metadata until the local WAV is actually removed. If cleanup
            // fails, the next attempt must reuse the already-uploaded asset and job key.
            var audioDeleted = TryDeleteFile(audioPath, "PersonalHub принял запись, но не удалось удалить локальный WAV.");
            var assetIdDeleted = audioDeleted && TryDeleteFile(assetIdPath, "Не удалось удалить локальный маркер assetId после принятия записи сервером.");
            var serverMarkerDeleted = audioDeleted && TryDeleteFile(audioPath + ".server", "Не удалось удалить локальный маркер серверного маршрута.");
            var jobKeyDeleted = audioDeleted && TryDeleteFile(audioPath + ".job-key", "Не удалось удалить ключ идемпотентности серверной задачи.");
            var jobMarkerDeleted = audioDeleted && TryDeleteFile(audioPath + ".job-id", "Не удалось удалить маркер принятой серверной задачи.");
            _recordingPath = null;
            _retry.IsEnabled = false;
            AppendDiagnostic("INFO", $"PersonalHub подтвердил постановку задачи. assetId={assetId}.");
            var cleanupWarning = assetIdDeleted && serverMarkerDeleted && jobKeyDeleted && jobMarkerDeleted && audioDeleted
                ? string.Empty
                : $" Локальная очистка завершилась не полностью; при следующем запуске приложение повторит её без повторной постановки задачи.";
            SetStatus("Отправлено: PersonalHub принял запись и поставил транскрибацию в очередь. Фактическая обработка ещё выполняется." + cleanupWarning);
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
            if (transcriptId is not Guid savedTranscriptId)
                throw new InvalidOperationException("Локальная обработка завершилась, но подтверждённый транскрипт не найден в PersonalHub.");
            // Durable commit marker prevents a leftover WAV from being reprocessed if
            // local deletion fails or Windows exits between transcript commit and cleanup.
            await File.WriteAllTextAsync(audioPath + ".transcript-saved", savedTranscriptId.ToString());
            // The local route ends when the GPU pipeline finishes and its result is
            // persisted in PersonalHub. AI analysis is tracked on the meeting page.
            var audioDeleted = TryDeleteFile(audioPath, "Локальная обработка завершилась, но не удалось удалить исходный WAV.");
            if (audioDeleted)
                TryDeleteFile(audioPath + ".transcript-saved", "Не удалось удалить маркер сохранённого транскрипта.");
            _recordingPath = null;
            _retry.IsEnabled = false;
            AppendDiagnostic("INFO", outcome.TranscriptId is Guid submittedTranscriptId ? $"Локальная обработка завершилась успешно. transcriptId={submittedTranscriptId}." : "Идемпотентный результат уже был завершён ранее.");
            var cleanupWarning = audioDeleted ? string.Empty : $" Исходный WAV оставлен на диске: {audioPath}";
            SetStatus((transcriptId is Guid id
                ? $"Локальная обработка на этом компьютере завершена. Транскрипт сохранён в PersonalHub ({id})."
                : "Локальная обработка уже была завершена ранее.") + cleanupWarning);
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
