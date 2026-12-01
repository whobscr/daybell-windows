using System.IO;
using System.Text.RegularExpressions;

namespace DayBell.Windows.Diagnostics;

public static class DiagnosticLog
{
    private static readonly object Gate = new();
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell");
    private static readonly string FilePath = Path.Combine(DirectoryPath, "diagnostics.log");
    private const long MaxBytes = 2 * 1024 * 1024;

    public static string FileName => FilePath;

    public static void Write(string category, string message, Exception? exception = null)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(DirectoryPath);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > MaxBytes)
                {
                    File.Copy(FilePath, FilePath + ".1", true);
                    File.WriteAllText(FilePath, "");
                }
                var safe = Redact(message + (exception is null ? "" : Environment.NewLine + exception));
                File.AppendAllText(FilePath,
                    $"[{DateTimeOffset.Now:O}] [{category}] {safe}{Environment.NewLine}",
                    System.Text.Encoding.UTF8);
            }
        }
        catch { /* Diagnostics must never break application behavior. */ }
    }

    public static string ReadAll()
    {
        lock (Gate)
        {
            var previous = File.Exists(FilePath + ".1") ? File.ReadAllText(FilePath + ".1") : "";
            var current = File.Exists(FilePath) ? File.ReadAllText(FilePath) : "";
            return previous + current;
        }
    }

    private static string Redact(string value)
    {
        value = Regex.Replace(value, "(?i)(Bearer\\\\s+)[^\\\\s]+", "$1[REDACTED]");
        value = Regex.Replace(value, "(?i)(access_token|device_token|refresh_token|token)(\\\\s*[=:]\\\\s*)[^\\\\s,}]+", "$1$2[REDACTED]");
        return value;
    }
}
