using DayBell.Core.Recurrence;
using DayBell.Windows;
using DayBell.Windows.Persistence;

namespace DayBell.Core.Tests;

public sealed class RecurrenceViewModelTests
{
    [Fact]
    public async Task Weekly_occurrences_are_materialized_and_user_changes_persist_as_exceptions()
    {
        var path = Path.Combine(Path.GetTempPath(), $"daybell-{Guid.NewGuid():N}.db");
        try
        {
            await using var store = new SqliteDayBellStore(path);
            var viewModel = new MainWindowViewModel(store);
            await viewModel.LoadAsync();

            var today = DateOnly.FromDateTime(DateTime.Today);
            var meetingTypeId = Guid.NewGuid();
            var series = new WeeklyRecurrence
            {
                Id = Guid.NewGuid(),
                Title = "Daily check",
                DaysOfWeekMask = 127,
                LocalTimeMinutes = 8 * 60,
                TimeZoneId = "UTC",
                StartDate = today,
                MeetingTypeId = meetingTypeId
            };
            await viewModel.SaveRecurrenceAsync(series);

            var generated = viewModel.Alarms.First(x => x.Meeting.RecurrenceSeriesId == series.Id && x.Meeting.OccurrenceDate == today);
            Assert.False(generated.Meeting.IsRecurrenceException);
            Assert.Equal(meetingTypeId, generated.Meeting.MeetingTypeId);
            await viewModel.SetEnabledAsync(generated.Id, false);

            var persisted = await store.GetMeetingAsync(generated.Id);
            Assert.NotNull(persisted);
            Assert.True(persisted.Cancelled);
            Assert.True(persisted.IsRecurrenceException);

            await viewModel.LoadAsync();
            var restored = viewModel.Alarms.Single(x => x.Id == generated.Id);
            Assert.True(restored.Cancelled);
            Assert.True(restored.Meeting.IsRecurrenceException);

            await viewModel.DeleteRecurrenceAsync(series.Id);
            Assert.DoesNotContain(viewModel.Alarms, x => x.Meeting.RecurrenceSeriesId == series.Id);
            Assert.Null(await store.GetRecurrenceAsync(series.Id));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
