using System.IO;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DayBell.Windows.Runtime;

/// <summary>
/// Installs an isolated, pip-capable CPython runtime for DayBell.
/// The official embeddable distribution is unpacked directly; no machine-wide
/// Python registration, PATH changes, or maintenance-mode installer is involved.
/// </summary>
public sealed class LocalAudioRuntimeInstaller
{
    public const string PythonVersion = "3.11.9";

    private const string RuntimeArchiveUrl =
        "https://www.python.org/ftp/python/3.11.9/python-3.11.9-embeddable-amd64.zip";
    private const string RuntimeArchiveSha256 =
        "33b448f95fecb7c6f802157dbd5e6b40a2ad9bfc8b95ca634a06ba4073ad1ac0";
    private const string PipBootstrapUrl = "https://bootstrap.pypa.io/get-pip.py";
    private const long MaximumArchiveBytes = 30 * 1024 * 1024;
    private const long MaximumBootstrapBytes = 5 * 1024 * 1024;

    private readonly string _runtimeDirectory;
    private readonly HttpClient _httpClient;

    public LocalAudioRuntimeInstaller(string? runtimeDirectory = null, HttpClient? httpClient = null)
    {
        var root = runtimeDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell", "runtime");
        _runtimeDirectory = Path.Combine(root, "python311");
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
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
        var archivePath = Path.Combine(parent, $"python-embed-{suffix}.zip");
        var bootstrapPath = Path.Combine(parent, $"get-pip-{suffix}.py");
        var logPath = Path.Combine(parent, $"python-runtime-install-{suffix}.log");
        var installSucceeded = false;

        try
        {
            Directory.CreateDirectory(stagingDirectory);
            await DownloadFileAsync(RuntimeArchiveUrl, archivePath, MaximumArchiveBytes,
                downloadProgress, cancellationToken);

            var archiveHash = await ComputeSha256Async(archivePath, cancellationToken);
            if (!string.Equals(archiveHash, RuntimeArchiveSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(
                    $"Контрольная сумма архива Python не совпала. SHA-256: {archiveHash}");

            // ExtractToDirectory validates entry paths and rejects entries that escape the target.
            ZipFile.ExtractToDirectory(archivePath, stagingDirectory);

            var stagedExecutable = Path.Combine(stagingDirectory, "python.exe");
            var pythonPathConfig = Path.Combine(stagingDirectory, "python311._pth");
            if (!File.Exists(stagedExecutable) || !File.Exists(pythonPathConfig))
                throw new InvalidDataException("В архиве Python отсутствуют обязательные python.exe или python311._pth.");

            ConfigureEmbeddedPython(pythonPathConfig);
            Directory.CreateDirectory(Path.Combine(stagingDirectory, "Lib", "site-packages"));

            await DownloadFileAsync(PipBootstrapUrl, bootstrapPath, MaximumBootstrapBytes,
                progress: null, cancellationToken);
            await File.AppendAllTextAsync(logPath,
                $"Python archive SHA-256 verified: {archiveHash}{Environment.NewLine}" +
                $"Runtime extracted to: {stagingDirectory}{Environment.NewLine}",
                cancellationToken);

            // get-pip.py installs pip into this embedded interpreter only.
            // It does not consult or modify any registered system Python installation.
            await RunPythonAsync(stagedExecutable, new[] { bootstrapPath, "--disable-pip-version-check" },
                logPath, cancellationToken);

            var version = await ReadPythonVersionAsync(stagedExecutable, cancellationToken);
            if (!version.StartsWith($"Python {PythonVersion}", StringComparison.Ordinal))
                throw new InvalidDataException(
                    $"Установлен неожиданный Python: {version}. Ожидалась версия {PythonVersion}.");

            if (!await HasPipAsync(stagedExecutable, cancellationToken))
                throw new InvalidDataException("Python распакован, но pip недоступен.");

            await File.WriteAllTextAsync(Path.Combine(stagingDirectory, "daybell-runtime.json"),
                JsonSerializer.Serialize(new
                {
                    python_version = PythonVersion,
                    distribution_url = RuntimeArchiveUrl,
                    distribution_sha256 = RuntimeArchiveSha256,
                    pip_bootstrap_url = PipBootstrapUrl,
                    isolated_embedded_distribution = true,
                    pip_available = true,
                    installed_at_utc = DateTimeOffset.UtcNow
                }, new JsonSerializerOptions { WriteIndented = true }),
                cancellationToken);

            // Do not replace the previous runtime until the staged interpreter is usable.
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
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            try
            {
                await File.AppendAllTextAsync(logPath,
                    $"{Environment.NewLine}INSTALL FAILED: {exception}{Environment.NewLine}",
                    CancellationToken.None);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            throw new InvalidOperationException(
                $"Не удалось установить изолированный Python Runtime. Диагностический лог: {logPath}. " +
                exception.Message, exception);
        }
        finally
        {
            TryDeleteFile(archivePath);
            TryDeleteFile(bootstrapPath);
            TryDeleteDirectory(stagingDirectory);

            if (installSucceeded)
                TryDeleteFile(logPath);
            // Keep the diagnostic log on failure. The system Python is never touched.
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
            return false;
        }
    }

    private static void ConfigureEmbeddedPython(string pathFile)
    {
        var lines = File.ReadAllLines(pathFile).ToList();
        if (!lines.Any(line => string.Equals(line.Trim(), "Lib\\site-packages", StringComparison.OrdinalIgnoreCase)))
            lines.Add("Lib\\site-packages");

        // The embeddable build disables site initialization by default. Enable it so
        // pip and subsequently installed packages are importable by the sidecar.
        lines.RemoveAll(line => string.Equals(line.Trim(), "# import site", StringComparison.OrdinalIgnoreCase));
        if (!lines.Any(line => string.Equals(line.Trim(), "import site", StringComparison.OrdinalIgnoreCase)))
            lines.Add("import site");

        File.WriteAllLines(pathFile, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private async Task DownloadFileAsync(
        string url,
        string destination,
        long maximumBytes,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length > maximumBytes)
            throw new InvalidDataException($"Загружаемый файл превышает допустимый размер ({maximumBytes} байт).");

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buffer = new byte[64 * 1024];
        long total = 0;
        while (true)
        {
            var read = await input.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (read == 0)
                break;
            total += read;
            if (total > maximumBytes)
                throw new InvalidDataException($"Загружаемый файл превышает допустимый размер ({maximumBytes} байт).");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            progress?.Report(total);
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task RunPythonAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string logPath,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить изолированный Python.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }

            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        await File.AppendAllTextAsync(logPath,
            $"Command: python {string.Join(" ", arguments.Select(QuoteForLog))}{Environment.NewLine}" +
            $"Exit code: {process.ExitCode}{Environment.NewLine}" +
            $"STDOUT:{Environment.NewLine}{stdout}{Environment.NewLine}" +
            $"STDERR:{Environment.NewLine}{stderr}{Environment.NewLine}",
            cancellationToken);

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"Команда Python завершилась с кодом {process.ExitCode}: {Tail(stderr + Environment.NewLine + stdout, 4000)}");
    }

    private static string QuoteForLog(string value) =>
        value.Contains(' ') ? "\"" + value + "\"" : value;

    private static async Task<bool> HasPipAsync(string executable, CancellationToken cancellationToken)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            ArgumentList = { "-m", "pip", "--version" },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        });
        if (process is null)
            return false;

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        await Task.WhenAll(stdoutTask, stderrTask);
        return process.ExitCode == 0;
    }

    private static async Task<string> ReadPythonVersionAsync(string executable, CancellationToken cancellationToken)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = executable,
            ArgumentList = { "--version" },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Не удалось запустить Python.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = (await stdoutTask) + (await stderrTask);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Проверка Python завершилась с ошибкой: {output}");
        return output.Trim();
    }

    private static string Tail(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[^maxLength..];

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public sealed record LocalAudioRuntimeInstallResult(
    string PythonExecutable,
    string PythonVersion,
    bool AlreadyInstalled);
