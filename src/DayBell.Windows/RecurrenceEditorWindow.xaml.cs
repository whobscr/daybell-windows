using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using DayBell.Core.Recurrence;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public partial class RecurrenceEditorWindow : Window
{
    public WeeklyRecurrence? Result { get; private set; }

    private readonly Dictionary<DayOfWeek, System.Windows.Controls.TextBox> _weekdayTimeInputs = [];
    private readonly Dictionary<DayOfWeek, string> _weekdayTimeValues =
        Enum.GetValues<DayOfWeek>().ToDictionary(day => day, _ => "08:00");

    private readonly bool _requireMeetingType;

    public RecurrenceEditorWindow(IReadOnlyList<PersonalHubMeetingTypeDto>? meetingTypes = null, bool requireMeetingType = false)
    {
        InitializeComponent();
        _requireMeetingType = requireMeetingType;
        MeetingTypeInput.ItemsSource = MeetingTypeOption.Create(meetingTypes ?? [], requireMeetingType);
        if (!requireMeetingType) MeetingTypeInput.SelectedIndex = 0;
        StartDateInput.SelectedDate = DateTime.Today;
        Monday.IsChecked = true;
        Tuesday.IsChecked = true;
        Wednesday.IsChecked = true;
        Thursday.IsChecked = true;
        Friday.IsChecked = true;
        RefreshWeekdayTimesPanel();
    }

    private void DaySelectionChanged(object sender, RoutedEventArgs e) => RefreshWeekdayTimesPanel();

    private void RefreshWeekdayTimesPanel()
    {
        foreach (var (day, input) in _weekdayTimeInputs)
            _weekdayTimeValues[day] = input.Text;

        WeekdayTimesPanel.Children.Clear();
        _weekdayTimeInputs.Clear();
        foreach (var day in SelectedDays())
        {
            var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
            row.Children.Add(new TextBlock
            {
                Text = DayLabel(day),
                VerticalAlignment = VerticalAlignment.Center
            });
            var input = new System.Windows.Controls.TextBox
            {
                Text = _weekdayTimeValues[day],
                Width = 104,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 2, 0, 2)
            };
            Grid.SetColumn(input, 1);
            row.Children.Add(input);
            WeekdayTimesPanel.Children.Add(row);
            _weekdayTimeInputs[day] = input;
        }
    }

    private IEnumerable<DayOfWeek> SelectedDays()
    {
        if (Monday.IsChecked == true) yield return DayOfWeek.Monday;
        if (Tuesday.IsChecked == true) yield return DayOfWeek.Tuesday;
        if (Wednesday.IsChecked == true) yield return DayOfWeek.Wednesday;
        if (Thursday.IsChecked == true) yield return DayOfWeek.Thursday;
        if (Friday.IsChecked == true) yield return DayOfWeek.Friday;
        if (Saturday.IsChecked == true) yield return DayOfWeek.Saturday;
        if (Sunday.IsChecked == true) yield return DayOfWeek.Sunday;
    }

    private static string DayLabel(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "Понедельник",
        DayOfWeek.Tuesday => "Вторник",
        DayOfWeek.Wednesday => "Среда",
        DayOfWeek.Thursday => "Четверг",
        DayOfWeek.Friday => "Пятница",
        DayOfWeek.Saturday => "Суббота",
        DayOfWeek.Sunday => "Воскресенье",
        _ => day.ToString()
    };

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        var selectedTypeId = MeetingTypeInput.SelectedValue is Guid typeId ? typeId : (Guid?)null;
        if (_requireMeetingType && selectedTypeId is null)
        {
            ShowError("Выберите тип встречи. Он обязателен в настройках календаря.");
            return;
        }
        if (string.IsNullOrWhiteSpace(TitleInput.Text))
        {
            ShowError("Укажите название повторения.");
            return;
        }
        if (StartDateInput.SelectedDate is null)
        {
            ShowError("Выберите дату начала.");
            return;
        }
        if (!int.TryParse(LeadInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lead) || lead is < 0 or > 1440)
        {
            ShowError("Время предупреждения должно быть от 0 до 1440 минут.");
            return;
        }

        var days = SelectedDays().ToList();
        if (days.Count == 0)
        {
            ShowError("Выберите хотя бы один день недели.");
            return;
        }

        var start = DateOnly.FromDateTime(StartDateInput.SelectedDate.Value);
        DateOnly? end = EndDateInput.SelectedDate is null ? null : DateOnly.FromDateTime(EndDateInput.SelectedDate.Value);
        if (end is not null && end < start)
        {
            ShowError("Дата окончания не может быть раньше даты начала.");
            return;
        }

        var weekdayTimes = new Dictionary<DayOfWeek, int>();
        foreach (var day in days)
        {
            var value = _weekdayTimeInputs[day].Text.Trim();
            if (!TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
            {
                ShowError($"Время для дня «{DayLabel(day)}» должно быть в формате ЧЧ:ММ.");
                return;
            }
            weekdayTimes[day] = time.Hour * 60 + time.Minute;
        }

        Result = new WeeklyRecurrence
        {
            Title = TitleInput.Text.Trim(),
            Source = SourceInput.Text.Trim(),
            Description = DescriptionInput.Text.Trim(),
            LeadMinutes = lead,
            DaysOfWeekMask = WeeklyRecurrence.DaysMask(days),
            LocalTimeMinutes = weekdayTimes[days.OrderBy(day => ((int)day + 6) % 7).First()],
            WeekdayTimes = weekdayTimes,
            TimeZoneId = TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var ianaTimeZoneId)
                ? ianaTimeZoneId
                : TimeZoneInfo.Local.Id,
            StartDate = start,
            EndDate = end,
            MeetingTypeId = selectedTypeId
        }.Validate();
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
