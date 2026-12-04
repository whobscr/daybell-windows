using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WpfCheckBox = System.Windows.Controls.CheckBox;
using WpfMessageBox = System.Windows.MessageBox;
using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Core.Recurrence;
using DayBell.Windows.Persistence;
using DayBell.Windows.Runtime;
using DayBell.Windows.Sync;
using DayBell.Windows.Diagnostics;
using DayBell.Windows.Tray;

namespace DayBell.Windows;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private readonly SqliteDayBellStore _store;
    private readonly LocalAudioJobStore _localAudioJobs = new();
    private readonly AlarmRuntime _alarmRuntime = new(new WindowsAlarmScheduler());
    private readonly DispatcherTimer _reconcileTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly DispatcherTimer _calendarProjectionTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private readonly GoogleCalendarConnectionSettingsStore _googleCalendarSettingsStore;
    private readonly SemaphoreSlim _calendarProjectionGate = new(1, 1);
    private readonly TrayIconService _trayIcon;
    private LiveTranscriptionWindow? _liveTranscriptionWindow;
    private bool _isFiring;
    private readonly TaskCompletionSource _startupReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _allowExit;
    private bool _isSyncing;
    private CancellationTokenSource? _realtimeSyncCancellation;
    private string _workspaceReturnView = "alarms";
    private double _workspaceScrollOffset;
    private MeetingTypesWindow? _meetingTypesPage;
    private NotesWindow? _notesPage;
    private ChecklistsWindow? _checklistsPage;
    private AiChatWindow? _aiChatPage;
    private ConflictResolutionWindow? _conflictsPage;
    private PersonalHubSettingsWindow? _settingsPage;
    private CalendarWindow? _calendarPage;

    public MainWindow()
    {
        InitializeComponent();
        _trayIcon = new TrayIconService(
            onOpen: RestoreFromTray,
            onOpenTranscription: OpenLiveTranscriptionFromTray,
            onExit: () =>
            {
                _allowExit = true;
                Close();
                System.Windows.Application.Current.Shutdown();
            });
        Closing += MainWindow_Closing;
        System.Windows.Application.Current.SessionEnding += (_, _) =>
        {
            _allowExit = true;
            System.Windows.Application.Current.Shutdown();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) Hide();
        };
        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell");
        _store = new SqliteDayBellStore(Path.Combine(dataDirectory, "daybell.db"));
        _googleCalendarSettingsStore = new GoogleCalendarConnectionSettingsStore(
            Path.Combine(dataDirectory, "google-calendar.settings.json"));
        _viewModel = new MainWindowViewModel(_store);
        DataContext = _viewModel;
        Loaded += MainWindow_Loaded;
        _reconcileTimer.Tick += async (_, _) =>
        {
            _viewModel.RefreshTimeBasedViews();
            await ReconcileScheduleAsync();
            await SyncOutboxAsync();
        };
        _reconcileTimer.Start();
        _calendarProjectionTimer.Tick += async (_, _) => await TrySyncCalendarProjectionAsync();
        _calendarProjectionTimer.Start();
        Closed += (_, _) =>
        {
            _reconcileTimer.Stop();
            _calendarProjectionTimer.Stop();
            _realtimeSyncCancellation?.Cancel();
            // Application.Shutdown closes remaining windows on explicit process exit.
            // Do not call Close() on the live window here: its user-close path is hide-only.
            _trayIcon.Dispose();
        };
    }

    private void SetNavigationView(string view)
    {
        DashboardView.Visibility = view == "alarms" ? Visibility.Visible : Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        if (view == "calendar")
        {
            _calendarPage = new CalendarWindow(_viewModel.GetAllMeetings(), OpenMeetingFromCalendar);
            WorkspaceHost.Content = _calendarPage;
            WorkspaceHost.Visibility = Visibility.Visible;
        }
        else if (view == "notes" && _notesPage is not null)
        {
            WorkspaceHost.Content = _notesPage;
            WorkspaceHost.Visibility = Visibility.Visible;
        }
        else
        {
            WorkspaceHost.Content = null;
            WorkspaceHost.Visibility = Visibility.Collapsed;
        }
        SetNavigationSelection(view);
    }

    private void SetNavigationSelection(string selected)
    {
        var buttons = new (string Key, System.Windows.Controls.Button Button)[]
        {
            ("alarms", AlarmsNavButton),
            ("types", MeetingTypesNavButton),
            ("notes", NotesNavButton),
            ("checklists", ChecklistsNavButton),
            ("ai", AiChatNavButton),
            ("calendar", CalendarNavButton),
            ("conflicts", ConflictsNavButton),
            ("settings", SettingsNavButton)
        };
        foreach (var (key, button) in buttons)
        {
            var active = key == selected;
            if (active)
                button.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "DayBellNavSelected");
            else
                button.ClearValue(System.Windows.Controls.Control.BackgroundProperty);

            // Use dynamic resource references rather than assigning the current brush.
            // Theme changes replace application resources while the shell remains alive.
            button.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty,
                active ? "DayBellAccent" : "DayBellMuted");
        }
    }

    private void NavigateToPage(System.Windows.Controls.UserControl page, string navigationKey)
    {
        DashboardView.Visibility = Visibility.Collapsed;
        HistoryView.Visibility = Visibility.Collapsed;
        WorkspaceHost.Content = page;
        WorkspaceHost.Visibility = Visibility.Visible;
        SetNavigationSelection(navigationKey);
        MainContent.ScrollToTop();
    }

    private void ShowAlarms_Click(object sender, RoutedEventArgs e) => SetNavigationView("alarms");
    private void Calendar_Click(object sender, RoutedEventArgs e) => SetNavigationView("calendar");

    private async void OpenMeetingFromCalendar(Meeting meeting)
    {
        await OpenMeetingWorkspaceAsync(meeting, "calendar");
    }

    private async void OpenMeetingFromNotes(Meeting meeting)
    {
        await OpenMeetingWorkspaceAsync(meeting, "notes");
    }

    private void MeetingTypes_Click(object sender, RoutedEventArgs e)
    {
        _meetingTypesPage ??= new MeetingTypesWindow();
        NavigateToPage(_meetingTypesPage, "types");
    }

    private void Checklists_Click(object sender, RoutedEventArgs e)
    {
        _checklistsPage ??= new ChecklistsWindow(CreateChecklistClientAsync);
        NavigateToPage(_checklistsPage, "checklists");
    }

    private async Task<PersonalHubClient?> CreateChecklistClientAsync()
    {
        var dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell");
        var credentialsPath = Path.Combine(dataDirectory, "personalhub.credentials");
        var store = new PersonalHubCredentialStore(credentialsPath);
        var credentials = await store.LoadAsync();
        return credentials is null ? null : new PersonalHubClient(credentials, credentialStore: store);
    }

    private void Notes_Click(object sender, RoutedEventArgs e)
    {
        _notesPage ??= new NotesWindow(
            id => _viewModel.GetAllMeetings().FirstOrDefault(meeting => meeting.Id == id),
            meeting => OpenMeetingFromNotes(meeting));
        NavigateToPage(_notesPage, "notes");
    }

    private void AiChat_Click(object sender, RoutedEventArgs e)
    {
        _aiChatPage ??= new AiChatWindow();
        NavigateToPage(_aiChatPage, "ai");
    }

    private async void OpenMeetingWorkspace_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AlarmListItem item }) return;
        var returnView = WorkspaceHost.Content is CalendarWindow ? "calendar" :
            HistoryView.Visibility == Visibility.Visible ? "history" : "alarms";
        await OpenMeetingWorkspaceAsync(item.Meeting, returnView);
    }

    private async Task OpenMeetingWorkspaceAsync(Meeting meeting, string returnView)
    {
        try
        {
            var (types, _) = await LoadMeetingTypeOptionsAsync();
            var typeName = types.FirstOrDefault(x => x.Id == meeting.MeetingTypeId)?.Name;
            _workspaceReturnView = returnView;
            _workspaceScrollOffset = MainContent.VerticalOffset;
            DashboardView.Visibility = Visibility.Collapsed;
            HistoryView.Visibility = Visibility.Collapsed;
            WorkspaceHost.Content = new MeetingWorkspaceWindow(
                meeting, typeName, CloseMeetingWorkspace, SaveMeetingFromWorkspaceAsync,
                OpenLiveTranscriptionFromMeeting);
            WorkspaceHost.Visibility = Visibility.Visible;
            MainContent.ScrollToTop();
        }
        catch (Exception exception)
        {
            WpfMessageBox.Show(this, exception.Message, "Meeting Workspace", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }


    private async Task SaveMeetingFromWorkspaceAsync(Meeting meeting)
    {
        await _viewModel.SaveAsync(meeting);
        await SyncOutboxAsync();
        await ReconcileScheduleAsync();
    }

    private void CloseMeetingWorkspace()
    {
        WorkspaceHost.Content = null;
        WorkspaceHost.Visibility = Visibility.Collapsed;
        SetNavigationView(_workspaceReturnView);
        MainContent.ScrollToVerticalOffset(_workspaceScrollOffset);
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowExit) return;
        e.Cancel = true;
        Hide();
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private void OpenLiveTranscriptionFromTray() => ShowLiveTranscriptionWindow(null, null);

    private void OpenLiveTranscriptionFromMeeting(Guid occurrenceId, string meetingDisplay) =>
        ShowLiveTranscriptionWindow(occurrenceId, meetingDisplay);

    private void ShowLiveTranscriptionWindow(Guid? occurrenceId, string? meetingDisplay)
    {
        if (_liveTranscriptionWindow is null)
        {
            _liveTranscriptionWindow = new LiveTranscriptionWindow(occurrenceId, meetingDisplay);
            _liveTranscriptionWindow.Closed += (_, _) => _liveTranscriptionWindow = null;
        }
        else if (occurrenceId is Guid requestedId &&
                 !_liveTranscriptionWindow.TrySelectMeeting(requestedId, meetingDisplay ?? "Встреча"))
        {
            WpfMessageBox.Show(this,
                "Нельзя переключить встречу, пока идёт запись или завершается текущая сессия. Остановите запись и повторите.",
                "DayBell — транскрибация", MessageBoxButton.OK, MessageBoxImage.Information);
            if (!_liveTranscriptionWindow.IsVisible)
                _liveTranscriptionWindow.Show();
            _liveTranscriptionWindow.Activate();
            return;
        }

        if (!_liveTranscriptionWindow.IsVisible)
            _liveTranscriptionWindow.Show();

        if (_liveTranscriptionWindow.WindowState == WindowState.Minimized)
            _liveTranscriptionWindow.WindowState = WindowState.Normal;

        _liveTranscriptionWindow.Activate();
    }

    public async Task ActivateFromIpcAsync(string payload)
    {
        await _startupReady.Task;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();

        var args = App.ParseActivationArguments(payload);
        var fireIndex = Array.FindIndex(args, x =>
            string.Equals(x, "--fire", StringComparison.OrdinalIgnoreCase));
        if (fireIndex >= 0 && fireIndex + 1 < args.Length &&
            Guid.TryParse(args[fireIndex + 1], out var meetingId))
        {
            try { await FireAsync(meetingId); }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"Forwarded alarm activation failed: {exception}");
            }
        }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.LoadAsync();
            try { await _localAudioJobs.RecoverInterruptedJobsAsync(); }
            catch (Exception exception) { DiagnosticLog.Write("LocalAudio", "Local audio job recovery failed; alarm startup will continue.", exception); }
            await ReconcileScheduleAsync();
            // The local store is ready now; IPC-delivered --fire commands can be handled safely.
            _startupReady.TrySetResult();
            await ReconcilePersonalHubSnapshotAsync();
            await SyncOutboxAsync();
            await TrySyncCalendarProjectionAsync();
            _realtimeSyncCancellation = new CancellationTokenSource();
            _ = RunRealtimeSyncLoopAsync(_realtimeSyncCancellation.Token);
            var args = Environment.GetCommandLineArgs();
            var fireIndex = Array.FindIndex(args, x => string.Equals(x, "--fire", StringComparison.OrdinalIgnoreCase));
            if (fireIndex >= 0 && fireIndex + 1 < args.Length &&
                Guid.TryParse(args[fireIndex + 1], out var meetingId))
                await FireAsync(meetingId);
            else
                await FireNextMissedAlarmAsync();
        }
        catch (Exception exception)
        {
            _startupReady.TrySetResult();
            WpfMessageBox.Show(this, $"Не удалось запустить DayBell.\\n\\n{exception.Message}",
                "Ошибка запуска", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ReconcilePersonalHubSnapshotAsync()
    {
        var credentialsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell", "personalhub.credentials");
        try
        {
            var credentialStore = new PersonalHubCredentialStore(credentialsPath);
            var credentials = await credentialStore.LoadAsync();
            if (credentials is null) return;
            using var client = new PersonalHubClient(credentials, credentialStore: credentialStore);
            var snapshot = await client.GetSnapshotAsync();
            await _store.ApplyServerSnapshotAsync(snapshot.ToDomainSnapshot());
            await _viewModel.LoadAsync();
            await ReconcileScheduleAsync();
            // A successful REST snapshot is also a recovery signal after a process restart:
            // clean up any emergency events whose outbox receipts were persisted before shutdown.
            await TrySyncOutageCalendarExchangeAsync(personalHubUnavailable: false);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"PersonalHub initial snapshot unavailable: {exception.Message}");
        }
    }

    private async Task RunRealtimeSyncLoopAsync(CancellationToken cancellationToken)
    {
        var retryDelay = TimeSpan.FromSeconds(2);
        var credentialsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell", "personalhub.credentials");
        var credentialStore = new PersonalHubCredentialStore(credentialsPath);

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                DiagnosticLog.Write("WebSocket", "Reconnect loop iteration started.");
                var credentials = await credentialStore.LoadAsync();
                if (credentials is null)
                {
                    DiagnosticLog.Write("WebSocket", "No PersonalHub credentials are configured; retrying in 10 seconds.");
                    SetRealtimeConnectionStatus(false);
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                    continue;
                }

                var realtime = new PersonalHubRealtimeSync(_store, credentials, async () =>
                {
                    await _viewModel.LoadAsync();
                    await ReconcileScheduleAsync();
                    await TrySyncCalendarProjectionAsync();
                }, SetRealtimeConnectionStatus);
                await realtime.RunSessionAsync(cancellationToken);
                DiagnosticLog.Write("WebSocket", "Bounded WebSocket session completed; reconnecting.");
                retryDelay = TimeSpan.FromSeconds(2);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                DiagnosticLog.Write("WebSocket", $"Realtime session failed; next retry in {retryDelay.TotalSeconds:0}s.", exception);
                SetRealtimeConnectionStatus(false);
                System.Diagnostics.Debug.WriteLine($"PersonalHub realtime session ended: {exception.Message}");
                try { await Task.Delay(retryDelay, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, 60));
            }
        }
    }

    private void SetRealtimeConnectionStatus(bool connected)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => SetRealtimeConnectionStatus(connected));
            return;
        }

        DiagnosticLog.Write("WebSocket", connected ? "UI connection state: connected." : "UI connection state: disconnected.");
        RealtimeStatusDot.Fill = connected
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(54, 167, 131))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(190, 126, 67));
        RealtimeStatusText.Text = connected ? "WebSocket подключён" : "Нет WebSocket-соединения";
        RealtimeStatusDescription.Text = connected
            ? "Изменения с телефона приходят сразу."
            : "Изменения с телефона пока не поступают — будильник может продолжить звонить.";
    }

    private async Task SyncOutboxAsync()
    {
        if (_isSyncing) return;
        _isSyncing = true;
        try
        {
            var credentialsPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DayBell", "personalhub.credentials");
            var credentialStore = new PersonalHubCredentialStore(credentialsPath);
            var credentials = await credentialStore.LoadAsync();
            if (credentials is null) return;

            using var client = new PersonalHubClient(credentials, credentialStore: credentialStore);
            DiagnosticLog.Write("Sync", "Starting PersonalHub outbox synchronization.");
            var result = await new PersonalHubOutboxSync(_store, client).SyncAsync();
            DiagnosticLog.Write("Sync", $"Outbox sync finished; committed={result.Committed}; conflicts={result.Conflicts}; networkFailure={result.StoppedByNetworkFailure}.");
            if (result.Conflicts > 0)
                System.Diagnostics.Debug.WriteLine($"PersonalHub sync paused on {result.Conflicts} conflict(s).");
            if (result.StoppedByNetworkFailure)
                System.Diagnostics.Debug.WriteLine("PersonalHub is unavailable; pending mutations remain in the local outbox.");
            if (result.StoppedByNetworkFailure)
            {
                await TrySyncOutageCalendarExchangeAsync(personalHubUnavailable: true);
            }
            else if (result.Committed > 0)
            {
                // A server receipt has arrived: remove only unchanged emergency copies,
                // then run the ordinary confirmed-state projection.
                await TrySyncOutageCalendarExchangeAsync(personalHubUnavailable: false);
                await TrySyncCalendarProjectionAsync();
            }
        }
        catch (Exception exception)
        {
            DiagnosticLog.Write("Sync", "PersonalHub outbox synchronization failed.", exception);
            System.Diagnostics.Debug.WriteLine($"PersonalHub outbox sync failed: {exception}");
        }
        finally { _isSyncing = false; }
    }

    private async Task TrySyncOutageCalendarExchangeAsync(bool personalHubUnavailable)
    {
        await _calendarProjectionGate.WaitAsync();
        try
        {
            var settings = await _googleCalendarSettingsStore.LoadAsync();
            if (settings is null || !settings.ProjectionEnabled)
                return;
            if (!File.Exists(settings.ClientSecretsPath))
                return;

            var tokenDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DayBell", "google-calendar-tokens");
            var credential = await GoogleCalendarAuthorization.AuthorizeAsync(
                settings.ClientSecretsPath, tokenDirectory);
            using var provider = new GoogleCalendarEventProvider(credential);
            var result = await new OutageCalendarExchange(_store, provider, settings.CalendarId)
                .SyncAsync(personalHubUnavailable);
            if (result.Created + result.Updated + result.Deleted + result.Conflicts > 0)
                System.Diagnostics.Debug.WriteLine(
                    $"Google Calendar outage exchange: created={result.Created}, updated={result.Updated}, " +
                    $"deleted={result.Deleted}, conflicts={result.Conflicts}, skipped={result.Skipped}.");
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Google Calendar outage exchange failed: {exception.Message}");
        }
        finally
        {
            _calendarProjectionGate.Release();
        }
    }

    private async Task TrySyncCalendarProjectionAsync()
    {
        try
        {
            var result = await SyncCalendarProjectionAsync();
            if (result.Created + result.Updated + result.Deleted + result.Conflicts > 0)
                System.Diagnostics.Debug.WriteLine(
                    $"Google Calendar projection: created={result.Created}, updated={result.Updated}, " +
                    $"deleted={result.Deleted}, conflicts={result.Conflicts}.");
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Google Calendar projection failed: {exception.Message}");
        }
    }

    private Task<CalendarProjectionResult> SyncCalendarProjectionNowAsync() =>
        SyncCalendarProjectionAsync(force: true);

    private async Task<CalendarProjectionResult> SyncCalendarProjectionAsync(bool force = false)
    {
        await _calendarProjectionGate.WaitAsync();
        try
        {
            var settings = await _googleCalendarSettingsStore.LoadAsync();
            if (settings is null)
            {
                if (force)
                    throw new InvalidOperationException("Сначала подключите Google Calendar в настройках DayBell.");
                return new CalendarProjectionResult(0, 0, 0, 0, 0);
            }
            if (!settings.ProjectionEnabled && !force)
                return new CalendarProjectionResult(0, 0, 0, 0, 0);

            if (!File.Exists(settings.ClientSecretsPath))
                throw new FileNotFoundException(
                    "Не найден OAuth client secrets JSON. Откройте настройки Google Calendar и выберите файл заново.",
                    settings.ClientSecretsPath);

            var tokenDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DayBell", "google-calendar-tokens");
            var credential = await GoogleCalendarAuthorization.AuthorizeAsync(
                settings.ClientSecretsPath, tokenDirectory);
            using var provider = new GoogleCalendarEventProvider(credential);
            return await new CalendarProjectionSync(_store, provider, settings.CalendarId).SyncAsync();
        }
        finally
        {
            _calendarProjectionGate.Release();
        }
    }

    private async Task<CalendarEventImportResult> ImportCalendarEventsNowAsync()
    {
        CalendarEventImportResult result;
        await _calendarProjectionGate.WaitAsync();
        try
        {
            var settings = await _googleCalendarSettingsStore.LoadAsync()
                ?? throw new InvalidOperationException("Сначала подключите Google Calendar в настройках DayBell.");
            if (!File.Exists(settings.ClientSecretsPath))
                throw new FileNotFoundException(
                    "Не найден OAuth client secrets JSON. Откройте настройки Google Calendar и выберите файл заново.",
                    settings.ClientSecretsPath);

            var tokenDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "DayBell", "google-calendar-tokens");
            var credential = await GoogleCalendarAuthorization.AuthorizeAsync(
                settings.ClientSecretsPath, tokenDirectory);
            using var provider = new GoogleCalendarEventProvider(credential);
            result = await new CalendarEventImport(_store, provider, settings.CalendarId).ImportAsync();
        }
        finally
        {
            _calendarProjectionGate.Release();
        }

        if (result.Imported > 0)
        {
            // Imported records enter the normal durable outbox. They are never treated
            // as server-confirmed until PersonalHub returns a mutation receipt.
            await SyncOutboxAsync();
            await _viewModel.LoadAsync();
            await ReconcileScheduleAsync();
        }

        return result;
    }

    private async Task ReconcileScheduleAsync()
    {
        try { await _alarmRuntime.ReconcileAsync(_viewModel.GetAllMeetings()); }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Alarm schedule reconciliation failed: {exception}");
        }
    }

    private async Task FireNextMissedAlarmAsync()
    {
        var now = DateTimeOffset.Now;
        var missed = _viewModel.GetAllMeetings()
            .Where(meeting => _alarmRuntime.IsDue(meeting, now))
            .OrderBy(meeting => meeting.SnoozeUntil ?? meeting.TriggerAt)
            .FirstOrDefault();
        if (missed is not null)
            await FireAsync(missed.Id);
    }

    private async Task FireAsync(Guid meetingId)
    {
        if (_isFiring) return;
        var meeting = await _viewModel.GetMeetingAsync(meetingId);
        if (meeting is null || !_alarmRuntime.IsDue(meeting, DateTimeOffset.Now)) return;

        _isFiring = true;
        try
        {
            var dialog = new AlarmDialog(meeting) { Owner = this };
            dialog.ShowDialog();
            var updated = dialog.Result switch
            {
                AlarmDialogResult.Snooze => meeting with
                {
                    SnoozeUntil = DateTimeOffset.Now.AddMinutes(5),
                    SnoozeCount = meeting.SnoozeCount + 1,
                    IsRecurrenceException = meeting.RecurrenceSeriesId is not null
                },
                AlarmDialogResult.Dismiss => meeting with
                {
                    Completed = true,
                    SnoozeUntil = null,
                    IsRecurrenceException = meeting.RecurrenceSeriesId is not null
                },
                _ => meeting
            };
            if (dialog.Result != AlarmDialogResult.None)
                await _viewModel.SaveAsync(updated);
            await ReconcileScheduleAsync();
        }
        finally { _isFiring = false; }
    }

    private void ConflictResolution_Click(object sender, RoutedEventArgs e)
    {
        _conflictsPage ??= new ConflictResolutionWindow(_store, async () =>
        {
            await _viewModel.LoadAsync();
            await ReconcileScheduleAsync();
            await SyncOutboxAsync();
        }, () => SetNavigationView("alarms"));
        NavigateToPage(_conflictsPage, "conflicts");
    }

    private void PersonalHubSettings_Click(object sender, RoutedEventArgs e)
    {
        _settingsPage ??= new PersonalHubSettingsWindow(_store, async () =>
        {
            await ReconcilePersonalHubSnapshotAsync();
            await SyncOutboxAsync();
            await _viewModel.LoadAsync();
            await ReconcileScheduleAsync();
            await TrySyncCalendarProjectionAsync();
        }, SyncCalendarProjectionNowAsync, ImportCalendarEventsNowAsync);
        NavigateToPage(_settingsPage, "settings");
    }

    private async Task<(IReadOnlyList<PersonalHubMeetingTypeDto> Types, bool RequireMeetingType)> LoadMeetingTypeOptionsAsync()
    {
        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell");
        var credentialsPath = Path.Combine(dataDirectory, "personalhub.credentials");
        var cachePath = Path.Combine(dataDirectory, "meeting-types-cache.json");

        async Task<(IReadOnlyList<PersonalHubMeetingTypeDto>, bool)> ReadCacheAsync()
        {
            try
            {
                if (!File.Exists(cachePath)) return ([], false);
                var json = await File.ReadAllTextAsync(cachePath);
                var cached = JsonSerializer.Deserialize<MeetingTypeCatalogCache>(json);
                return cached is null ? ([], false) : (cached.Types, cached.RequireMeetingType);
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"Meeting type cache unavailable: {exception.Message}");
                return ([], false);
            }
        }

        try
        {
            var credentialStore = new PersonalHubCredentialStore(credentialsPath);
            var credentials = await credentialStore.LoadAsync();
            if (credentials is null) return await ReadCacheAsync();

            using var client = new PersonalHubClient(credentials, credentialStore: credentialStore);
            var types = (await client.GetMeetingTypesAsync()).Where(x => x.DeletedAt is null).ToArray();
            var settings = await client.GetCalendarSettingsAsync();
            try
            {
                Directory.CreateDirectory(dataDirectory);
                var cache = new MeetingTypeCatalogCache(types, settings.RequireMeetingType);
                await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(cache));
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"Meeting type cache could not be saved: {exception.Message}");
            }
            return (types, settings.RequireMeetingType);
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"Meeting type catalog unavailable: {exception.Message}");
            return await ReadCacheAsync();
        }
    }

    private sealed record MeetingTypeCatalogCache(
        IReadOnlyList<PersonalHubMeetingTypeDto> Types,
        bool RequireMeetingType);

    private async void AddAlarm_Click(object sender, RoutedEventArgs e)
    {
        var (meetingTypes, requireMeetingType) = await LoadMeetingTypeOptionsAsync();
        var dialog = new AlarmEditorWindow(meetingTypes: meetingTypes, requireMeetingType: requireMeetingType) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        if (dialog.RecurrenceResult is not null)
            await RunSafelyAsync(() => _viewModel.SaveRecurrenceAsync(dialog.RecurrenceResult));
        else if (dialog.Result is not null)
            await RunSafelyAsync(() => _viewModel.SaveAsync(dialog.Result));
    }

    private async void EditAlarm_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AlarmListItem item }) return;
        var current = await _viewModel.GetMeetingAsync(item.Id);
        if (current is null) return;
        var (meetingTypes, requireMeetingType) = await LoadMeetingTypeOptionsAsync();
        var dialog = new AlarmEditorWindow(current, meetingTypes, requireMeetingType) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is not null)
            await RunSafelyAsync(() => _viewModel.SaveAsync(dialog.Result));
    }

    private async void AddRecurrence_Click(object sender, RoutedEventArgs e)
    {
        var (meetingTypes, requireMeetingType) = await LoadMeetingTypeOptionsAsync();
        var dialog = new RecurrenceEditorWindow(meetingTypes, requireMeetingType) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is not null)
            await RunSafelyAsync(() => _viewModel.SaveRecurrenceAsync(dialog.Result));
    }

    private async void DeleteRecurrence_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid id }) return;
        var answer = WpfMessageBox.Show(this, "Удалить серию и её исключения? Будущие повторения исчезнут.",
            "Удаление повторения", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
            await RunSafelyAsync(() => _viewModel.DeleteRecurrenceAsync(id));
    }

    private async void DeleteAlarm_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AlarmListItem item }) return;
        var answer = WpfMessageBox.Show(this, $"Удалить будильник «{item.Title}»?",
            "Удаление будильника", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
            await RunSafelyAsync(() => _viewModel.DeleteAsync(item.Id));
    }

    private async void Enabled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not WpfCheckBox { DataContext: AlarmListItem item } checkBox) return;
        await RunSafelyAsync(() => _viewModel.SetEnabledAsync(item.Id, checkBox.IsChecked == true));
    }

    private async Task RunSafelyAsync(Func<Task> action)
    {
        try
        {
            await action();
            await ReconcileScheduleAsync();
            await SyncOutboxAsync();
        }
        catch (Exception exception)
        {
            WpfMessageBox.Show(this, exception.Message, "Не удалось сохранить изменения",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}