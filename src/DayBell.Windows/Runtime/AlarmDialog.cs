using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DayBell.Core.Meetings;

namespace DayBell.Windows.Runtime;

public sealed class AlarmDialog : Window
{
    private readonly DispatcherTimer _soundTimer;

    public AlarmDialog(Meeting meeting)
    {
        Title = "DayBell — время!";
        Width = 430;
        Height = 300;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Background = System.Windows.Media.Brushes.White;

        var content = new StackPanel { Margin = new Thickness(30), VerticalAlignment = System.Windows.VerticalAlignment.Center };
        content.Children.Add(new TextBlock
        {
            Text = meeting.Title,
            FontSize = 27,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        });
        content.Children.Add(new TextBlock
        {
            Text = meeting.Description,
            FontSize = 13,
            Margin = new Thickness(0, 10, 0, 22),
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        });

        var actions = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };
        var snooze = new System.Windows.Controls.Button
        {
            Content = "Отложить на 5 минут",
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true
        };
        snooze.Click += (_, _) => { Result = AlarmDialogResult.Snooze; Close(); };
        var dismiss = new System.Windows.Controls.Button
        {
            Content = "Отключить",
            Padding = new Thickness(14, 10, 14, 10),
            IsCancel = true
        };
        dismiss.Click += (_, _) => { Result = AlarmDialogResult.Dismiss; Close(); };
        actions.Children.Add(snooze);
        actions.Children.Add(dismiss);
        content.Children.Add(actions);
        Content = content;

        _soundTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _soundTimer.Tick += (_, _) => SystemSounds.Exclamation.Play();
        Loaded += (_, _) => { SystemSounds.Exclamation.Play(); _soundTimer.Start(); };
        Closed += (_, _) => _soundTimer.Stop();
    }

    public AlarmDialogResult Result { get; private set; } = AlarmDialogResult.None;
}

public enum AlarmDialogResult { None, Snooze, Dismiss }