using System.Globalization;
using System.Windows;
using DayBell.Core.Recurrence;

namespace DayBell.Windows;

public partial class RecurrenceEditorWindow : Window
{
    public WeeklyRecurrence? Result { get; private set; }

    public RecurrenceEditorWindow()
    {
        InitializeComponent();
        StartDateInput.SelectedDate = DateTime.Today;
        Monday.IsChecked = true;
        Tuesday.IsChecked = true;
        Wednesday.IsChecked = true;
        Thursday.IsChecked = true;
        Friday.IsChecked = true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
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
        if (!TimeOnly.TryParseExact(TimeInput.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            ShowError("Время должно быть в формате ЧЧ:ММ.");
            return;
        }
        if (!int.TryParse(LeadInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lead) || lead is < 0 or > 1440)
        {
            ShowError("Время предупреждения должно быть от 0 до 1440 минут.");
            return;
        }

        var days = new List<DayOfWeek>();
        if (Monday.IsChecked == true) days.Add(DayOfWeek.Monday);
        if (Tuesday.IsChecked == true) days.Add(DayOfWeek.Tuesday);
        if (Wednesday.IsChecked == true) days.Add(DayOfWeek.Wednesday);
        if (Thursday.IsChecked == true) days.Add(DayOfWeek.Thursday);
        if (Friday.IsChecked == true) days.Add(DayOfWeek.Friday);
        if (Saturday.IsChecked == true) days.Add(DayOfWeek.Saturday);
        if (Sunday.IsChecked == true) days.Add(DayOfWeek.Sunday);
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

        Result = new WeeklyRecurrence
        {
            Title = TitleInput.Text.Trim(),
            Source = SourceInput.Text.Trim(),
            Description = DescriptionInput.Text.Trim(),
            LeadMinutes = lead,
            DaysOfWeekMask = WeeklyRecurrence.DaysMask(days),
            LocalTimeMinutes = time.Hour * 60 + time.Minute,
            TimeZoneId = TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var ianaTimeZoneId)
                ? ianaTimeZoneId
                : TimeZoneInfo.Local.Id,
            StartDate = start,
            EndDate = end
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
