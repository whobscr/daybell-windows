using System.IO;
using Microsoft.Win32;

namespace DayBell.Windows.Runtime;

public sealed record AlarmSoundOption(string FileName, string FullPath);

public static class WindowsAlarmSoundSettings
{
    public const string DefaultSoundFileName = "Alarm01.wav";

    private const string RegistryKeyPath = @"Software\DayBell";
    private const string RegistryValueName = "AlarmSoundFileName";
    private const string AutoUnmuteValueName = "AlarmAutoUnmute";

    public static IReadOnlyList<AlarmSoundOption> GetAvailableSounds()
    {
        var mediaDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media");

        if (!Directory.Exists(mediaDirectory))
            return [];

        return Directory.GetFiles(mediaDirectory, "*.wav")
            .Select(path => new AlarmSoundOption(Path.GetFileName(path), path))
            .OrderBy(sound => sound.FileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string GetSelectedSoundFileName()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, writable: false);
        var configured = key?.GetValue(RegistryValueName) as string;
        return !string.IsNullOrWhiteSpace(configured) &&
               string.Equals(configured, Path.GetFileName(configured), StringComparison.Ordinal) &&
               string.Equals(Path.GetExtension(configured), ".wav", StringComparison.OrdinalIgnoreCase)
            ? configured
            : DefaultSoundFileName;
    }

    public static string GetSelectedSoundPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Media",
            GetSelectedSoundFileName());

    public static bool IsAutoUnmuteEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, writable: false);
        return key?.GetValue(AutoUnmuteValueName) is int value && value != 0;
    }

    public static void SetAutoUnmuteEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath, writable: true);
        key.SetValue(AutoUnmuteValueName, enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    public static void SaveSelectedSoundFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) ||
            !string.Equals(fileName, Path.GetFileName(fileName), StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(fileName), ".wav", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Выберите WAV-файл из системной папки звуков Windows.", nameof(fileName));

        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Media", fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException("Выбранный системный звук не найден.", path);

        using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath, writable: true);
        key.SetValue(RegistryValueName, fileName, RegistryValueKind.String);
    }
}
