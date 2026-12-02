using System.IO;
using Microsoft.Data.Sqlite;

namespace DayBell.Windows.Runtime;

public enum LocalAudioJobStatus
{
    Queued,
    Running,
    Retry,
    Completed,
    Failed,
    Cancelled
}

public sealed record LocalAudioJob(
    Guid Id,
    Guid OccurrenceId,
    string SourcePath,
    string Route,
    string Stage,
    LocalAudioJobStatus Status,
    string IdempotencyKey,
    string? ModelFingerprint,
    string? ResultPath,
    string? ErrorCode,
    string? ErrorMessage,
    int AttemptCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Durable local queue/checkpoint index. Audio and structured result files remain
/// separate files; this database stores only their paths and processing metadata.
/// </summary>
public sealed class LocalAudioJobStore
{
    private readonly string _databasePath;

    public LocalAudioJobStore(string? databasePath = null)
    {
        _databasePath = databasePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DayBell", "local-audio.db");
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_databasePath)!);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            PRAGMA foreign_keys=ON;
            CREATE TABLE IF NOT EXISTS local_audio_jobs (
                id TEXT PRIMARY KEY NOT NULL,
                occurrence_id TEXT NOT NULL,
                source_path TEXT NOT NULL,
                route TEXT NOT NULL CHECK (route IN ('local', 'server')),
                stage TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('queued', 'running', 'retry', 'completed', 'failed', 'cancelled')),
                idempotency_key TEXT NOT NULL UNIQUE,
                model_fingerprint TEXT NULL,
                result_path TEXT NULL,
                error_code TEXT NULL,
                error_message TEXT NULL,
                attempt_count INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_local_audio_jobs_recovery
                ON local_audio_jobs(status, updated_at);
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Call once when the application starts to recover jobs interrupted by a process exit.</summary>
    public async Task RecoverInterruptedJobsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE local_audio_jobs
            SET status='retry', updated_at=$now
            WHERE status='running';
            """;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<LocalAudioJob> EnqueueAsync(
        Guid occurrenceId,
        string sourcePath,
        string route,
        string idempotencyKey,
        string? modelFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        if (occurrenceId == Guid.Empty) throw new ArgumentException("Occurrence ID is required.", nameof(occurrenceId));
        if (string.IsNullOrWhiteSpace(sourcePath)) throw new ArgumentException("Source path is required.", nameof(sourcePath));
        if (route is not ("local" or "server")) throw new ArgumentOutOfRangeException(nameof(route));
        if (string.IsNullOrWhiteSpace(idempotencyKey)) throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));

        await InitializeAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        await using var connection = await OpenAsync(cancellationToken);
        await using (var insert = connection.CreateCommand())
        {
            insert.CommandText = """
                INSERT OR IGNORE INTO local_audio_jobs
                    (id, occurrence_id, source_path, route, stage, status, idempotency_key,
                     model_fingerprint, attempt_count, created_at, updated_at)
                VALUES ($id, $occurrence, $source, $route, 'queued', 'queued', $key,
                        $fingerprint, 0, $now, $now);
                """;
            insert.Parameters.AddWithValue("$id", id.ToString());
            insert.Parameters.AddWithValue("$occurrence", occurrenceId.ToString());
            insert.Parameters.AddWithValue("$source", sourcePath);
            insert.Parameters.AddWithValue("$route", route);
            insert.Parameters.AddWithValue("$key", idempotencyKey);
            insert.Parameters.AddWithValue("$fingerprint", (object?)modelFingerprint ?? DBNull.Value);
            insert.Parameters.AddWithValue("$now", now.ToString("O"));
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        var existing = await FindByKeyAsync(connection, idempotencyKey, cancellationToken)
            ?? throw new InvalidOperationException("The local audio job could not be persisted.");
        if (existing.OccurrenceId != occurrenceId ||
            !string.Equals(existing.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(existing.Route, route, StringComparison.Ordinal))
            throw new InvalidOperationException("The idempotency key is already associated with a different audio job.");
        return existing;
    }

    public async Task<LocalAudioJob?> GetByIdempotencyKeyAsync(
        string idempotencyKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new ArgumentException("Idempotency key is required.", nameof(idempotencyKey));
        if (!File.Exists(_databasePath)) return null;
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        return await FindByKeyAsync(connection, idempotencyKey, cancellationToken);
    }

    public async Task<IReadOnlyList<LocalAudioJob>> GetRecoverableAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, occurrence_id, source_path, route, stage, status, idempotency_key,
                   model_fingerprint, result_path, error_code, error_message, attempt_count,
                   created_at, updated_at
            FROM local_audio_jobs
            WHERE status IN ('queued', 'retry')
            ORDER BY created_at;
            """;
        var jobs = new List<LocalAudioJob>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) jobs.Add(ReadJob(reader));
        return jobs;
    }

    public async Task UpdateAsync(
        Guid jobId,
        string stage,
        LocalAudioJobStatus status,
        string? resultPath = null,
        string? errorCode = null,
        string? errorMessage = null,
        string? modelFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(stage)) throw new ArgumentException("Stage is required.", nameof(stage));
        await InitializeAsync(cancellationToken);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE local_audio_jobs
            SET stage=$stage,
                status=$status,
                result_path=COALESCE($result, result_path),
                error_code=$error_code,
                error_message=$error_message,
                model_fingerprint=COALESCE($fingerprint, model_fingerprint),
                attempt_count=attempt_count + CASE WHEN $status='running' AND status<>'running' THEN 1 ELSE 0 END,
                updated_at=$now
            WHERE id=$id;
            """;
        command.Parameters.AddWithValue("$stage", stage);
        command.Parameters.AddWithValue("$status", ToDatabaseStatus(status));
        command.Parameters.AddWithValue("$result", (object?)resultPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$error_code", (object?)errorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("$error_message", (object?)errorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$fingerprint", (object?)modelFingerprint ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$id", jobId.ToString());
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            throw new KeyNotFoundException($"Local audio job {jobId} was not found.");
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task<LocalAudioJob?> FindByKeyAsync(
        SqliteConnection connection, string key, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, occurrence_id, source_path, route, stage, status, idempotency_key,
                   model_fingerprint, result_path, error_code, error_message, attempt_count,
                   created_at, updated_at
            FROM local_audio_jobs WHERE idempotency_key=$key;
            """;
        command.Parameters.AddWithValue("$key", key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
    }

    private static LocalAudioJob ReadJob(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        Guid.Parse(reader.GetString(1)),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        Enum.Parse<LocalAudioJobStatus>(reader.GetString(5), ignoreCase: true),
        reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10),
        reader.GetInt32(11),
        DateTimeOffset.Parse(reader.GetString(12)),
        DateTimeOffset.Parse(reader.GetString(13)));

    private static string ToDatabaseStatus(LocalAudioJobStatus status) => status switch
    {
        LocalAudioJobStatus.Queued => "queued",
        LocalAudioJobStatus.Running => "running",
        LocalAudioJobStatus.Retry => "retry",
        LocalAudioJobStatus.Completed => "completed",
        LocalAudioJobStatus.Failed => "failed",
        LocalAudioJobStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };
}
