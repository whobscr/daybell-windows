using System.IO;
using System.Text.Json;

namespace DayBell.Windows.Sync;

/// <summary>
/// Stores non-secret Google Calendar preferences. OAuth tokens remain in the
/// separate DPAPI-protected IDataStore.
/// </summary>
public sealed record GoogleCalendarConnectionSettings(
    string ClientSecretsPath,
    string CalendarId,
    string CalendarName,
    bool ProjectionEnabled = false);

public sealed class GoogleCalendarConnectionSettingsStore(string filePath)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<GoogleCalendarConnectionSettings?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath)) return null;
        await using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        return await JsonSerializer.DeserializeAsync<GoogleCalendarConnectionSettings>(
            stream, JsonOptions, cancellationToken);
    }

    public async Task SaveAsync(
        GoogleCalendarConnectionSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.ClientSecretsPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.CalendarId);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.CalendarName);

        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var temporaryPath = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(
                temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(temporaryPath, filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    public Task DeleteAsync()
    {
        if (File.Exists(filePath)) File.Delete(filePath);
        return Task.CompletedTask;
    }
}
