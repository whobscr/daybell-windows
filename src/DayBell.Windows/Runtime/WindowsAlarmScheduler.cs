using System.Diagnostics;
using System.Globalization;
using DayBell.Core.Meetings;

namespace DayBell.Windows.Runtime;

/// <summary>Schedules only the next alarm in Windows Task Scheduler. SQLite remains authoritative locally.</summary>
public sealed class WindowsAlarmScheduler
{
    private const string TaskName = @"\DayBell\NextAlarm";

    public async Task ScheduleNextAsync(Meeting? meeting, CancellationToken cancellationToken = default)
    {
        await RunSchtasksAsync(["/Delete", "/TN", TaskName, "/F"], allowFailure: true, cancellationToken);
        if (meeting is null) return;

        var triggerAt = meeting.SnoozeUntil ?? meeting.TriggerAt;
        if (triggerAt <= DateTimeOffset.Now) return;

        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
            throw new InvalidOperationException("Cannot determine the DayBell executable path.");

        var taskCommand = $"\\"{executable}\\" --fire {meeting.Id:D}";
        await RunSchtasksAsync([
            "/Create", "/SC", "ONCE",
            "/SD", triggerAt.LocalDateTime.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture),
            "/ST", triggerAt.LocalDateTime.ToString("HH:mm", CultureInfo.InvariantCulture),
            "/TN", TaskName, "/TR", taskCommand, "/F", "/IT"
        ], allowFailure: false, cancellationToken);
    }

    private static async Task RunSchtasksAsync(
        IEnumerable<string> arguments,
        bool allowFailure,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await stdout;
        var error = await stderr;
        if (!allowFailure && process.ExitCode != 0)
            throw new InvalidOperationException($"Windows Task Scheduler failed ({process.ExitCode}): {error} {output}".Trim());
    }
}
