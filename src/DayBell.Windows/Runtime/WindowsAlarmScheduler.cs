using System.IO;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using DayBell.Core.Meetings;

namespace DayBell.Windows.Runtime;

/// <summary>Schedules only the next alarm in Windows Task Scheduler. SQLite remains authoritative locally.</summary>
public sealed class WindowsAlarmScheduler
{
    private const string TaskName = "DayBell-NextAlarm";
    private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public async Task ScheduleNextAsync(Meeting? meeting, CancellationToken cancellationToken = default)
    {
        if (meeting is null)
        {
            await DeleteTaskAsync(cancellationToken);
            return;
        }

        var triggerAt = meeting.SnoozeUntil ?? meeting.TriggerAt;
        if (triggerAt <= DateTimeOffset.Now)
        {
            await DeleteTaskAsync(cancellationToken);
            return;
        }

        var executable = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(executable))
            throw new InvalidOperationException("Cannot determine the DayBell executable path.");

        var userSid = WindowsIdentity.GetCurrent().User?.Value;
        if (string.IsNullOrWhiteSpace(userSid))
            throw new InvalidOperationException("Cannot determine the current Windows user SID.");

        var xml = BuildTaskXml(executable, userSid, meeting.Id, triggerAt);
        var temporaryFile = Path.Combine(Path.GetTempPath(), $"daybell-task-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(temporaryFile, xml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);
            await RunSchtasksAsync(
                ["/Create", "/TN", TaskName, "/XML", temporaryFile, "/F"],
                cancellationToken);
        }
        finally
        {
            try { File.Delete(temporaryFile); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Builds a Task Scheduler definition that can wake the PC and run a missed trigger.</summary>
    public static string BuildTaskXml(
        string executablePath,
        string userSid,
        Guid meetingId,
        DateTimeOffset triggerAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        if (meetingId == Guid.Empty) throw new ArgumentException("Meeting ID cannot be empty.", nameof(meetingId));

        var localTrigger = triggerAt.ToLocalTime().ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var workingDirectory = Path.GetDirectoryName(executablePath);
        var task = new XElement(TaskNamespace + "Task",
            new XAttribute("version", "1.4"),
            new XElement(TaskNamespace + "RegistrationInfo",
                new XElement(TaskNamespace + "Author", "DayBell"),
                new XElement(TaskNamespace + "Description", "Runs the next local DayBell alarm.")),
            new XElement(TaskNamespace + "Triggers",
                new XElement(TaskNamespace + "TimeTrigger",
                    new XElement(TaskNamespace + "StartBoundary", localTrigger),
                    new XElement(TaskNamespace + "Enabled", "true"))),
            new XElement(TaskNamespace + "Principals",
                new XElement(TaskNamespace + "Principal",
                    new XAttribute("id", "Author"),
                    new XElement(TaskNamespace + "UserId", userSid),
                    new XElement(TaskNamespace + "LogonType", "InteractiveToken"),
                    new XElement(TaskNamespace + "RunLevel", "LeastPrivilege"))),
            new XElement(TaskNamespace + "Settings",
                new XElement(TaskNamespace + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(TaskNamespace + "DisallowStartIfOnBatteries", "false"),
                new XElement(TaskNamespace + "StopIfGoingOnBatteries", "false"),
                new XElement(TaskNamespace + "AllowHardTerminate", "true"),
                new XElement(TaskNamespace + "StartWhenAvailable", "true"),
                new XElement(TaskNamespace + "RunOnlyIfNetworkAvailable", "false"),
                new XElement(TaskNamespace + "AllowStartOnDemand", "true"),
                new XElement(TaskNamespace + "Enabled", "true"),
                new XElement(TaskNamespace + "Hidden", "false"),
                new XElement(TaskNamespace + "WakeToRun", "true"),
                new XElement(TaskNamespace + "ExecutionTimeLimit", "PT0S"),
                new XElement(TaskNamespace + "Priority", "7")),
            new XElement(TaskNamespace + "Actions",
                new XAttribute("Context", "Author"),
                new XElement(TaskNamespace + "Exec",
                    new XElement(TaskNamespace + "Command", executablePath),
                    new XElement(TaskNamespace + "Arguments", $"--fire {meetingId:D}"),
                    workingDirectory is null ? null : new XElement(TaskNamespace + "WorkingDirectory", workingDirectory))));

        return task.ToString(SaveOptions.DisableFormatting);
    }

    private static async Task DeleteTaskAsync(CancellationToken cancellationToken)
    {
        // A missing task is an expected state on first launch or after a clean uninstall.
        await RunSchtasksAsync(["/Delete", "/TN", TaskName, "/F"], cancellationToken, allowFailure: true);
    }

    private static async Task RunSchtasksAsync(
        IEnumerable<string> arguments,
        CancellationToken cancellationToken,
        bool allowFailure = false)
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
