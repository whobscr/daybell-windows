using System.IO;
using System.Windows;
using System.Windows.Controls;
using DayBell.Core.Meetings;
using DayBell.Core.Recurrence;
using DayBell.Windows.Persistence;

namespace DayBell.Windows;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _viewModel;

    public MainWindow()
    {
        InitializeComponent();
        var dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell");
        var store = new SqliteDayBellStore(Path.Combine(dataDirectory, "daybell.db"));
        _viewModel = new MainWindowViewModel(store);
        DataContext = _viewModel;
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _viewModel.LoadAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Не удалось открыть локальную базу DayBell.\n\n{exception.Message}",
                "Ошибка хранилища", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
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
        try { await action(); }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "Не удалось сохранить изменения",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
