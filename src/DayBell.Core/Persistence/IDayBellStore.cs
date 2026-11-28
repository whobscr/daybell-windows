using DayBell.Core.Meetings;
using DayBell.Core.Recurrence;

namespace DayBell.Core.Persistence;

public interface IDayBellStore : IAsyncDisposable
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Meeting>> GetMeetingsAsync(CancellationToken cancellationToken = default);
    Task<Meeting?> GetMeetingAsync(Guid id, CancellationToken cancellationToken = default);
    Task SaveMeetingAsync(Meeting meeting, CancellationToken cancellationToken = default);
    Task DeleteMeetingAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WeeklyRecurrence>> GetRecurrencesAsync(CancellationToken cancellationToken = default);
    Task<WeeklyRecurrence?> GetRecurrenceAsync(Guid id, CancellationToken cancellationToken = default);
    Task SaveRecurrenceAsync(WeeklyRecurrence recurrence, CancellationToken cancellationToken = default);
    Task DeleteRecurrenceAsync(Guid id, CancellationToken cancellationToken = default);
}
