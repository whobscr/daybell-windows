using System.Windows;
using System.Windows.Controls;
using DayBell.Windows.Runtime;

namespace DayBell.Windows;

public partial class PersonalHubSettingsWindow
{
    private void AutoUnmute_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox checkBox)
            checkBox.IsChecked = WindowsAlarmSoundSettings.IsAutoUnmuteEnabled();
    }

    private void AutoUnmute_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            WindowsAlarmSoundSettings.SetAutoUnmuteEnabled(AutoUnmuteCheckBox.IsChecked == true);
            AlarmSoundStatusText.Text = AutoUnmuteCheckBox.IsChecked == true
                ? "Автоматическое включение системного звука включено."
                : "Автоматическое включение системного звука выключено.";
        }
        catch (Exception exception)
        {
            AutoUnmuteCheckBox.IsChecked = WindowsAlarmSoundSettings.IsAutoUnmuteEnabled();
            AlarmSoundStatusText.Text = $"Не удалось сохранить настройку: {exception.Message}";
        }
    }
}
