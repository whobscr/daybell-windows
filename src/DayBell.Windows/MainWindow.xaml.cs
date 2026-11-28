using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Core.Recurrence;
using DayBell.Windows.Persistence;
using DayBell.Windows.Runtime;
using DayBell.Windows.Sync;
using Forms = System.Windows.Forms;

namespace DayBell.Windows;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;
    private readonly SqliteDayBellStore _store;
    private readonly AlarmRuntime _alarmRuntime = new(new WindowsAlarmScheduler());
    private readonly DispatcherTimer _reconcileTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly Forms.NotifyIcon _trayIcon;
    private bool _isFiring;
    private bool _isSyncing;
    private bool _allowClose;
    private CancellationTokenSource? _realtimeSyncCancellation;

    public MainWindow()
    {
        InitializeComponent();
        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell");
        _store = new SqliteDayBellStore(Path.Combine(dataDirectory, "daybell.db"));
        _viewModel = new MainWindowViewModel(_store);
        DataContext = _viewModel;

        _trayIcon = CreateTrayIcon();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
                HideToTray();
        };
        Closing += (_, e) =>
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                HideToTray();
            }
        };
        Loaded += MainWindow_Loaded;
        _reconcileTimer.Tick += async (_, _) =>
        {
            await ReconcileScheduleAsync();
            await SyncOutboxAsync();
        };
        _reconcileTimer.Start();
        Closed += (_, _) =>
        {
            _reconcileTimer.Stop();
            _realtimeSyncCancellation?.Cancel();
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        };
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        var openItem = new Forms.ToolStripMenuItem("Открыть DayBell");
        openItem.Click += (_, _) => ShowFromTray();
        var startupItem = new Forms.ToolStripMenuItem("Запускать вместе с Windows")
        {
            CheckOnClick = true
        };
        startupItem.Checked = WindowsStartupRegistration.IsEnabled();
        startupItem.CheckedChanged += (_, _) =>
        {
            try { WindowsStartupRegistration.SetEnabled(startupItem.Checked); }
            catch (Exception exception)
            {
                startupItem.Checked = WindowsStartupRegistration.IsEnabled();
                MessageBox.Show(this, exception.Message, "Автозапуск", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        };
        var exitItem = new Forms.ToolStripMenuItem("Выход");
        exitItem.Click += (_, _) =>
        {
            _allowClose = true;
            Close();
            Application.Current.Shutdown();
        };
        menu.Items.Add(openItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(startupItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        var icon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "DayBell — будильники",
            ContextMenuStrip = menu,
            Visible = true
        };
        icon.DoubleClick += (_, _) => ShowFromTray();
        return icon;
    }

    private void HideToTray()
    {
        Hide();
        _trayIcon.Visible = true;
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    public async Task ActivateFromIpcAsync(string payload)
    {
        ShowFromTray();
        var args = App.ParseActivationArguments(payload);
        var fireIndex = Array.FindIndex(args, x => string.Equals(x, "--fire", StringComparison.OrdinalIgnoreCase));
        if (fireIndex >= 0 && fireIndex + 1 < args.Length &&
            Guid.TryParse(args[fireIndex + 1], out var meetingId))
            await FireAsync(meetingId);
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.LoadAsync();
            await ReconcileScheduleAsync();
            await ReconcilePersonalHubSnapshotAsync();
            await SyncOutboxAsync();
            _realtimeSyncCancellation = new CancellationTokenSource();
            _ = RunRealtimeSyncLoopAsync(_realtimeSyncCancellation.Token);
            var args = Environment.GetCommandLineArgs();
            var fireIndex = Array.FindIndex(args, x => string.Equals(x, "--fire", StringComparison.OrdinalIgnoreCase));
            if (fireIndex >= 0 && fireIndex + 1 < args.Length && Guid.TryParse(args[fireIndex + 1], out var meetingId))
                await FireAsync(meetingId);
            else
                await FireNextMissedAlarmAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Не удалось запустить DayBell.\\n\\n{exception.Message}",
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
            var credentials = await new PersonalHubCredentialStore(credentialsPath).LoadAsync();
            if (credentials is null) return;
            using var client = new PersonalHubClient(credentials);
            var snapshot = await client.GetSnapshotAsync();
            await _store.ApplyServerSnapshotAsync(snapshot.ToDomainSnapshot());
            await _viewModel.LoadAsync();
            await ReconcileScheduleAsync();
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
                var credentials = await credentialStore.LoadAsync(cancellationToken);
                if (credentials is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                    continue;
                }

                var realtime = new PersonalHubRealtimeSync(_store, credentials, async () =>
                {
                    await _viewModel.LoadAsync();
                    await ReconcileScheduleAsync();
                });
                await realtime.RunSessionAsync(cancellationToken);
                retryDelay = TimeSpan.FromSeconds(2);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine($"PersonalHub realtime session ended: {exception.Message}");
                try { await Task.Delay(retryDelay, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                retryDelay = TimeSpan.FromSeconds(Math.Min(retryDelay.TotalSeconds * 2, 60));
            }
        }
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
            var credentials = await new PersonalHubCredentialStore(credentialsPath).LoadAsync();
            if (credentials is null) return;

            using var client = new PersonalHubClient(credentials);
            var result = await new PersonalHubOutboxSync(_store, client).SyncAsync();
            if (result.Conflicts > 0)
                System.Diagnostics.Debug.WriteLine($"PersonalHub sync paused on {result.Conflicts} conflict(s).");
            if (result.StoppedByNetworkFailure)
                System.Diagnostics.Debug.WriteLine("PersonalHub is unavailable; pending mutations remain in the local outbox.");
        }
        catch (Exception exception)
        {
            System.Diagnostics.Debug.WriteLine($"PersonalHub outbox sync failed: {exception}");
        }
        finally { _isSyncing = false; }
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

    private void PersonalHubSettings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new PersonalHubSettingsWindow(_store, async () =>
        {
            await _viewModel.LoadAsync();
            await ReconcileScheduleAsync();
        }) { Owner = this };
        dialog.ShowDialog();
    }

    private async void AddAlarm_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AlarmEditorWindow { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is not null)
            await RunSafelyAsync(() => _viewModel.SaveAsync(dialog.Result));
    }

    private async void EditAlarm_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AlarmListItem item }) return;
        var current = await _viewModel.GetMeetingAsync(item.Id);
        if (current is null) return;
        var dialog = new AlarmEditorWindow(current) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is not null)
            await RunSafelyAsync(() => _viewModel.SaveAsync(dialog.Result));
    }

    private async void AddRecurrence_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new RecurrenceEditorWindow { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Result is not null)
            await RunSafelyAsync(() => _viewModel.SaveRecurrenceAsync(dialog.Result));
    }

    private async void DeleteRecurrence_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: Guid id }) return;
        var answer = MessageBox.Show(this, "Удалить серию и её исключения? Будущие повторения исчезнут.",
            "Удаление повторения", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
            await RunSafelyAsync(() => _viewModel.DeleteRecurrenceAsync(id));
    }

    private async void DeleteAlarm_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AlarmListItem item }) return;
        var answer = MessageBox.Show(this, $"Удалить будильник «{item.Title}»?",
            "Удаление будильника", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
            await RunSafelyAsync(() => _viewModel.DeleteAsync(item.Id));
    }

    private async void Enabled_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: AlarmListItem item } checkBox) return;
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
            MessageBox.Show(this, exception.Message, "Не удалось сохранить изменения",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
