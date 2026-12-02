using System.IO;
using System.Net.Http;
using System.Diagnostics;
using System.Security.Cryptography;

namespace DayBell.Windows.Runtime;

/// <summary>
/// Installs a private, pip-capable CPython runtime for DayBell's ML environment.
/// The official Python installer is signature-checked before execution.
/// </summary>
public sealed class LocalAudioRuntimeInstaller
{
    public const string PythonVersion = "3.11.9";
    private const string InstallerUrl =
        "https://www.python.org/ftp/python/3.11.9/python-3.11.9-amd64.exe";
    private const long MaximumInstallerBytes = 40 * 1024 * 1024;

    private readonly string _runtimeDirectory;
    private readonly HttpClient _httpClient;

    public LocalAudioRuntimeInstaller(string? runtimeDirectory = null, HttpClient? httpClient = null)
    {
        var root = runtimeDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell", "runtime");
        _runtimeDirectory = Path.Combine(root, "python311");
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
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
            if (existing.StartsWith(PythonVersion, StringComparison.Ordinal) &&
                await HasPipAsync(PythonExecutablePath, cancellationToken))
                return new(PythonExecutablePath, existing, AlreadyInstalled: true);
        }

        var parent = Path.GetDirectoryName(_runtimeDirectory)!;
        Directory.CreateDirectory(parent);
        var installerPath = Path.Combine(parent, "python-installer-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            await using (var response = await _httpClient.GetStreamAsync(InstallerUrl, cancellationToken))
            await using (var output = new FileStream(installerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[64 * 1024];
                long total = 0;
                while (true)
                {
                    var read = await response.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    total += read;
                    if (total > MaximumInstallerBytes)
                        throw new InvalidDataException("Установщик Python превышает допустимый размер.");
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    downloadProgress?.Report(total);
                }
            }

            await VerifyAuthenticodeAsync(installerPath, cancellationToken);
            Directory.CreateDirectory(_runtimeDirectory);
            var arguments = new[]
            {
                "/quiet",
                "InstallAllUsers=0",
                $"TargetDir=\"{_runtimeDirectory}\"",
                "Include_pip=1",
                "Include_launcher=0",
                "Include_test=0",
                "Include_doc=0",
                "Include_tcltk=0",
                "PrependPath=0",
                "AppendPath=0",
                "Shortcuts=0"
            };
            using (var process = Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = string.Join(" ", arguments),
                UseShellExecute = false,
                CreateNoWindow = true
            }) ?? throw new InvalidOperationException("Не удалось запустить установщик Python."))
            {
                await process.WaitForExitAsync(cancellationToken);
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"Установщик Python завершился с кодом {process.ExitCode}.");
            }

            if (!File.Exists(PythonExecutablePath))
                throw new InvalidDataException("Установщик не создал python.exe в каталоге DayBell.");
            var version = await ReadPythonVersionAsync(PythonExecutablePath, cancellationToken);
            if (!version.StartsWith(PythonVersion, StringComparison.Ordinal))
                throw new InvalidDataException($"Установлен неожиданный Python: {version}");
            if (!await HasPipAsync(PythonExecutablePath, cancellationToken))
                throw new InvalidDataException("Python установлен, но pip недоступен.");

            await File.WriteAllTextAsync(Path.Combine(_runtimeDirectory, "daybell-runtime.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    python_version = PythonVersion,
                    installer_url = InstallerUrl,
                    signature_verified = true,
                    pip_available = true,
                    installed_at_utc = DateTimeOffset.UtcNow
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                cancellationToken);

            return new(PythonExecutablePath, version, AlreadyInstalled: false);
        }
        finally
        {
            if (File.Exists(installerPath)) File.Delete(installerPath);
        }
    }

    private static async Task VerifyAuthenticodeAsync(string path, CancellationToken cancellationToken)
    {
        var escaped = path.Replace("'", "''", StringComparison.Ordinal);
        var script = $"$s=Get-AuthenticodeSignature -LiteralPath '{escaped}'; " +
                     "if ($s.Status -ne 'Valid' -or $s.SignerCertificate.Subject -notmatch 'Python Software Foundation') { exit 17 }";
        var encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Не удалось проверить цифровую подпись Python.");
        await process.WaitForExitAsync(cancellationToken);
        if (process.ExitCode != 0)
            throw new CryptographicException("Цифровая подпись установщика Python недействительна или принадлежит другому издателю.");
    }

    private static async Task<bool> HasPipAsync(string executable, CancellationToken cancellationToken)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            Arguments = "-m pip --version",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        });
        if (process is null) return false;
        await process.WaitForExitAsync(cancellationToken);
        return process.ExitCode == 0;
    }

    private static async Task<string> ReadPythonVersionAsync(string executable, CancellationToken cancellationToken)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            Arguments = "--version",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Не удалось запустить Python.");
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
