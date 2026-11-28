using System.Globalization;
using System.Windows;
using DayBell.Core.Meetings;

namespace DayBell.Windows;

public partial class AlarmEditorWindow : Window
{
    private readonly Meeting? _original;

    public Meeting? Result { get; private set; }

    public AlarmEditorWindow(Meeting? meeting = null)
    {
        InitializeComponent();
        _original = meeting;
        HeaderText.Text = meeting is null ? "Новый будильник" : "Редактировать будильник";
        TitleInput.Text = meeting?.Title ?? string.Empty;
        DateInput.SelectedDate = meeting?.MeetingAt.LocalDateTime.Date ?? DateTime.Today;
        TimeInput.Text = meeting?.MeetingAt.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "08:00";
        SourceInput.Text = meeting?.Source ?? string.Empty;
        DescriptionInput.Text = meeting?.Description ?? string.Empty;
        LeadInput.Text = (meeting?.LeadMinutes ?? 5).ToString(CultureInfo.InvariantCulture);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;

        if (string.IsNullOrWhiteSpace(TitleInput.Text))
        {
            ShowError("Укажите название будильника.");
            return;
        }

        if (DateInput.SelectedDate is null)
        {
            ShowError("Выберите дату.");
            return;
        }

        if (!TimeOnly.TryParseExact(TimeInput.Text.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            ShowError("Время должно быть в формате ЧЧ:ММ, например 08:30.");
            return;
        }

        if (!int.TryParse(LeadInput.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lead) || lead is < 0 or > 1440)
        {
            ShowError("Время предупреждения должно быть от 0 до 1440 минут.");
            return;
        }

        var localDateTime = DateInput.SelectedDate.Value.Date.Add(time.ToTimeSpan());
        var meetingAt = new DateTimeOffset(DateTime.SpecifyKind(localDateTime, DateTimeKind.Local));

        Result = new Meeting
        {
            Id = _original?.Id ?? Guid.NewGuid(),
            MeetingAt = meetingAt,
            Title = TitleInput.Text.Trim(),
            Source = SourceInput.Text.Trim(),
            Description = DescriptionInput.Text.Trim(),
            LeadMinutes = lead,
            Cancelled = _original?.Cancelled ?? false,
            Completed = _original?.Completed ?? false,
            SnoozeUntil = _original?.SnoozeUntil,
            SnoozeCount = _original?.SnoozeCount ?? 0,
            RecurrenceSeriesId = _original?.RecurrenceSeriesId,
            OccurrenceDate = _original?.OccurrenceDate,
            IsRecurrenceException = _original?.RecurrenceSeriesId is not null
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
