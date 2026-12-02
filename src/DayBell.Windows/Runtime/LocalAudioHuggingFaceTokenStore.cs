using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DayBell.Windows.Runtime;

/// <summary>Stores the optional Hugging Face access token encrypted for the current Windows user.</summary>
public sealed class LocalAudioHuggingFaceTokenStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DayBell.LocalAudio.HuggingFaceToken.v1");
    private readonly string _path;

    public LocalAudioHuggingFaceTokenStore(string? path = null)
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DayBell");
        _path = path ?? Path.Combine(root, "huggingface-token.dpapi");
    }

    public async Task SaveAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Hugging Face token is required.", nameof(token));
        var plain = Encoding.UTF8.GetBytes(token.Trim());
        try
        {
            var protectedBytes = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var temporary = _path + ".tmp";
            await File.WriteAllBytesAsync(temporary, protectedBytes, cancellationToken);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public async Task<string?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_path)) return null;
        var protectedBytes = await File.ReadAllBytesAsync(_path, cancellationToken);
        var plain = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Delete()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }
}
