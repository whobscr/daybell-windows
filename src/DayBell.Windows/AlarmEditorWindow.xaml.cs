using System.Globalization;
using System.Windows;
using DayBell.Core.Meetings;
using DayBell.Core.Recurrence;
using DayBell.Windows.Sync;

namespace DayBell.Windows;

public partial class AlarmEditorWindow : Window
{
    private readonly Meeting? _original;
    private readonly bool _requireMeetingType;

    public Meeting? Result { get; private set; }
    public WeeklyRecurrence? RecurrenceResult { get; private set; }

    public AlarmEditorWindow(Meeting? meeting = null, IReadOnlyList<PersonalHubMeetingTypeDto>? meetingTypes = null, bool requireMeetingType = false)
    {
        InitializeComponent();
        _original = meeting;
        _requireMeetingType = requireMeetingType;
        MeetingTypeInput.ItemsSource = MeetingTypeOption.Create(meetingTypes ?? [], requireMeetingType, meeting?.MeetingTypeId);
        MeetingTypeInput.SelectedValue = meeting?.MeetingTypeId;
        if (MeetingTypeInput.SelectedIndex < 0 && !requireMeetingType) MeetingTypeInput.SelectedIndex = 0;
        HeaderText.Text = meeting is null ? "Новый будильник" : "Редактировать будильник";
        TitleInput.Text = meeting?.Title ?? string.Empty;
        DateInput.SelectedDate = meeting?.MeetingAt.LocalDateTime.Date ?? DateTime.Today;
        TimeInput.Text = meeting?.MeetingAt.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture) ?? "08:00";
        SourceInput.Text = meeting?.Source ?? string.Empty;
        DescriptionInput.Text = meeting?.Description ?? string.Empty;
        LeadInput.Text = (meeting?.LeadMinutes ?? 5).ToString(CultureInfo.InvariantCulture);
    }

    private void RepeatWeekly_Changed(object sender, RoutedEventArgs e)
    {
        if (RepeatOptionsPanel is not null)
            RepeatOptionsPanel.Visibility = RepeatWeeklyCheckBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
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

        var selectedTypeId = MeetingTypeInput.SelectedValue is Guid typeId ? typeId : (Guid?)null;
        if (_requireMeetingType && selectedTypeId is null)
        {
            ShowError("Выберите тип встречи. Он обязателен в настройках календаря.");
            return;
        }

        if (RepeatWeeklyCheckBox.IsChecked == true)
        {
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

            var start = DateOnly.FromDateTime(DateInput.SelectedDate.Value);
            DateOnly? end = RepeatEndDateInput.SelectedDate is null
                ? null : DateOnly.FromDateTime(RepeatEndDateInput.SelectedDate.Value);
            if (end is not null && end < start)
            {
                ShowError("Дата окончания не может быть раньше даты начала.");
                return;
            }

            RecurrenceResult = new WeeklyRecurrence
            {
                Title = TitleInput.Text.Trim(),
                Source = SourceInput.Text.Trim(),
                Description = DescriptionInput.Text.Trim(),
                LeadMinutes = lead,
                DaysOfWeekMask = WeeklyRecurrence.DaysMask(days),
                LocalTimeMinutes = time.Hour * 60 + time.Minute,
                TimeZoneId = TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana)
                    ? iana : TimeZoneInfo.Local.Id,
                StartDate = start,
                EndDate = end,
                MeetingTypeId = selectedTypeId
            }.Validate();
            DialogResult = true;
            return;
        }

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
            IsRecurrenceException = _original?.RecurrenceSeriesId is not null,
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
