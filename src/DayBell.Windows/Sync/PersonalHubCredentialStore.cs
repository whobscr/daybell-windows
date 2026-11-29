using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DayBell.Windows.Sync;

public sealed class PersonalHubCredentialStore(string filePath)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DayBell.PersonalHub.Credentials.v1");
    private static readonly SemaphoreSlim RefreshGate = new(1, 1);

    public async Task SaveAsync(PersonalHubCredentials credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var normalized = PersonalHubEndpoint.Normalize(credentials.BaseUrl);
        if (string.IsNullOrWhiteSpace(credentials.AccessToken))
            throw new ArgumentException("Access token is required.", nameof(credentials));

        var plain = JsonSerializer.SerializeToUtf8Bytes(credentials with { BaseUrl = normalized });
        try
        {
            var protectedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            var directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temporaryPath = filePath + ".tmp";
            await File.WriteAllBytesAsync(temporaryPath, protectedBytes, cancellationToken);
            File.Move(temporaryPath, filePath, overwrite: true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public async Task<PersonalHubCredentials?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath)) return null;
        var protectedBytes = await File.ReadAllBytesAsync(filePath, cancellationToken);
        var plain = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<PersonalHubCredentials>(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    // Refresh tokens are single-use. Serialize rotations process-wide so concurrent
    // windows/background loops cannot reuse the same refresh token and revoke the session.
    public async Task<PersonalHubCredentials?> LoadFreshAsync(
        CancellationToken cancellationToken = default, HttpMessageHandler? refreshHandler = null)
    {
        await RefreshGate.WaitAsync(cancellationToken);
        try
        {
            var credentials = await LoadAsync(cancellationToken);
            if (credentials?.RefreshToken is null)
                return credentials;

            // A manually supplied refresh token has no known access-token expiry.
            // Exchange it on first use; thereafter the rotated expiry is persisted.
            if (credentials.AccessTokenExpiresAtUtc is not null &&
                credentials.AccessTokenExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(2))
                return credentials;

            var refreshed = await PersonalHubIdentityClient.RefreshAsync(credentials, refreshHandler, cancellationToken);
            await SaveAsync(refreshed, cancellationToken);
            return refreshed;
        }
        finally { RefreshGate.Release(); }
    }

    public void Delete()
    {
        if (File.Exists(filePath)) File.Delete(filePath);
    }
}
