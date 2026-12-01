using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    private bool _updatingMonthSelector;

    public CalendarWindow(IEnumerable<Meeting> meetings, Action<Meeting> openMeeting)
    {
        InitializeComponent();
        _meetings = meetings.OrderBy(x => x.MeetingAt).ToArray();
        _openMeeting = openMeeting;
        var today = DateOnly.FromDateTime(DateTime.Today);
        _month = new DateOnly(today.Year, today.Month, 1);
        _selectedDate = today;

        var monthNames = Enumerable.Range(1, 12)
            .Select(month => CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(month))
            .ToArray();
        MonthSelector.ItemsSource = monthNames;
        _updatingMonthSelector = true;
        MonthSelector.SelectedIndex = _month.Month - 1;
        _updatingMonthSelector = false;

        foreach (var day in new[] { "Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс" })
            WeekdayHeader.Children.Add(new TextBlock
            {
                Text = day,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brush("DayBellMuted"),
                Margin = new Thickness(2, 0, 2, 6)
            });
        RenderCalendar();
    }

    private SolidColorBrush Brush(string key) => (SolidColorBrush)FindResource(key);

    private void RenderCalendar()
    {
        YearButton.Content = _month.Year.ToString(CultureInfo.InvariantCulture);
        MonthButton.Content = CultureInfo.CurrentCulture.DateTimeFormat.GetMonthName(_month.Month);
        _updatingMonthSelector = true;
        MonthSelector.SelectedIndex = _month.Month - 1;
        _updatingMonthSelector = false;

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
                Margin = new Thickness(2),
                Padding = new Thickness(2),
                MinHeight = 40,
                Background = date == _selectedDate ? Brush("DayBellNavSelected") : Brush("DayBellCard"),
                BorderBrush = date == _selectedDate ? Brush("DayBellAccent") : Brush("DayBellLine"),
                BorderThickness = new Thickness(date == _selectedDate ? 1.5 : 0.6),
                Foreground = isCurrentMonth ? Brush("DayBellText") : Brush("DayBellMuted"),
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                ToolTip = count == 0 ? date.ToString("dd.MM.yyyy") : $"{date:dd.MM.yyyy} · встреч: {count}"
            };
            var stack = new StackPanel
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            stack.Children.Add(new TextBlock
            {
                Text = date.Day.ToString(CultureInfo.InvariantCulture),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                FontWeight = date == today ? FontWeights.Bold : FontWeights.Normal,
                Opacity = isCurrentMonth ? 1 : 0.45
            });
            if (count > 0)
                stack.Children.Add(new TextBlock
                {
                    Text = "● " + count,
                    FontSize = 9,
                    Foreground = Brush("DayBellAccent"),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    Margin = new Thickness(0, 1, 0, 0)
                });
            button.Content = stack;
            button.Click += (_, _) =>
            {
                _selectedDate = date;
                _month = new DateOnly(date.Year, date.Month, 1);
                RenderCalendar();
            };
            DaysGrid.Children.Add(button);
        }

        SelectedDateLabel.Text = _selectedDate.ToDateTime(TimeOnly.MinValue)
            .ToString("dddd, d MMMM yyyy", CultureInfo.CurrentCulture);
        MeetingsPanel.Children.Clear();
        var selected = _meetings
            .Where(x => DateOnly.FromDateTime(x.MeetingAt.LocalDateTime) == _selectedDate)
            .OrderBy(x => x.MeetingAt)
            .ToArray();
        if (selected.Length == 0)
            MeetingsPanel.Children.Add(new TextBlock
            {
                Text = "На этот день встреч нет.",
                Foreground = Brush("DayBellMuted"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 8, 2, 0)
            });

        foreach (var meeting in selected)
        {
            var button = new Button
            {
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch,
                Padding = new Thickness(11, 9, 11, 9),
                Margin = new Thickness(0, 0, 0, 8),
                Background = Brush("DayBellSurface"),
                BorderBrush = Brush("DayBellLine")
            };
            var content = new StackPanel();
            content.Children.Add(new TextBlock
            {
                Text = meeting.MeetingAt.ToLocalTime().ToString("HH:mm"),
                FontSize = 11,
                Foreground = Brush("DayBellAccent"),
                FontWeight = FontWeights.SemiBold
            });
            content.Children.Add(new TextBlock
            {
                Text = meeting.Title,
                FontSize = 13,
                Foreground = Brush("DayBellText"),
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0)
            });
            if (!string.IsNullOrWhiteSpace(meeting.Description))
                content.Children.Add(new TextBlock
                {
                    Text = meeting.Description,
                    FontSize = 11,
                    Foreground = Brush("DayBellMuted"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 3, 0, 0),
                    MaxHeight = 48
                });
            button.Content = content;
            button.Click += (_, _) => _openMeeting(meeting);
            MeetingsPanel.Children.Add(button);
        }
    }

    private void YearButton_Click(object sender, RoutedEventArgs e)
    {
        YearButton.Visibility = Visibility.Collapsed;
        YearInput.Text = _month.Year.ToString(CultureInfo.InvariantCulture);
        YearInput.Visibility = Visibility.Visible;
        YearInput.Focus();
        YearInput.SelectAll();
    }

    private void YearInput_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitYearInput();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            YearInput.Visibility = Visibility.Collapsed;
            YearButton.Visibility = Visibility.Visible;
            e.Handled = true;
        }
    }

    private void YearInput_LostFocus(object sender, RoutedEventArgs e) => CommitYearInput();

    private void CommitYearInput()
    {
        if (YearInput.Visibility != Visibility.Visible)
            return;

        if (int.TryParse(YearInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            && year is >= 1 and <= 9999)
        {
            _month = new DateOnly(year, _month.Month, 1);
            if (_selectedDate.Year != year)
                _selectedDate = new DateOnly(year, _month.Month, 1);
            RenderCalendar();
        }

        YearInput.Visibility = Visibility.Collapsed;
        YearButton.Visibility = Visibility.Visible;
    }

    private void MonthButton_Click(object sender, RoutedEventArgs e)
    {
        MonthButton.Visibility = Visibility.Collapsed;
        MonthSelector.Visibility = Visibility.Visible;
        MonthSelector.SelectedIndex = _month.Month - 1;
        MonthSelector.Focus();
        MonthSelector.IsDropDownOpen = true;
    }

    private void MonthSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingMonthSelector || MonthSelector.SelectedIndex < 0)
            return;

        var month = MonthSelector.SelectedIndex + 1;
        _month = new DateOnly(_month.Year, month, 1);
        if (_selectedDate.Month != month || _selectedDate.Year != _month.Year)
            _selectedDate = new DateOnly(_month.Year, month, 1);
        RenderCalendar();
        MonthSelector.Visibility = Visibility.Collapsed;
        MonthButton.Visibility = Visibility.Visible;
    }

    private void MonthSelector_DropDownClosed(object sender, EventArgs e)
    {
        if (MonthSelector.Visibility == Visibility.Visible)
        {
            MonthSelector.Visibility = Visibility.Collapsed;
            MonthButton.Visibility = Visibility.Visible;
        }
    }

    private void DateInputBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        var formats = new[] { "dd.MM.yyyy", "d.M.yyyy", "yyyy-MM-dd" };
        if (DateOnly.TryParseExact(DateInputBox.Text.Trim(), formats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date))
        {
            _selectedDate = date;
            _month = new DateOnly(date.Year, date.Month, 1);
            RenderCalendar();
            DateInputBox.Clear();
            DateInputBox.ToolTip = "Введите дату в формате дд.мм.гггг и нажмите Enter";
        }
        else
        {
            DateInputBox.ToolTip = "Не удалось распознать дату. Используйте дд.мм.гггг";
            DateInputBox.SelectAll();
        }

        e.Handled = true;
    }

    private void PreviousMonth_Click(object sender, RoutedEventArgs e)
    {
        _month = _month.AddMonths(-1);
        RenderCalendar();
    }

    private void NextMonth_Click(object sender, RoutedEventArgs e)
    {
        _month = _month.AddMonths(1);
        RenderCalendar();
    }

    private void Today_Click(object sender, RoutedEventArgs e)
    {
        _selectedDate = DateOnly.FromDateTime(DateTime.Today);
        _month = new DateOnly(_selectedDate.Year, _selectedDate.Month, 1);
        RenderCalendar();
    }
}