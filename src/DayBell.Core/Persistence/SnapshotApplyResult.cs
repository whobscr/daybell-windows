namespace DayBell.Core.Persistence;

public sealed record SnapshotApplyResult(
    int MeetingsApplied,
    int MeetingsSkippedWithPendingMutations,
    int SeriesApplied,
    int SeriesSkippedWithPendingMutations);
