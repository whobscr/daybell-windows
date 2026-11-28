using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DayBell.Windows;

public sealed class MainWindowViewModel : INotifyPropertyChanged
{
    private string _selectedSection = "Будильники";

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<AlarmPreview> Alarms { get; } =
    [
        new("08:00", "Работа", "Понедельник – пятница", true, "#465DCE"),
        new("09:30", "Выходной", "Суббота", false, "#159A83"),
        new("21:45", "Напоминание", "Каждый день", true, "#C47A35")
    ];

    public string SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (_selectedSection == value) return;
            _selectedSection = value;
            OnPropertyChanged();
        }
    }

    public string Greeting => "Добрый вечер";
    public string NextAlarmTime => "08:00";
    public string NextAlarmDescription => "Работа · через 11 ч 24 мин";

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed record AlarmPreview(
    string Time,
    string Title,
    string Schedule,
    bool IsEnabled,
    string Accent);
