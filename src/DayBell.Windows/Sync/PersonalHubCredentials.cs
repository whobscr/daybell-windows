namespace DayBell.Windows.Sync;

public sealed record PersonalHubCredentials(
    string BaseUrl,
    string AccessToken,
    string? RefreshToken = null,
    DateTimeOffset? AccessTokenExpiresAtUtc = null,
    string? DeviceId = null,
    string? SessionId = null);
