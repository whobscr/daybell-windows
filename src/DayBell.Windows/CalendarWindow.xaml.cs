using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Globalization;
using Button = System.Windows.Controls.Button;
using DayBell.Core.Meetings;

namespace DayBell.Windows;

public partial class CalendarWindow : System.Windows.Controls.UserControl
{
    private readonly IReadOnlyList<Meeting> _meetings;
    private readonly Action<Meeting> _openMeeting;
    private DateOnly _month;
    private DateOnly _selectedDate;

    public CalendarWindow(IEnumerable<Meeting> meetings, Action<Meeting> openMeeting)
    {
        InitializeComponent();
        _meetings = meetings.OrderBy(x => x.MeetingAt).ToArray();
        _openMeeting = openMeeting;
        var today = DateOnly.FromDateTime(DateTime.Today);
        _month = new DateOnly(today.Year, today.Month, 1);
        _selectedDate = today;
        foreach (var day in new[] { "Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс" })
            WeekdayHeader.Children.Add(new TextBlock { Text = day, HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                FontWeight = FontWeights.SemiBold, Foreground = Brush("DayBellMuted"), Margin = new Thickness(2, 0, 2, 6) });
        RenderCalendar();
    }

    private SolidColorBrush Brush(string key) => (SolidColorBrush)FindResource(key);

    private void RenderCalendar()
    {
        MonthLabel.Text = $"{_month.Year} {CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(_month.Month)}";
        DaysGrid.Children.Clear();
        var firstOffset = ((int)_month.DayOfWeek + 6) % 7;
        var start = _month.AddDays(-firstOffset);
        var today = DateOnly.FromDateTime(DateTime.Today);
        for (var index = 0; index < 42; index++)
        {
            var date = start.AddDays(index);
            var count = _meetings.Count(x => DateOnly.FromDateTime(x.MeetingAt.LocalDateTime) == date);
            var isCurrentMonth = date.Month == _month.Month;
            var button = new Button
            {
                Margin = new Thickness(2), Padding = new Thickness(2), MinHeight = 40,
                Background = date == _selectedDate ? Brush("DayBellNavSelected") : Brush("DayBellCard"),
                BorderBrush = date == _selectedDate ? Brush("DayBellAccent") : Brush("DayBellLine"),
                BorderThickness = new Thickness(date == _selectedDate ? 1.5 : 0.6),
                Foreground = isCurrentMonth ? Brush("DayBellText") : Brush("DayBellMuted"),
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = count == 0 ? date.ToString("dd.MM.yyyy") : $"{date:dd.MM.yyyy} · встреч: {count}"
            };
            var stack = new StackPanel { HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(new TextBlock { Text = date.Day.ToString(), HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                FontWeight = date == today ? FontWeights.Bold : FontWeights.Normal, Opacity = isCurrentMonth ? 1 : 0.45 });
            if (count > 0)
                stack.Children.Add(new TextBlock { Text = "● " + count, FontSize = 9, Foreground = Brush("DayBellAccent"),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center, Margin = new Thickness(0, 1, 0, 0) });
            button.Content = stack;
            button.Click += (_, _) => { _selectedDate = date; RenderCalendar(); };
            DaysGrid.Children.Add(button);
        }
        SelectedDateLabel.Text = _selectedDate.ToDateTime(TimeOnly.MinValue).ToString("dddd, d MMMM yyyy");
        MeetingsPanel.Children.Clear();
        var selected = _meetings.Where(x => DateOnly.FromDateTime(x.MeetingAt.LocalDateTime) == _selectedDate)
            .OrderBy(x => x.MeetingAt).ToArray();
        if (selected.Length == 0)
            MeetingsPanel.Children.Add(new TextBlock { Text = "На этот день встреч нет.", Foreground = Brush("DayBellMuted"),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 8, 2, 0) });
        foreach (var meeting in selected)
        {
            var button = new Button { HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch, Padding = new Thickness(11, 9, 11, 9),
                Margin = new Thickness(0, 0, 0, 8), Background = Brush("DayBellSurface"), BorderBrush = Brush("DayBellLine") };
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = meeting.MeetingAt.ToLocalTime().ToString("HH:mm"),
                FontSize = 11, Foreground = Brush("DayBellAccent"), FontWeight = FontWeights.SemiBold });
            content.Children.Add(new TextBlock { Text = meeting.Title, FontSize = 13, Foreground = Brush("DayBellText"),
                FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
            if (!string.IsNullOrWhiteSpace(meeting.Description))
                content.Children.Add(new TextBlock { Text = meeting.Description, FontSize = 11, Foreground = Brush("DayBellMuted"),
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0), MaxHeight = 48 });
            button.Content = content;
            button.Click += (_, _) => _openMeeting(meeting);
            MeetingsPanel.Children.Add(button);
        }
    }

    private void PreviousMonth_Click(object sender, RoutedEventArgs e) { _month = _month.AddMonths(-1); RenderCalendar(); }
    private void NextMonth_Click(object sender, RoutedEventArgs e) { _month = _month.AddMonths(1); RenderCalendar(); }
    private void Today_Click(object sender, RoutedEventArgs e)
    {
        _selectedDate = DateOnly.FromDateTime(DateTime.Today);
        _month = new DateOnly(_selectedDate.Year, _selectedDate.Month, 1);
        RenderCalendar();
    }
}