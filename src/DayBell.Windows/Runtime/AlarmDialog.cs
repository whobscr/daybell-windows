using System.Media;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DayBell.Core.Meetings;

namespace DayBell.Windows.Runtime;

public sealed class AlarmDialog : Window
{
    private readonly DispatcherTimer _soundTimer;
    private readonly SoundPlayer? _alarmPlayer;
    private readonly AlarmAudioSession _audioSession = new();

    public AlarmDialog(Meeting meeting)
    {
        Title = "DayBell — время!";
        Width = 360;
        Height = 240;
        MinWidth = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Background = System.Windows.Media.Brushes.White;

        var content = new StackPanel { Margin = new Thickness(22), VerticalAlignment = System.Windows.VerticalAlignment.Center };
        content.Children.Add(new TextBlock
        {
            Text = meeting.Title,
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 76,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        });
        if (!string.IsNullOrWhiteSpace(meeting.Description))
        {
            content.Children.Add(new TextBlock
            {
                Text = meeting.Description,
                FontSize = 12,
                Margin = new Thickness(0, 8, 0, 18),
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 56,
                TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center
            });
        }
        else
        {
            content.Children.Add(new TextBlock { Text = "Пора выполнить запланированное дело.", FontSize = 12,
                Margin = new Thickness(0, 8, 0, 18), Foreground = System.Windows.Media.Brushes.Gray,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center });
        }

        var actions = new WrapPanel { HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        var snooze = new System.Windows.Controls.Button
        {
            Content = "Отложить на 5 минут",
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true
        };
        snooze.Click += (_, _) => { Result = AlarmDialogResult.Snooze; Close(); };
        var dismiss = new System.Windows.Controls.Button
        {
            Content = "Отключить",
            Padding = new Thickness(12, 8, 12, 8),
            IsCancel = true
        };
        dismiss.Click += (_, _) => { Result = AlarmDialogResult.Dismiss; Close(); };
        actions.Children.Add(snooze);
        actions.Children.Add(dismiss);
        content.Children.Add(actions);
        Content = content;

        try
        {
            var alarmPath = WindowsAlarmSoundSettings.GetSelectedSoundPath();
            if (File.Exists(alarmPath))
            {
                _alarmPlayer = new SoundPlayer(alarmPath);
                _alarmPlayer.Load();
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _alarmPlayer?.Dispose();
            _alarmPlayer = null;
        }

        _soundTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _soundTimer.Tick += (_, _) => SystemSounds.Exclamation.Play();
        Loaded += (_, _) =>
        {
            _audioSession.Start();
            if (_alarmPlayer is not null)
            {
                _alarmPlayer.PlayLooping();
            }
            else
            {
                SystemSounds.Exclamation.Play();
                _soundTimer.Start();
            }
        };
        Closed += (_, _) =>
        {
            _soundTimer.Stop();
            _alarmPlayer?.Stop();
            _alarmPlayer?.Dispose();
            _audioSession.Dispose();
        };
    }

    public AlarmDialogResult Result { get; private set; } = AlarmDialogResult.None;
}

public enum AlarmDialogResult { None, Snooze, Dismiss }
