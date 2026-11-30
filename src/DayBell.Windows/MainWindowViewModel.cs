using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Core.Recurrence;

namespace DayBell.Windows;

public sealed class MainWindowViewModel(IDayBellStore store) : INotifyPropertyChanged
{
    private string _nextAlarmTime = "—";
    private string _nextAlarmDescription = "Нет активных будильников";

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<AlarmListItem> Alarms { get; } = [];
    public ObservableCollection<RecurrenceListItem> Recurrences { get; } = [];
    public ObservableCollection<AlarmListItem> ScheduleAlarms { get; } = [];
    public ObservableCollection<AlarmListItem> HistoryAlarms { get; } = [];

    public string Greeting => DateTime.Now.Hour switch
    {
        < 6 => "Доброй ночи",
        < 12 => "Доброе утро",
        < 18 => "Добрый день",
        _ => "Добрый вечер"
    };

    public string NextAlarmTime
    {
        get => _nextAlarmTime;
        private set { _nextAlarmTime = value; OnPropertyChanged(); }
    }

    public string NextAlarmDescription
    {
        get => _nextAlarmDescription;
        private set { _nextAlarmDescription = value; OnPropertyChanged(); }
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await store.InitializeAsync(cancellationToken);
        var meetings = await store.GetMeetingsAsync(cancellationToken);
        var series = await store.GetRecurrencesAsync(cancellationToken);

        Alarms.Clear();
        foreach (var meeting in meetings)
            Alarms.Add(AlarmListItem.From(meeting));

        var today = DateOnly.FromDateTime(DateTime.Today);
        var until = today.AddDays(90);
        foreach (var recurrence in series.Where(x => x.IsActive))
        {
            var exceptions = meetings
                .Where(x => x.RecurrenceSeriesId == recurrence.Id && x.OccurrenceDate is not null)
                .ToDictionary(x => x.OccurrenceDate!.Value);
            foreach (var occurrence in RecurrenceMaterializer.CreateOccurrences(recurrence, today, until, exceptions))
                Alarms.Add(AlarmListItem.From(occurrence));
        }

        Recurrences.Clear();
        foreach (var recurrence in series)
            Recurrences.Add(RecurrenceListItem.From(recurrence));

        SortAlarms();
        RefreshViews();
        RefreshNextAlarm();
    }

    public Task<Meeting?> GetMeetingAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var visible = Alarms.FirstOrDefault(x => x.Id == id)?.Meeting;
        return visible is not null ? Task.FromResult<Meeting?>(visible) : store.GetMeetingAsync(id, cancellationToken);
    }

    public IReadOnlyList<Meeting> GetAllMeetings() =>
        Alarms.Select(x => x.Meeting).ToArray();

    public async Task SaveAsync(Meeting meeting, CancellationToken cancellationToken = default)
    {
        await store.SaveMeetingAsync(meeting, cancellationToken);
        var existing = Alarms.FirstOrDefault(x => x.Id == meeting.Id);
        if (existing is null)
            Alarms.Add(AlarmListItem.From(meeting));
        else
            existing.Update(meeting);
        SortAlarms();
        RefreshViews();
        RefreshNextAlarm();
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var item = Alarms.FirstOrDefault(x => x.Id == id);
        if (item is null) return;

        if (item.Meeting.RecurrenceSeriesId is not null)
        {
            await SaveAsync(item.Meeting with { Cancelled = true, IsRecurrenceException = true }, cancellationToken);
            return;
        }

        await store.DeleteMeetingAsync(id, cancellationToken);
        Alarms.Remove(item);
        RefreshViews();
        RefreshNextAlarm();
    }

    public async Task SetEnabledAsync(Guid id, bool enabled, CancellationToken cancellationToken = default)
    {
        var item = Alarms.FirstOrDefault(x => x.Id == id);
        if (item is null) return;
        var meeting = item.Meeting with
        {
            Cancelled = !enabled,
            IsRecurrenceException = item.Meeting.RecurrenceSeriesId is not null
        };
        await SaveAsync(meeting, cancellationToken);
    }

    public async Task SaveRecurrenceAsync(WeeklyRecurrence recurrence, CancellationToken cancellationToken = default)
    {
        await store.SaveRecurrenceAsync(recurrence, cancellationToken);
        await LoadAsync(cancellationToken);
    }

    public async Task DeleteRecurrenceAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await store.DeleteRecurrenceAsync(id, cancellationToken);
        await LoadAsync(cancellationToken);
    }

    public void RefreshTimeBasedViews()
    {
        RefreshViews();
        RefreshNextAlarm();
    }

    private void RefreshViews()
    {
        var now = DateTimeOffset.Now;
        ScheduleAlarms.Clear();
        foreach (var item in Alarms.Where(x => !x.Cancelled && !x.Completed && x.MeetingAt >= now))
            ScheduleAlarms.Add(item);
        HistoryAlarms.Clear();
        foreach (var item in Alarms.Where(x => x.Completed || x.MeetingAt < now).OrderByDescending(x => x.MeetingAt))
            HistoryAlarms.Add(item);
    }

    private void SortAlarms()
    {
        var ordered = Alarms.OrderBy(x => x.MeetingAt).ToArray();
        Alarms.Clear();
        foreach (var item in ordered) Alarms.Add(item);
    }

    private void RefreshNextAlarm()
    {
        var now = DateTimeOffset.Now;
        var next = Alarms.Where(x => !x.Cancelled && !x.Completed && x.MeetingAt.AddMinutes(-x.LeadMinutes) > now)
            .OrderBy(x => x.MeetingAt.AddMinutes(-x.LeadMinutes))
            .FirstOrDefault();

        NextAlarmTime = next is null ? "—" : next.MeetingAt.AddMinutes(-next.LeadMinutes).ToLocalTime().ToString("HH:mm");
        NextAlarmDescription = next is null
            ? "Нет предстоящих активных сигналов"
            : $"{next.Title} · {next.MeetingAt.ToLocalTime():dd MMMM}";
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class AlarmListItem : INotifyPropertyChanged
{
    private Meeting _meeting;

    private AlarmListItem(Meeting meeting) => _meeting = meeting;

    public event PropertyChangedEventHandler? PropertyChanged;
    public Meeting Meeting => _meeting;
    public Guid Id => _meeting.Id;
    public DateTimeOffset MeetingAt => _meeting.MeetingAt;
    public int LeadMinutes => _meeting.LeadMinutes;
    public bool Cancelled => _meeting.Cancelled;
    public bool Completed => _meeting.Completed;
    public string Time => _meeting.MeetingAt.ToLocalTime().ToString("HH:mm");
    public string Title => _meeting.Title;
    public string Schedule => _meeting.RecurrenceSeriesId is null
        ? $"{_meeting.MeetingAt.ToLocalTime():ddd, dd MMM} · сигнал за {_meeting.LeadMinutes} мин"
        : $"{_meeting.MeetingAt.ToLocalTime():ddd, dd MMM} · повторение · сигнал за {_meeting.LeadMinutes} мин";
    public string Accent => _meeting.Cancelled ? "#A4A5AE" : _meeting.Completed ? "#159A83" : "#465DCE";
    public bool IsEnabled => !_meeting.Cancelled;

    public static AlarmListItem From(Meeting meeting) => new(meeting);

    public void Update(Meeting meeting)
    {
        _meeting = meeting;
        foreach (var property in new[] { nameof(Meeting), nameof(Time), nameof(Title), nameof(Schedule), nameof(Accent), nameof(IsEnabled), nameof(MeetingAt), nameof(LeadMinutes), nameof(Cancelled), nameof(Completed) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
    }
}

public sealed record RecurrenceListItem(Guid Id, string Title, string Schedule)
{
    public static RecurrenceListItem From(WeeklyRecurrence recurrence)
    {
        var days = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday };
        var labels = new[] { "Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс" };
        var selected = days.Select((day, index) => (day, labels[index]))
            .Where(x => (recurrence.DaysOfWeekMask & (1 << (((int)x.day + 6) % 7))) != 0)
            .Select(x => x.Item2);
        return new RecurrenceListItem(recurrence.Id, recurrence.Title,
            $"{string.Join(", ", selected)} · {TimeOnly.MinValue.Add(TimeSpan.FromMinutes(recurrence.LocalTimeMinutes)):HH:mm}");
    }
}
