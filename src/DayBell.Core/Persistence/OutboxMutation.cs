namespace DayBell.Core.Persistence;

/// <summary>An immutable, durable snapshot of one local operation awaiting server confirmation.</summary>
public sealed record OutboxMutation(
    long Sequence,
    Guid MutationId,
    string AggregateType,
    Guid AggregateId,
    string Operation,
    string PayloadJson,
    int? ExpectedRevision,
    string Status,
    DateTimeOffset CreatedAt,
    int AttemptCount,
    string? LastError);
