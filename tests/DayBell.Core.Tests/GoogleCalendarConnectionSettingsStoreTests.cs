using DayBell.Windows.Sync;

namespace DayBell.Core.Tests;

public sealed class GoogleCalendarConnectionSettingsStoreTests
{
    [Fact]
    public async Task SaveAndLoad_RoundTripsNonSecretPreferences()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DayBellTests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "google-calendar.json");
        var store = new GoogleCalendarConnectionSettingsStore(path);
        var expected = new GoogleCalendarConnectionSettings(
            @"C:\OAuth\desktop-client.json", "primary@example.test", "Primary calendar", true);

        try
        {
            await store.SaveAsync(expected);

            Assert.Equal(expected, await store.LoadAsync());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Load_OldSettingsDefaultProjectionToDisabled()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DayBellTests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "google-calendar.json");
        var store = new GoogleCalendarConnectionSettingsStore(path);

        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(path,
                """{"clientSecretsPath":"client.json","calendarId":"calendar-id","calendarName":"Calendar"}""");

            var settings = await store.LoadAsync();

            Assert.NotNull(settings);
            Assert.False(settings.ProjectionEnabled);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Delete_RemovesSavedPreferencesWithoutTouchingOtherFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DayBellTests", Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "google-calendar.json");
        var unrelatedPath = Path.Combine(directory, "keep.txt");
        var store = new GoogleCalendarConnectionSettingsStore(path);

        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(unrelatedPath, "keep");
            await store.SaveAsync(new GoogleCalendarConnectionSettings(
                "client.json", "calendar-id", "Calendar"));

            await store.DeleteAsync();

            Assert.Null(await store.LoadAsync());
            Assert.Equal("keep", await File.ReadAllTextAsync(unrelatedPath));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
