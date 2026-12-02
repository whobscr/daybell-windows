using System.IO;
using System.Net.Http;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace DayBell.Windows.Runtime;

/// <summary>
/// Installs a private, pip-capable CPython runtime for DayBell's ML environment.
/// The official Python installer is signature-checked before execution.
/// Installation is staged so an obsolete or partially installed runtime cannot
/// be mistaken for the newly installed one.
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

        if (await IsCurrentRuntimeUsableAsync(cancellationToken))
            return new(PythonExecutablePath, $"Python {PythonVersion}", AlreadyInstalled: true);

        var parent = Path.GetDirectoryName(_runtimeDirectory)!;
        Directory.CreateDirectory(parent);
        var suffix = Guid.NewGuid().ToString("N");
        var stagingDirectory = Path.Combine(parent, $"python311.installing-{suffix}");
        var backupDirectory = Path.Combine(parent, $"python311.backup-{suffix}");
        // Keep the installer, its unattend.xml and its log in an isolated directory.
        // Python's installer reads unattend.xml from the executable's own directory.
        // This avoids relying on command-line parsing for TargetDir (especially paths
        // containing spaces) and also makes concurrent installs independent.
        var installerWorkDirectory = Path.Combine(parent, $"python-installer-{suffix}");
        var installerPath = Path.Combine(installerWorkDirectory, "python-3.11.9-amd64.exe");
        var installerLogPath = Path.Combine(installerWorkDirectory, "installer.log");
        var installSucceeded = false;

        try
        {
            Directory.CreateDirectory(installerWorkDirectory);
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
            Directory.CreateDirectory(stagingDirectory);

            WriteUnattendedConfiguration(installerWorkDirectory, stagingDirectory);
            var startInfo = new ProcessStartInfo
            {
                FileName = installerPath,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("/quiet");
            startInfo.ArgumentList.Add("/log");
            startInfo.ArgumentList.Add(installerLogPath);

            using (var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить установщик Python."))
            {
                await process.WaitForExitAsync(cancellationToken);
                if (process.ExitCode != 0)
                {
                    var log = File.Exists(installerLogPath)
                        ? await File.ReadAllTextAsync(installerLogPath, cancellationToken)
                        : "Лог установщика не создан.";
                    throw new InvalidOperationException(
                        $"Установщик Python завершился с кодом {process.ExitCode}. " +
                        $"Файл лога: {installerLogPath}. Лог: {Tail(log, 6000)}");
                }
            }

            var stagedExecutable = Path.Combine(stagingDirectory, "python.exe");
            if (!File.Exists(stagedExecutable))
            {
                var log = File.Exists(installerLogPath)
                    ? await File.ReadAllTextAsync(installerLogPath, cancellationToken)
                    : "Лог установщика не создан.";
                throw new InvalidDataException(
                    $"Установщик завершился без ошибки, но не создал python.exe в целевом каталоге. " +
                    $"Путь: {stagingDirectory}. Файл лога: {installerLogPath}. Лог: {Tail(log, 6000)}");
            }

            var version = await ReadPythonVersionAsync(stagedExecutable, cancellationToken);
            if (!version.StartsWith($"Python {PythonVersion}", StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Установлен неожиданный Python: {version}. Ожидалась версия {PythonVersion}.");
            if (!await HasPipAsync(stagedExecutable, cancellationToken))
                throw new InvalidDataException("Python установлен, но pip недоступен.");

            await File.WriteAllTextAsync(Path.Combine(stagingDirectory, "daybell-runtime.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    python_version = PythonVersion,
                    installer_url = InstallerUrl,
                    signature_verified = true,
                    pip_available = true,
                    installed_at_utc = DateTimeOffset.UtcNow
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                cancellationToken);

            // Swap only after the staged runtime has passed both version and pip checks.
            // Keep the old folder until the new one is in place so a failed move is recoverable.
            var hadPreviousRuntime = Directory.Exists(_runtimeDirectory);
            if (hadPreviousRuntime)
                Directory.Move(_runtimeDirectory, backupDirectory);

            try
            {
                Directory.Move(stagingDirectory, _runtimeDirectory);
            }
            catch
            {
                if (hadPreviousRuntime && !Directory.Exists(_runtimeDirectory) &&
                    Directory.Exists(backupDirectory))
                    Directory.Move(backupDirectory, _runtimeDirectory);
                throw;
            }

            if (hadPreviousRuntime)
                TryDeleteDirectory(backupDirectory);

            installSucceeded = true;
            return new(PythonExecutablePath, version, AlreadyInstalled: false);
        }
        finally
        {
            if (File.Exists(installerPath))
                File.Delete(installerPath);
            TryDeleteDirectory(stagingDirectory);

            if (installSucceeded)
                TryDeleteDirectory(installerWorkDirectory);
            // On failure retain installer.log and unattend.xml for diagnosis.
        }
    }

    private async Task<bool> IsCurrentRuntimeUsableAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(PythonExecutablePath))
            return false;

        try
        {
            var version = await ReadPythonVersionAsync(PythonExecutablePath, cancellationToken);
            return version.StartsWith($"Python {PythonVersion}", StringComparison.Ordinal) &&
                   await HasPipAsync(PythonExecutablePath, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // A broken or stale executable is treated as an invalid runtime and replaced.
            return false;
        }
    }

    private static void WriteUnattendedConfiguration(string installerDirectory, string targetDirectory)
    {
        static XElement Flag(string name, bool enabled) =>
            new("Option", new XAttribute("Name", name), new XAttribute("Value", enabled ? "1" : "0"));

        var options = new XElement("Options",
            // Element text is intentionally used for paths: Python's installer
            // preserves it as a string and does not split paths containing spaces.
            new XElement("Option", new XAttribute("Name", "TargetDir"), targetDirectory),
            Flag("InstallAllUsers", false),
            Flag("Include_exe", true),
            Flag("Include_lib", true),
            Flag("Include_dev", true),
            Flag("Include_pip", true),
            Flag("Include_launcher", false),
            Flag("Include_test", false),
            Flag("Include_doc", false),
            Flag("Include_tcltk", false),
            Flag("PrependPath", false),
            Flag("AppendPath", false),
            Flag("Shortcuts", false));

        var document = new XDocument(new XDeclaration("1.0", "utf-8", null), options);
        document.Save(Path.Combine(installerDirectory, "unattend.xml"));
    }

    private static string Tail(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[^maxLength..];

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // A leftover backup is harmless; do not report a successful install as failed.
        }
        catch (UnauthorizedAccessException)
        {
            // A leftover backup is harmless; do not report a successful install as failed.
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
