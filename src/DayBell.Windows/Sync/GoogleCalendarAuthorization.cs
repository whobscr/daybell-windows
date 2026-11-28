using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Util.Store;

namespace DayBell.Windows.Sync;

/// <summary>Desktop OAuth authorization with per-user DPAPI-protected token persistence.</summary>
public static class GoogleCalendarAuthorization
{
    public static readonly string[] Scopes = ["https://www.googleapis.com/auth/calendar"];

    public static Task<UserCredential> AuthorizeAsync(
        string clientSecretsPath,
        string tokenDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(clientSecretsPath))
            throw new FileNotFoundException("Не найден JSON-файл OAuth client credentials.", clientSecretsPath);

        using var stream = new FileStream(clientSecretsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var secrets = GoogleClientSecrets.FromStream(stream);
        var dataStore = new DpapiTokenDataStore(tokenDirectory);
        return GoogleWebAuthorizationBroker.AuthorizeAsync(
            secrets.Secrets, Scopes, Environment.UserName, cancellationToken, dataStore);
    }
}

/// <summary>Google OAuth IDataStore that encrypts every token file for the current Windows user.</summary>
public sealed class DpapiTokenDataStore(string directory) : IDataStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task StoreAsync<T>(string key, T value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions));
        var protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(GetPath(key), protectedBytes).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<T> GetAsync<T>(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var path = GetPath(key);
            if (!File.Exists(path)) return default!;
            var protectedBytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            var bytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<T>(bytes, JsonOptions)!;
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteAsync<T>(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        await _gate.WaitAsync().ConfigureAwait(false);
        try { File.Delete(GetPath(key)); }
        finally { _gate.Release(); }
    }

    public async Task ClearAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        finally { _gate.Release(); }
    }

    private string GetPath(string key)
    {
        var safeName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(directory, safeName + ".token");
    }
}
