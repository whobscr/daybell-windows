using DayBell.Core.Meetings;
using DayBell.Core.Recurrence;

namespace DayBell.Core.Persistence;

public interface IDayBellStore : IAsyncDisposable
{
    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task<SnapshotApplyResult> ApplyServerSnapshotAsync(DayBellServerSnapshot snapshot, CancellationToken cancellationToken = default);
    Task<SnapshotApplyResult> ApplyRealtimeSnapshotAsync(DayBellServerSnapshot snapshot, string userId, string credentialFingerprint, long sequence, CancellationToken cancellationToken = default);
    Task<SnapshotApplyResult> ApplyRealtimeEventAsync(DayBellServerSnapshot delta, string userId, string credentialFingerprint, long sequence, CancellationToken cancellationToken = default);
    Task<DayBellRealtimeSyncState?> GetRealtimeSyncStateAsync(string userId, CancellationToken cancellationToken = default);
    Task<DayBellRealtimeSyncState?> GetLatestRealtimeSyncStateAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CalendarProjectionRecord>> GetCalendarProjectionRecordsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CalendarProjectionState>> GetCalendarProjectionStatesAsync(string calendarId, CancellationToken cancellationToken = default);
    Task SaveCalendarProjectionStateAsync(CalendarProjectionState state, CancellationToken cancellationToken = default);
    Task DeleteCalendarProjectionStateAsync(Guid meetingId, string calendarId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OutageCalendarExchangeState>> GetOutageCalendarExchangeStatesAsync(string calendarId, CancellationToken cancellationToken = default);
    Task SaveOutageCalendarExchangeStateAsync(OutageCalendarExchangeState state, CancellationToken cancellationToken = default);
    Task DeleteOutageCalendarExchangeStateAsync(Guid meetingId, string calendarId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Meeting>> GetMeetingsAsync(CancellationToken cancellationToken = default);
    Task<Meeting?> GetMeetingAsync(Guid id, CancellationToken cancellationToken = default);
    Task SaveMeetingAsync(Meeting meeting, CancellationToken cancellationToken = default);
    Task DeleteMeetingAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<WeeklyRecurrence>> GetRecurrencesAsync(CancellationToken cancellationToken = default);
    Task<WeeklyRecurrence?> GetRecurrenceAsync(Guid id, CancellationToken cancellationToken = default);
    Task SaveRecurrenceAsync(WeeklyRecurrence recurrence, CancellationToken cancellationToken = default);
    Task DeleteRecurrenceAsync(Guid id, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OutboxMutation>> GetPendingMutationsAsync(int limit = 100, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OutboxMutation>> GetConflictedMutationsAsync(CancellationToken cancellationToken = default);
    Task ResolveConflictKeepLocalAsync(Guid mutationId, DayBellServerSnapshot latestServerState, CancellationToken cancellationToken = default);
    Task ResolveConflictKeepServerAsync(Guid mutationId, DayBellServerSnapshot latestServerState, CancellationToken cancellationToken = default);
    Task MarkMutationAttemptedAsync(Guid mutationId, int? expectedRevision, CancellationToken cancellationToken = default);
    Task MarkMutationCommittedAsync(Guid mutationId, CancellationToken cancellationToken = default);
    Task<int?> GetServerRevisionAsync(string aggregateType, Guid aggregateId, CancellationToken cancellationToken = default);
    Task CompleteMutationAsync(Guid mutationId, int serverRevision, bool deleted = false, CancellationToken cancellationToken = default);
    Task MarkMutationConflictAsync(Guid mutationId, string detail, CancellationToken cancellationToken = default);
    Task<bool> HasConflictedMutationAsync(string aggregateType, Guid aggregateId, CancellationToken cancellationToken = default);
    Task<bool> HasPendingMutationAsync(string aggregateType, Guid aggregateId, CancellationToken cancellationToken = default);
    Task RecordMutationFailureAsync(Guid mutationId, string error, CancellationToken cancellationToken = default);
    Task MarkMutationFailedAsync(Guid mutationId, string error, CancellationToken cancellationToken = default);
}
