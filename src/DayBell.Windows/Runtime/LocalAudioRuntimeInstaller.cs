using System.IO.Compression;
using System.Security.Cryptography;

namespace DayBell.Windows.Runtime;

/// <summary>
/// Installs the pinned, Windows x64 embeddable Python runtime into DayBell's
/// private LocalAppData directory. It never uses or modifies a system Python.
/// </summary>
public sealed class LocalAudioRuntimeInstaller
{
    public const string PythonVersion = "3.11.9";
    private const string ArchiveUrl =
        "https://www.python.org/ftp/python/3.11.9/python-3.11.9-embeddable-amd64.zip";
    private const string ArchiveSha256 =
        "33b448f95fecb7c6f802157dbd5e6b40a2ad9bfc8b95ca634a06ba4073ad1ac0";
    private const long MaximumArchiveBytes = 32 * 1024 * 1024;

    private readonly string _runtimeDirectory;
    private readonly HttpClient _httpClient;

    public LocalAudioRuntimeInstaller(string? runtimeDirectory = null, HttpClient? httpClient = null)
    {
        _runtimeDirectory = runtimeDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell", "runtime");
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
    }

    public string PythonExecutablePath => Path.Combine(_runtimeDirectory, "python.exe");

    public async Task<LocalAudioRuntimeInstallResult> InstallAsync(
        IProgress<long>? downloadProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitOperatingSystem)
            throw new PlatformNotSupportedException("Локальный runtime поддерживается только на Windows x64.");

        if (File.Exists(PythonExecutablePath))
        {
            var existing = await ReadPythonVersionAsync(PythonExecutablePath, cancellationToken);
            if (existing.StartsWith(PythonVersion, StringComparison.Ordinal))
                return new(PythonExecutablePath, existing, AlreadyInstalled: true);
        }

        var parent = Path.GetDirectoryName(_runtimeDirectory)!;
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, "runtime.installing-" + Guid.NewGuid().ToString("N"));
        var archivePath = Path.Combine(parent, "python-runtime-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            await using (var responseStream = await _httpClient.GetStreamAsync(ArchiveUrl, cancellationToken))
            await using (var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[64 * 1024];
                long total = 0;
                while (true)
                {
                    var read = await responseStream.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    total += read;
                    if (total > MaximumArchiveBytes)
                        throw new InvalidDataException("Архив Python превышает допустимый размер.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    downloadProgress?.Report(total);
                }

                var actualHash = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(actualHash), Convert.FromHexString(ArchiveSha256)))
                    throw new InvalidDataException("SHA-256 архива Python не совпадает с закреплённым значением.");
            }

            Directory.CreateDirectory(staging);
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                if (archive.Entries.Count > 500)
                    throw new InvalidDataException("В архиве Python слишком много файлов.");
                foreach (var entry in archive.Entries)
                {
                    var destination = Path.GetFullPath(Path.Combine(staging, entry.FullName));
                    var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
                    if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Архив Python содержит небезопасный путь.");

                    if (string.IsNullOrEmpty(entry.Name))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    await using var source = entry.Open();
                    await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await source.CopyToAsync(target, cancellationToken);
                }
            }

            var stagedPython = Path.Combine(staging, "python.exe");
            if (!File.Exists(stagedPython))
                throw new InvalidDataException("В архиве Python отсутствует python.exe.");

            var version = await ReadPythonVersionAsync(stagedPython, cancellationToken);
            if (!version.StartsWith(PythonVersion, StringComparison.Ordinal))
                throw new InvalidDataException($"Установлен неожиданный Python: {version}");

            var marker = Path.Combine(staging, "daybell-runtime.json");
            await File.WriteAllTextAsync(marker,
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    python_version = PythonVersion,
                    archive_url = ArchiveUrl,
                    archive_sha256 = ArchiveSha256,
                    installed_at_utc = DateTimeOffset.UtcNow
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                cancellationToken);

            var backup = _runtimeDirectory + ".previous";
            if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
            if (Directory.Exists(_runtimeDirectory)) Directory.Move(_runtimeDirectory, backup);
            try
            {
                Directory.Move(staging, _runtimeDirectory);
                if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
            }
            catch
            {
                if (!Directory.Exists(_runtimeDirectory) && Directory.Exists(backup))
                    Directory.Move(backup, _runtimeDirectory);
                throw;
            }

            return new(PythonExecutablePath, version, AlreadyInstalled: false);
        }
        finally
        {
            if (File.Exists(archivePath)) File.Delete(archivePath);
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
    }

    private static async Task<string> ReadPythonVersionAsync(string executable, CancellationToken cancellationToken)
    {
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = executable,
                ArgumentList = { "--version" },
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        if (!process.Start()) throw new InvalidOperationException("Не удалось запустить Python.");
        var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Проверка Python завершилась с ошибкой: {stderr}");
        return (stdout + stderr).Trim();
    }
}

public sealed record LocalAudioRuntimeInstallResult(
    string PythonExecutable,
    string PythonVersion,
    bool AlreadyInstalled);
