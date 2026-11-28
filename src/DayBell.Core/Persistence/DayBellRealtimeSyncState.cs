namespace DayBell.Core.Persistence;

/// <summary>Local high-water mark for one PersonalHub user and credential session identity.</summary>
public sealed record DayBellRealtimeSyncState(
    string UserId,
    string CredentialFingerprint,
    long LastSequence);
