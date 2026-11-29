using Microsoft.Win32;

namespace DayBell.Windows.Runtime;

public static class WindowsStartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string PreferenceKeyPath = @"Software\DayBell";
    private const string ValueName = "DayBell";
    private const string PreferenceValueName = "StartupEnabled";

    public static bool HasSetting()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PreferenceKeyPath, writable: false);
        return key?.GetValue(PreferenceValueName) is int;
    }

    public static bool IsPreferredEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PreferenceKeyPath, writable: false);
        return key?.GetValue(PreferenceValueName) is int value && value != 0;
    }

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(ValueName) is string value &&
               string.Equals(value.Trim('"'), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
    }

    public static void SetEnabled(bool enabled)
    {
        using (var preferences = Registry.CurrentUser.CreateSubKey(PreferenceKeyPath, writable: true))
            preferences.SetValue(PreferenceValueName, enabled ? 1 : 0, RegistryValueKind.DWord);

        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (enabled)
        {
            var executable = Environment.ProcessPath
                ?? throw new InvalidOperationException("Не удалось определить путь к DayBell.exe.");
            key.SetValue(ValueName, $"\"{executable}\"");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
