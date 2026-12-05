using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using DayBell.Core.Meetings;
using DayBell.Core.Persistence;
using DayBell.Core.Recurrence;
using Microsoft.Data.Sqlite;

namespace DayBell.Windows.Persistence;

/// <summary>SQLite-backed local working copy. Schema changes are versioned with PRAGMA user_version.</summary>
public sealed class SqliteDayBellStore(string databasePath) : IDayBellStore
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared,
        Pooling = false
    }.ToString();

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        await using var connection = await OpenAsync(cancellationToken);
        var versionCommand = connection.CreateCommand();
        versionCommand.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(await versionCommand.ExecuteScalarAsync(cancellationToken));

        if (version > 10)
            throw new InvalidOperationException($"Database schema version {version} is newer than this application supports.");

        if (version == 0)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                CREATE TABLE meetings (
                    id TEXT NOT NULL PRIMARY KEY,
                    meeting_at TEXT NOT NULL,
                    title TEXT NOT NULL,
                    source TEXT NOT NULL,
                    description TEXT NOT NULL,
                    lead_minutes INTEGER NOT NULL,
                    cancelled INTEGER NOT NULL,
                    completed INTEGER NOT NULL,
                    snooze_until TEXT NULL,
                    snooze_count INTEGER NOT NULL,
                    recurrence_series_id TEXT NULL,
                    occurrence_date TEXT NULL,
                    is_recurrence_exception INTEGER NOT NULL,
                    CHECK (lead_minutes BETWEEN 0 AND 1440),
                    CHECK (snooze_count >= 0),
                    CHECK ((recurrence_series_id IS NULL) = (occurrence_date IS NULL))
                );
                CREATE INDEX ix_meetings_at ON meetings(meeting_at);
                CREATE UNIQUE INDEX ux_meetings_series_date ON meetings(recurrence_series_id, occurrence_date) WHERE recurrence_series_id IS NOT NULL;
                CREATE TABLE recurrence_series (
                    id TEXT NOT NULL PRIMARY KEY,
                    title TEXT NOT NULL,
                    source TEXT NOT NULL,
                    description TEXT NOT NULL,
                    lead_minutes INTEGER NOT NULL,
                    days_of_week_mask INTEGER NOT NULL,
                    local_time_minutes INTEGER NOT NULL,
                    time_zone_id TEXT NOT NULL,
                    start_date TEXT NOT NULL,
                    end_date TEXT NULL,
                    is_active INTEGER NOT NULL,
                    CHECK (lead_minutes BETWEEN 0 AND 1440),
                    CHECK (days_of_week_mask BETWEEN 1 AND 127),
                    CHECK (local_time_minutes BETWEEN 0 AND 1439)
                );
                PRAGMA user_version = 1;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = 1;
        }

        if (version == 1)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                CREATE TABLE mutation_outbox (
                    sequence INTEGER PRIMARY KEY AUTOINCREMENT,
                    mutation_id TEXT NOT NULL UNIQUE,
                    aggregate_type TEXT NOT NULL,
                    aggregate_id TEXT NOT NULL,
                    operation TEXT NOT NULL,
                    payload_json TEXT NOT NULL,
                    expected_revision INTEGER NULL,
                    status TEXT NOT NULL DEFAULT 'pending',
                    created_at TEXT NOT NULL,
                    attempt_count INTEGER NOT NULL DEFAULT 0,
                    last_error TEXT NULL
                );
                CREATE INDEX ix_mutation_outbox_status_sequence
                    ON mutation_outbox(status, sequence);
                CREATE INDEX ix_mutation_outbox_aggregate_sequence
                    ON mutation_outbox(aggregate_type, aggregate_id, sequence);
                PRAGMA user_version = 2;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = 2;
        }

        if (version == 2)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                CREATE TABLE server_aggregate_state (
                    aggregate_type TEXT NOT NULL,
                    aggregate_id TEXT NOT NULL,
                    revision INTEGER NOT NULL CHECK (revision >= 1),
                    deleted_at TEXT NULL,
                    PRIMARY KEY (aggregate_type, aggregate_id)
                );
                PRAGMA user_version = 3;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = 3;
        }

        if (version == 3)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                ALTER TABLE mutation_outbox ADD COLUMN conflict_detail TEXT NULL;
                CREATE INDEX ix_mutation_outbox_conflict ON mutation_outbox(status, aggregate_type, aggregate_id);
                PRAGMA user_version = 4;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = 4;
        }

        if (version == 4)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = "CREATE TABLE realtime_sync_state (user_id TEXT NOT NULL PRIMARY KEY, credential_fingerprint TEXT NOT NULL, last_sequence INTEGER NOT NULL CHECK (last_sequence >= 0), updated_at TEXT NOT NULL); PRAGMA user_version = 5;";
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = 5;
        }

        if (version == 5)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                CREATE TABLE calendar_projection_state (
                    meeting_id TEXT NOT NULL,
                    calendar_id TEXT NOT NULL,
                    event_id TEXT NOT NULL,
                    fingerprint TEXT NOT NULL,
                    server_revision INTEGER NOT NULL CHECK (server_revision >= 1),
                    etag TEXT NULL,
                    status TEXT NOT NULL DEFAULT 'synced',
                    conflict_detail TEXT NULL,
                    updated_at TEXT NOT NULL,
                    PRIMARY KEY (meeting_id, calendar_id)
                );
                CREATE INDEX ix_calendar_projection_calendar ON calendar_projection_state(calendar_id, status);
                PRAGMA user_version = 6;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = 6;
        }

        if (version == 6)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                CREATE TABLE outage_calendar_exchange_state (
                    meeting_id TEXT NOT NULL,
                    calendar_id TEXT NOT NULL,
                    event_id TEXT NOT NULL,
                    mutation_id TEXT NOT NULL,
                    fingerprint TEXT NOT NULL,
                    etag TEXT NULL,
                    status TEXT NOT NULL DEFAULT 'pending',
                    conflict_detail TEXT NULL,
                    updated_at TEXT NOT NULL,
                    PRIMARY KEY (meeting_id, calendar_id)
                );
                CREATE INDEX ix_outage_calendar_exchange_calendar
                    ON outage_calendar_exchange_state(calendar_id, status);
                PRAGMA user_version = 7;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = 7;
        }

        if (version == 7)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                ALTER TABLE recurrence_series ADD COLUMN weekday_times_json TEXT NULL;
                PRAGMA user_version = 8;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = 8;
        }

        if (version == 8)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                ALTER TABLE meetings ADD COLUMN meeting_type_id TEXT NULL;
                ALTER TABLE recurrence_series ADD COLUMN meeting_type_id TEXT NULL;
                PRAGMA user_version = 9;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = 9;
        }

        if (version == 9)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            var command = connection.CreateCommand();
            command.Transaction = (SqliteTransaction)transaction;
            command.CommandText = """
                ALTER TABLE meetings ADD COLUMN retain_media INTEGER NOT NULL DEFAULT 0;
                PRAGMA user_version = 10;
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            version = 10;
        }

    }

    public async Task<SnapshotApplyResult> ApplyServerSnapshotAsync(
        DayBellServerSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        foreach (var item in snapshot.Meetings) item.Meeting.Validate();
        foreach (var item in snapshot.RecurrenceSeries) item.Series.Validate();

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var meetingsApplied = 0;
        var meetingsSkipped = 0;
        foreach (var item in snapshot.Meetings)
        {
            var parentSeriesPending = item.Meeting.RecurrenceSeriesId is { } parentSeriesId &&
                await HasPendingMutationAsync(connection, (SqliteTransaction)transaction, "series", parentSeriesId, cancellationToken);
            if (parentSeriesPending ||
                await HasPendingMutationAsync(connection, (SqliteTransaction)transaction, "meeting", item.Meeting.Id, cancellationToken))
            {
                // Preserve local edits, but retain the canonical revision as their update baseline.
                await SaveServerStateAsync(connection, (SqliteTransaction)transaction, "meeting", item.Meeting.Id, item.Revision, item.DeletedAt, cancellationToken);
                meetingsSkipped++;
                continue;
            }

            if (item.DeletedAt is null)
                await UpsertServerMeetingAsync(connection, (SqliteTransaction)transaction, item.Meeting, cancellationToken);
            else
                await DeleteServerMeetingAsync(connection, (SqliteTransaction)transaction, item.Meeting.Id, cancellationToken);

            await SaveServerStateAsync(connection, (SqliteTransaction)transaction, "meeting", item.Meeting.Id, item.Revision, item.DeletedAt, cancellationToken);
            meetingsApplied++;
        }

        var seriesApplied = 0;
        var seriesSkipped = 0;
        foreach (var item in snapshot.RecurrenceSeries)
        {
            if (await HasPendingMutationAsync(connection, (SqliteTransaction)transaction, "series", item.Series.Id, cancellationToken) ||
                (item.DeletedAt is not null && await HasPendingSeriesMeetingsAsync(connection, (SqliteTransaction)transaction, item.Series.Id, cancellationToken)))
            {
                // Preserve local edits, but retain the canonical revision as their update baseline.
                await SaveServerStateAsync(connection, (SqliteTransaction)transaction, "series", item.Series.Id, item.Revision, item.DeletedAt, cancellationToken);
                seriesSkipped++;
                continue;
            }

            if (item.DeletedAt is null)
                await UpsertServerSeriesAsync(connection, (SqliteTransaction)transaction, item.Series, cancellationToken);
            else
                await DeleteServerSeriesAsync(connection, (SqliteTransaction)transaction, item.Series.Id, cancellationToken);

            await SaveServerStateAsync(connection, (SqliteTransaction)transaction, "series", item.Series.Id, item.Revision, item.DeletedAt, cancellationToken);
            seriesApplied++;
        }

        await transaction.CommitAsync(cancellationToken);
        return new SnapshotApplyResult(meetingsApplied, meetingsSkipped, seriesApplied, seriesSkipped);
    }


    public async Task<DayBellRealtimeSyncState?> GetRealtimeSyncStateAsync(string userId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT user_id, credential_fingerprint, last_sequence FROM realtime_sync_state WHERE user_id=$user;";
        command.Parameters.AddWithValue("$user", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new DayBellRealtimeSyncState(reader.GetString(0), reader.GetString(1), reader.GetInt64(2))
            : null;
    }

    public async Task<DayBellRealtimeSyncState?> GetLatestRealtimeSyncStateAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT user_id, credential_fingerprint, last_sequence FROM realtime_sync_state ORDER BY updated_at DESC LIMIT 1;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new DayBellRealtimeSyncState(reader.GetString(0), reader.GetString(1), reader.GetInt64(2))
            : null;
    }

    public Task<SnapshotApplyResult> ApplyRealtimeSnapshotAsync(
        DayBellServerSnapshot snapshot, string userId, string credentialFingerprint, long sequence,
        CancellationToken cancellationToken = default) =>
        ApplyRealtimeStateAsync(snapshot, userId, credentialFingerprint, sequence, cancellationToken);

    public Task<SnapshotApplyResult> ApplyRealtimeEventAsync(
        DayBellServerSnapshot delta, string userId, string credentialFingerprint, long sequence,
        CancellationToken cancellationToken = default) =>
        ApplyRealtimeStateAsync(delta, userId, credentialFingerprint, sequence, cancellationToken);

    private async Task<SnapshotApplyResult> ApplyRealtimeStateAsync(
        DayBellServerSnapshot snapshot, string userId, string credentialFingerprint, long sequence,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrWhiteSpace(userId)) throw new ArgumentException("User ID is required.", nameof(userId));
        if (string.IsNullOrWhiteSpace(credentialFingerprint)) throw new ArgumentException("Credential fingerprint is required.", nameof(credentialFingerprint));
        if (sequence < 0) throw new ArgumentOutOfRangeException(nameof(sequence));
        foreach (var item in snapshot.Meetings) item.Meeting.Validate();
        foreach (var item in snapshot.RecurrenceSeries) item.Series.Validate();

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = connection.CreateCommand();
        current.Transaction = (SqliteTransaction)transaction;
        current.CommandText = "SELECT credential_fingerprint,last_sequence FROM realtime_sync_state WHERE user_id=$user;";
        current.Parameters.AddWithValue("$user", userId);
        await using (var reader = await current.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken) &&
                reader.GetString(0) == credentialFingerprint && sequence <= reader.GetInt64(1))
            {
                await reader.DisposeAsync();
                await transaction.CommitAsync(cancellationToken);
                return new SnapshotApplyResult(0, 0, 0, 0);
            }
        }

        var meetingsApplied = 0;
        var meetingsSkipped = 0;
        foreach (var item in snapshot.Meetings)
        {
            var parentPending = item.Meeting.RecurrenceSeriesId is { } parent &&
                await HasPendingMutationAsync(connection, (SqliteTransaction)transaction, "series", parent, cancellationToken);
            if (parentPending ||
                await HasPendingMutationAsync(connection, (SqliteTransaction)transaction, "meeting", item.Meeting.Id, cancellationToken))
            {
                await SaveServerStateAsync(connection, (SqliteTransaction)transaction, "meeting", item.Meeting.Id, item.Revision, item.DeletedAt, cancellationToken);
                meetingsSkipped++;
                continue;
            }

            if (item.DeletedAt is null)
                await UpsertServerMeetingAsync(connection, (SqliteTransaction)transaction, item.Meeting, cancellationToken);
            else
                await DeleteServerMeetingAsync(connection, (SqliteTransaction)transaction, item.Meeting.Id, cancellationToken);
            await SaveServerStateAsync(connection, (SqliteTransaction)transaction, "meeting", item.Meeting.Id, item.Revision, item.DeletedAt, cancellationToken);
            meetingsApplied++;
        }

        var seriesApplied = 0;
        var seriesSkipped = 0;
        foreach (var item in snapshot.RecurrenceSeries)
        {
            if (await HasPendingMutationAsync(connection, (SqliteTransaction)transaction, "series", item.Series.Id, cancellationToken) ||
                (item.DeletedAt is not null &&
                 await HasPendingSeriesMeetingsAsync(connection, (SqliteTransaction)transaction, item.Series.Id, cancellationToken)))
            {
                await SaveServerStateAsync(connection, (SqliteTransaction)transaction, "series", item.Series.Id, item.Revision, item.DeletedAt, cancellationToken);
                seriesSkipped++;
                continue;
            }

            if (item.DeletedAt is null)
                await UpsertServerSeriesAsync(connection, (SqliteTransaction)transaction, item.Series, cancellationToken);
            else
                await DeleteServerSeriesAsync(connection, (SqliteTransaction)transaction, item.Series.Id, cancellationToken);
            await SaveServerStateAsync(connection, (SqliteTransaction)transaction, "series", item.Series.Id, item.Revision, item.DeletedAt, cancellationToken);
            seriesApplied++;
        }

        var state = connection.CreateCommand();
        state.Transaction = (SqliteTransaction)transaction;
        state.CommandText = "INSERT INTO realtime_sync_state(user_id,credential_fingerprint,last_sequence,updated_at) VALUES($user,$fingerprint,$sequence,$updated) ON CONFLICT(user_id) DO UPDATE SET credential_fingerprint=excluded.credential_fingerprint,last_sequence=excluded.last_sequence,updated_at=excluded.updated_at;";
        state.Parameters.AddWithValue("$user", userId);
        state.Parameters.AddWithValue("$fingerprint", credentialFingerprint);
        state.Parameters.AddWithValue("$sequence", sequence);
        state.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O"));
        await state.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new SnapshotApplyResult(meetingsApplied, meetingsSkipped, seriesApplied, seriesSkipped);
    }

    private static async Task<bool> HasPendingMutationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string type, Guid id, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM mutation_outbox WHERE aggregate_type=$type AND aggregate_id=$id AND status IN ('pending','retry','attempted'));";
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    private static async Task<bool> HasPendingSeriesMeetingsAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid seriesId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM mutation_outbox o
                INNER JOIN meetings m ON m.id=o.aggregate_id
                WHERE o.aggregate_type='meeting'
                  AND m.recurrence_series_id=$series
                  AND o.status IN ('pending','retry','attempted')
            );
            """;
        command.Parameters.AddWithValue("$series", seriesId.ToString("D"));
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    private static async Task DeleteServerStateAsync(
        SqliteConnection connection, SqliteTransaction transaction, string type, Guid id, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM server_aggregate_state WHERE aggregate_type=$type AND aggregate_id=$id;";
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task SaveServerStateAsync(
        SqliteConnection connection, SqliteTransaction transaction, string type, Guid id,
        int revision, DateTimeOffset? deletedAt, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO server_aggregate_state (aggregate_type, aggregate_id, revision, deleted_at)
            VALUES ($type,$id,$revision,$deleted)
            ON CONFLICT(aggregate_type, aggregate_id) DO UPDATE SET
                revision=excluded.revision, deleted_at=excluded.deleted_at;
            """;
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$revision", revision);
        command.Parameters.AddWithValue("$deleted", (object?)deletedAt?.ToUniversalTime().ToString("O") ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertServerMeetingAsync(
        SqliteConnection connection, SqliteTransaction transaction, Meeting meeting, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO meetings (id,meeting_at,title,source,description,lead_minutes,cancelled,completed,snooze_until,snooze_count,recurrence_series_id,occurrence_date,is_recurrence_exception,meeting_type_id,retain_media) VALUES ($id,$at,$title,$source,$description,$lead,$cancelled,$completed,$snooze,$snoozeCount,$series,$date,$exception,$meetingType,$retainMedia)
            ON CONFLICT(id) DO UPDATE SET meeting_at=excluded.meeting_at,title=excluded.title,source=excluded.source,
                description=excluded.description,lead_minutes=excluded.lead_minutes,cancelled=excluded.cancelled,
                completed=excluded.completed,snooze_until=excluded.snooze_until,snooze_count=excluded.snooze_count,
                recurrence_series_id=excluded.recurrence_series_id,occurrence_date=excluded.occurrence_date,
                is_recurrence_exception=excluded.is_recurrence_exception,meeting_type_id=excluded.meeting_type_id,
                retain_media=excluded.retain_media;
            """;
        BindMeeting(command, meeting);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertServerSeriesAsync(
        SqliteConnection connection, SqliteTransaction transaction, WeeklyRecurrence series, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO recurrence_series (
                id,title,source,description,lead_minutes,days_of_week_mask,local_time_minutes,
                time_zone_id,start_date,end_date,is_active,weekday_times_json,meeting_type_id
            ) VALUES ($id,$title,$source,$description,$lead,$days,$time,$zone,$start,$end,$active,$weekdayTimes,$meetingType)
            ON CONFLICT(id) DO UPDATE SET title=excluded.title,source=excluded.source,description=excluded.description,
                lead_minutes=excluded.lead_minutes,days_of_week_mask=excluded.days_of_week_mask,
                local_time_minutes=excluded.local_time_minutes,time_zone_id=excluded.time_zone_id,
                start_date=excluded.start_date,end_date=excluded.end_date,is_active=excluded.is_active,
                weekday_times_json=excluded.weekday_times_json,meeting_type_id=excluded.meeting_type_id;
            """;
        BindSeries(command, series);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DeleteServerMeetingAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid id, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM meetings WHERE id=$id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DeleteServerSeriesAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid id, CancellationToken cancellationToken)
    {
        var meetings = connection.CreateCommand();
        meetings.Transaction = transaction;
        meetings.CommandText = "DELETE FROM meetings WHERE recurrence_series_id=$id;";
        meetings.Parameters.AddWithValue("$id", id.ToString("D"));
        await meetings.ExecuteNonQueryAsync(cancellationToken);

        var series = connection.CreateCommand();
        series.Transaction = transaction;
        series.CommandText = "DELETE FROM recurrence_series WHERE id=$id;";
        series.Parameters.AddWithValue("$id", id.ToString("D"));
        await series.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void BindMeeting(SqliteCommand command, Meeting meeting)
    {
        command.Parameters.AddWithValue("$id", meeting.Id.ToString("D"));
        command.Parameters.AddWithValue("$at", meeting.MeetingAt.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$title", meeting.Title);
        command.Parameters.AddWithValue("$source", meeting.Source);
        command.Parameters.AddWithValue("$description", meeting.Description);
        command.Parameters.AddWithValue("$lead", meeting.LeadMinutes);
        command.Parameters.AddWithValue("$cancelled", meeting.Cancelled ? 1 : 0);
        command.Parameters.AddWithValue("$completed", meeting.Completed ? 1 : 0);
        command.Parameters.AddWithValue("$snooze", (object?)meeting.SnoozeUntil?.ToUniversalTime().ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$snoozeCount", meeting.SnoozeCount);
        command.Parameters.AddWithValue("$series", (object?)meeting.RecurrenceSeriesId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$date", (object?)meeting.OccurrenceDate?.ToString("yyyy-MM-dd") ?? DBNull.Value);
        command.Parameters.AddWithValue("$exception", meeting.IsRecurrenceException ? 1 : 0);
        command.Parameters.AddWithValue("$meetingType", (object?)meeting.MeetingTypeId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$retainMedia", meeting.RetainMedia ? 1 : 0);
    }

    private static void BindSeries(SqliteCommand command, WeeklyRecurrence series)
    {
        command.Parameters.AddWithValue("$id", series.Id.ToString("D"));
        command.Parameters.AddWithValue("$title", series.Title);
        command.Parameters.AddWithValue("$source", series.Source);
        command.Parameters.AddWithValue("$description", series.Description);
        command.Parameters.AddWithValue("$lead", series.LeadMinutes);
        command.Parameters.AddWithValue("$days", series.DaysOfWeekMask);
        command.Parameters.AddWithValue("$time", series.LocalTimeMinutes);
        command.Parameters.AddWithValue("$zone", series.TimeZoneId);
        command.Parameters.AddWithValue("$start", series.StartDate.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$end", (object?)series.EndDate?.ToString("yyyy-MM-dd") ?? DBNull.Value);
        command.Parameters.AddWithValue("$active", series.IsActive ? 1 : 0);
        command.Parameters.AddWithValue("$weekdayTimes", JsonSerializer.Serialize(series.WeekdayTimes));
        command.Parameters.AddWithValue("$meetingType", (object?)series.MeetingTypeId?.ToString("D") ?? DBNull.Value);
    }


    public async Task<IReadOnlyList<CalendarProjectionRecord>> GetCalendarProjectionRecordsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.id,m.meeting_at,m.title,m.source,m.description,m.lead_minutes,m.cancelled,m.completed,
                   m.snooze_until,m.snooze_count,m.recurrence_series_id,m.occurrence_date,m.is_recurrence_exception,m.meeting_type_id,m.retain_media,
                   s.aggregate_id,s.revision,s.deleted_at
            FROM server_aggregate_state s
            LEFT JOIN meetings m ON m.id=s.aggregate_id
            WHERE s.aggregate_type='meeting'
              AND NOT EXISTS (
                  SELECT 1 FROM mutation_outbox o
                  WHERE o.aggregate_type='meeting' AND o.aggregate_id=s.aggregate_id
                    AND o.status IN ('pending','retry','attempted','conflict')
              )
            ORDER BY COALESCE(m.meeting_at, s.deleted_at);
            """;
        var result = new List<CalendarProjectionRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var meeting = reader.IsDBNull(0) ? null : ReadMeeting(reader);
            var meetingId = meeting?.Id ?? Guid.Parse(reader.GetString(15));
            var revision = reader.GetInt32(16);
            DateTimeOffset? deletedAt = reader.IsDBNull(17)
                ? null
                : DateTimeOffset.Parse(reader.GetString(17), null, System.Globalization.DateTimeStyles.RoundtripKind);
            if (meeting is null && deletedAt is null) continue;
            result.Add(new CalendarProjectionRecord(meetingId, meeting, revision, deletedAt));
        }
        return result;
    }

    public async Task<IReadOnlyList<CalendarProjectionState>> GetCalendarProjectionStatesAsync(
        string calendarId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(calendarId)) throw new ArgumentException("Calendar ID is required.", nameof(calendarId));
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT meeting_id,calendar_id,event_id,fingerprint,server_revision,etag,status,conflict_detail,updated_at
            FROM calendar_projection_state WHERE calendar_id=$calendar ORDER BY meeting_id;
            """;
        command.Parameters.AddWithValue("$calendar", calendarId);
        var result = new List<CalendarProjectionState>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new CalendarProjectionState(
                Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetInt32(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                DateTimeOffset.Parse(reader.GetString(8), null, System.Globalization.DateTimeStyles.RoundtripKind)));
        return result;
    }

    public async Task SaveCalendarProjectionStateAsync(CalendarProjectionState state, CancellationToken cancellationToken = default)
    {
        if (state.MeetingId == Guid.Empty || string.IsNullOrWhiteSpace(state.CalendarId) ||
            string.IsNullOrWhiteSpace(state.EventId) || string.IsNullOrWhiteSpace(state.Fingerprint) ||
            state.ServerRevision < 1)
            throw new ArgumentException("Calendar projection state is incomplete.", nameof(state));
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO calendar_projection_state
                (meeting_id,calendar_id,event_id,fingerprint,server_revision,etag,status,conflict_detail,updated_at)
            VALUES ($meeting,$calendar,$event,$fingerprint,$revision,$etag,$status,$detail,$updated)
            ON CONFLICT(meeting_id,calendar_id) DO UPDATE SET
                event_id=excluded.event_id,fingerprint=excluded.fingerprint,server_revision=excluded.server_revision,
                etag=excluded.etag,status=excluded.status,conflict_detail=excluded.conflict_detail,updated_at=excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$meeting", state.MeetingId.ToString("D"));
        command.Parameters.AddWithValue("$calendar", state.CalendarId);
        command.Parameters.AddWithValue("$event", state.EventId);
        command.Parameters.AddWithValue("$fingerprint", state.Fingerprint);
        command.Parameters.AddWithValue("$revision", state.ServerRevision);
        command.Parameters.AddWithValue("$etag", (object?)state.ETag ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", state.Status);
        command.Parameters.AddWithValue("$detail", (object?)state.ConflictDetail ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", state.UpdatedAt.ToUniversalTime().ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteCalendarProjectionStateAsync(Guid meetingId, string calendarId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM calendar_projection_state WHERE meeting_id=$meeting AND calendar_id=$calendar;";
        command.Parameters.AddWithValue("$meeting", meetingId.ToString("D"));
        command.Parameters.AddWithValue("$calendar", calendarId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OutageCalendarExchangeState>> GetOutageCalendarExchangeStatesAsync(
        string calendarId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(calendarId)) throw new ArgumentException("Calendar ID is required.", nameof(calendarId));
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT meeting_id,calendar_id,event_id,mutation_id,fingerprint,etag,status,conflict_detail,updated_at
            FROM outage_calendar_exchange_state WHERE calendar_id=$calendar ORDER BY meeting_id;
            """;
        command.Parameters.AddWithValue("$calendar", calendarId);
        var result = new List<OutageCalendarExchangeState>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new OutageCalendarExchangeState(
                Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                Guid.Parse(reader.GetString(3)), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                DateTimeOffset.Parse(reader.GetString(8), null, System.Globalization.DateTimeStyles.RoundtripKind)));
        return result;
    }

    public async Task SaveOutageCalendarExchangeStateAsync(
        OutageCalendarExchangeState state, CancellationToken cancellationToken = default)
    {
        if (state.MeetingId == Guid.Empty || state.MutationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(state.CalendarId) || string.IsNullOrWhiteSpace(state.EventId) ||
            string.IsNullOrWhiteSpace(state.Fingerprint))
            throw new ArgumentException("Outage Calendar exchange state is incomplete.", nameof(state));
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO outage_calendar_exchange_state
                (meeting_id,calendar_id,event_id,mutation_id,fingerprint,etag,status,conflict_detail,updated_at)
            VALUES ($meeting,$calendar,$event,$mutation,$fingerprint,$etag,$status,$detail,$updated)
            ON CONFLICT(meeting_id,calendar_id) DO UPDATE SET
                event_id=excluded.event_id,mutation_id=excluded.mutation_id,
                fingerprint=excluded.fingerprint,etag=excluded.etag,status=excluded.status,
                conflict_detail=excluded.conflict_detail,updated_at=excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$meeting", state.MeetingId.ToString("D"));
        command.Parameters.AddWithValue("$calendar", state.CalendarId);
        command.Parameters.AddWithValue("$event", state.EventId);
        command.Parameters.AddWithValue("$mutation", state.MutationId.ToString("D"));
        command.Parameters.AddWithValue("$fingerprint", state.Fingerprint);
        command.Parameters.AddWithValue("$etag", (object?)state.ETag ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", state.Status);
        command.Parameters.AddWithValue("$detail", (object?)state.ConflictDetail ?? DBNull.Value);
        command.Parameters.AddWithValue("$updated", state.UpdatedAt.ToUniversalTime().ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task DeleteOutageCalendarExchangeStateAsync(
        Guid meetingId, string calendarId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM outage_calendar_exchange_state WHERE meeting_id=$meeting AND calendar_id=$calendar;";
        command.Parameters.AddWithValue("$meeting", meetingId.ToString("D"));
        command.Parameters.AddWithValue("$calendar", calendarId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<Meeting>> GetMeetingsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM meetings ORDER BY meeting_at;";
        var result = new List<Meeting>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadMeeting(reader));
        return result;
    }

    public async Task<Meeting?> GetMeetingAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM meetings WHERE id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadMeeting(reader) : null;
    }

    public async Task SaveMeetingAsync(Meeting meeting, CancellationToken cancellationToken = default)
    {
        meeting.Validate();
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO meetings (id,meeting_at,title,source,description,lead_minutes,cancelled,completed,snooze_until,snooze_count,recurrence_series_id,occurrence_date,is_recurrence_exception,meeting_type_id,retain_media) VALUES (
                $id,$at,$title,$source,$description,$lead,$cancelled,$completed,$snooze,
                $snoozeCount,$series,$date,$exception,$meetingType,$retainMedia
            )
            ON CONFLICT(id) DO UPDATE SET
                meeting_at=excluded.meeting_at,title=excluded.title,source=excluded.source,
                description=excluded.description,lead_minutes=excluded.lead_minutes,
                cancelled=excluded.cancelled,completed=excluded.completed,snooze_until=excluded.snooze_until,
                snooze_count=excluded.snooze_count,recurrence_series_id=excluded.recurrence_series_id,
                occurrence_date=excluded.occurrence_date,is_recurrence_exception=excluded.is_recurrence_exception,meeting_type_id=excluded.meeting_type_id,
                retain_media=excluded.retain_media;
            """;
        command.Parameters.AddWithValue("$id", meeting.Id.ToString("D"));
        command.Parameters.AddWithValue("$at", meeting.MeetingAt.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$title", meeting.Title);
        command.Parameters.AddWithValue("$source", meeting.Source);
        command.Parameters.AddWithValue("$description", meeting.Description);
        command.Parameters.AddWithValue("$lead", meeting.LeadMinutes);
        command.Parameters.AddWithValue("$cancelled", meeting.Cancelled ? 1 : 0);
        command.Parameters.AddWithValue("$completed", meeting.Completed ? 1 : 0);
        command.Parameters.AddWithValue("$snooze", (object?)meeting.SnoozeUntil?.ToUniversalTime().ToString("O") ?? DBNull.Value);
        command.Parameters.AddWithValue("$snoozeCount", meeting.SnoozeCount);
        command.Parameters.AddWithValue("$series", (object?)meeting.RecurrenceSeriesId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$date", (object?)meeting.OccurrenceDate?.ToString("yyyy-MM-dd") ?? DBNull.Value);
        command.Parameters.AddWithValue("$exception", meeting.IsRecurrenceException ? 1 : 0);
        command.Parameters.AddWithValue("$meetingType", (object?)meeting.MeetingTypeId?.ToString("D") ?? DBNull.Value);
        command.Parameters.AddWithValue("$retainMedia", meeting.RetainMedia ? 1 : 0);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnqueueAsync(connection, (SqliteTransaction)transaction, "meeting", meeting.Id, "upsert", JsonSerializer.Serialize(meeting), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteMeetingAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = "DELETE FROM meetings WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnqueueAsync(connection, (SqliteTransaction)transaction, "meeting", id, "delete", JsonSerializer.Serialize(new { id }), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<WeeklyRecurrence>> GetRecurrencesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM recurrence_series ORDER BY start_date, local_time_minutes;";
        var result = new List<WeeklyRecurrence>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadRecurrence(reader));
        return result;
    }

    public async Task<WeeklyRecurrence?> GetRecurrenceAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM recurrence_series WHERE id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRecurrence(reader) : null;
    }

    public async Task SaveRecurrenceAsync(WeeklyRecurrence recurrence, CancellationToken cancellationToken = default)
    {
        recurrence.Validate();
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = """
            INSERT INTO recurrence_series (
                id,title,source,description,lead_minutes,days_of_week_mask,local_time_minutes,
                time_zone_id,start_date,end_date,is_active,weekday_times_json,meeting_type_id
            ) VALUES (
                $id,$title,$source,$description,$lead,$days,$time,$zone,$start,$end,$active,$weekdayTimes,$meetingType
            )
            ON CONFLICT(id) DO UPDATE SET
                title=excluded.title,source=excluded.source,description=excluded.description,
                lead_minutes=excluded.lead_minutes,days_of_week_mask=excluded.days_of_week_mask,
                local_time_minutes=excluded.local_time_minutes,time_zone_id=excluded.time_zone_id,
                start_date=excluded.start_date,end_date=excluded.end_date,is_active=excluded.is_active,
                weekday_times_json=excluded.weekday_times_json,meeting_type_id=excluded.meeting_type_id;
            """;
        command.Parameters.AddWithValue("$id", recurrence.Id.ToString("D"));
        command.Parameters.AddWithValue("$title", recurrence.Title);
        command.Parameters.AddWithValue("$source", recurrence.Source);
        command.Parameters.AddWithValue("$description", recurrence.Description);
        command.Parameters.AddWithValue("$lead", recurrence.LeadMinutes);
        command.Parameters.AddWithValue("$days", recurrence.DaysOfWeekMask);
        command.Parameters.AddWithValue("$time", recurrence.LocalTimeMinutes);
        command.Parameters.AddWithValue("$zone", recurrence.TimeZoneId);
        command.Parameters.AddWithValue("$start", recurrence.StartDate.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$end", (object?)recurrence.EndDate?.ToString("yyyy-MM-dd") ?? DBNull.Value);
        command.Parameters.AddWithValue("$active", recurrence.IsActive ? 1 : 0);
        command.Parameters.AddWithValue("$weekdayTimes", JsonSerializer.Serialize(recurrence.WeekdayTimes));
        command.Parameters.AddWithValue("$meetingType", (object?)recurrence.MeetingTypeId?.ToString("D") ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnqueueAsync(connection, (SqliteTransaction)transaction, "series", recurrence.Id, "upsert", JsonSerializer.Serialize(recurrence), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteRecurrenceAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var meetings = connection.CreateCommand();
        meetings.Transaction = (SqliteTransaction)transaction;
        meetings.CommandText = "DELETE FROM meetings WHERE recurrence_series_id = $id;";
        meetings.Parameters.AddWithValue("$id", id.ToString("D"));
        await meetings.ExecuteNonQueryAsync(cancellationToken);

        var series = connection.CreateCommand();
        series.Transaction = (SqliteTransaction)transaction;
        series.CommandText = "DELETE FROM recurrence_series WHERE id = $id;";
        series.Parameters.AddWithValue("$id", id.ToString("D"));
        await series.ExecuteNonQueryAsync(cancellationToken);
        await EnqueueAsync(connection, (SqliteTransaction)transaction, "series", id, "delete", JsonSerializer.Serialize(new { id }), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OutboxMutation>> GetPendingMutationsAsync(int limit = 100, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT sequence, mutation_id, aggregate_type, aggregate_id, operation, payload_json, expected_revision, status, created_at, attempt_count, last_error FROM mutation_outbox WHERE status IN ('pending','retry','attempted') ORDER BY sequence LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", limit);
        var result = new List<OutboxMutation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new OutboxMutation(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetString(2), Guid.Parse(reader.GetString(3)), reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.GetString(7), DateTimeOffset.Parse(reader.GetString(8)), reader.GetInt32(9), reader.IsDBNull(10) ? null : reader.GetString(10)));
        return result;
    }

    public async Task<IReadOnlyList<OutboxMutation>> GetConflictedMutationsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.sequence,c.mutation_id,c.aggregate_type,c.aggregate_id,
                   COALESCE((SELECT operation FROM mutation_outbox q WHERE q.aggregate_type=c.aggregate_type AND q.aggregate_id=c.aggregate_id
                             AND q.status IN ('conflict','pending','retry','attempted') ORDER BY q.created_at DESC,q.sequence DESC LIMIT 1),c.operation),
                   COALESCE((SELECT payload_json FROM mutation_outbox q WHERE q.aggregate_type=c.aggregate_type AND q.aggregate_id=c.aggregate_id
                             AND q.status IN ('conflict','pending','retry','attempted') ORDER BY q.created_at DESC,q.sequence DESC LIMIT 1),c.payload_json),
                   c.expected_revision,c.status,COALESCE((SELECT created_at FROM mutation_outbox q WHERE q.aggregate_type=c.aggregate_type AND q.aggregate_id=c.aggregate_id AND q.status IN ('conflict','pending','retry','attempted') ORDER BY q.created_at DESC,q.sequence DESC LIMIT 1),c.created_at),c.attempt_count,COALESCE(c.conflict_detail,c.last_error)
            FROM mutation_outbox c WHERE c.status='conflict' ORDER BY c.sequence;
            """;
        var result = new List<OutboxMutation>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new OutboxMutation(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetString(2), Guid.Parse(reader.GetString(3)), reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetInt32(6), reader.GetString(7), DateTimeOffset.Parse(reader.GetString(8)), reader.GetInt32(9), reader.IsDBNull(10) ? null : reader.GetString(10)));
        return result;
    }

    public async Task ResolveConflictKeepLocalAsync(Guid mutationId, DayBellServerSnapshot latestServerState, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(latestServerState);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var conflict = await ReadConflictAggregateAsync(connection, (SqliteTransaction)transaction, mutationId, cancellationToken);
        var latest = await ReadLatestAggregateMutationAsync(connection, (SqliteTransaction)transaction, conflict.AggregateType, conflict.AggregateId, cancellationToken);
        var revision = FindServerRevision(latestServerState, conflict.AggregateType, conflict.AggregateId);
        var operation = latest.Operation switch
        {
            "create" when revision.Revision is not null => "update",
            "update" when revision.Revision is null => "create",
            _ => latest.Operation
        };
        var payload = JsonNode.Parse(latest.PayloadJson) as JsonObject
            ?? throw new InvalidOperationException("The latest local mutation payload is invalid JSON.");
        payload["updated_at"] = latest.CreatedAt.ToUniversalTime().ToString("O");

        var supersede = connection.CreateCommand();
        supersede.Transaction = (SqliteTransaction)transaction;
        supersede.CommandText = "UPDATE mutation_outbox SET status='superseded', last_error=NULL WHERE aggregate_type=$type AND aggregate_id=$id AND status IN ('conflict','pending','retry','attempted');";
        supersede.Parameters.AddWithValue("$type", conflict.AggregateType);
        supersede.Parameters.AddWithValue("$id", conflict.AggregateId.ToString("D"));
        await supersede.ExecuteNonQueryAsync(cancellationToken);

        // A delete of an object that is already absent on the server is a no-op.
        if (operation != "delete" || (revision.Revision is not null && !revision.Deleted))
        {
            var enqueue = connection.CreateCommand();
            enqueue.Transaction = (SqliteTransaction)transaction;
            enqueue.CommandText = "INSERT INTO mutation_outbox(mutation_id,aggregate_type,aggregate_id,operation,payload_json,expected_revision,status,created_at,attempt_count) VALUES($mutation,$type,$id,$operation,$payload,$revision,'pending',$created,0);";
            enqueue.Parameters.AddWithValue("$mutation", Guid.NewGuid().ToString("D"));
            enqueue.Parameters.AddWithValue("$type", conflict.AggregateType);
            enqueue.Parameters.AddWithValue("$id", conflict.AggregateId.ToString("D"));
            enqueue.Parameters.AddWithValue("$operation", operation);
            enqueue.Parameters.AddWithValue("$payload", payload.ToJsonString());
            enqueue.Parameters.AddWithValue("$revision", (object?)revision.Revision ?? DBNull.Value);
            enqueue.Parameters.AddWithValue("$created", latest.CreatedAt.ToUniversalTime().ToString("O"));
            await enqueue.ExecuteNonQueryAsync(cancellationToken);
        }

        if (revision.Revision is { } serverRevision)
            await SaveServerStateAsync(connection, (SqliteTransaction)transaction, conflict.AggregateType, conflict.AggregateId, serverRevision,
                FindServerDeletedAt(latestServerState, conflict.AggregateType, conflict.AggregateId), cancellationToken);
        else
            await DeleteServerStateAsync(connection, (SqliteTransaction)transaction, conflict.AggregateType, conflict.AggregateId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task ResolveConflictKeepServerAsync(Guid mutationId, DayBellServerSnapshot latestServerState, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(latestServerState);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var conflict = await ReadConflictAggregateAsync(connection, (SqliteTransaction)transaction, mutationId, cancellationToken);

        var supersede = connection.CreateCommand();
        supersede.Transaction = (SqliteTransaction)transaction;
        supersede.CommandText = "UPDATE mutation_outbox SET status='superseded', last_error=NULL WHERE aggregate_type=$type AND aggregate_id=$id AND status IN ('conflict','pending','retry','attempted');";
        supersede.Parameters.AddWithValue("$type", conflict.AggregateType);
        supersede.Parameters.AddWithValue("$id", conflict.AggregateId.ToString("D"));
        await supersede.ExecuteNonQueryAsync(cancellationToken);

        if (conflict.AggregateType == "meeting")
        {
            var item = latestServerState.Meetings.FirstOrDefault(x => x.Meeting.Id == conflict.AggregateId);
            if (item is null || item.DeletedAt is not null)
                await DeleteServerMeetingAsync(connection, (SqliteTransaction)transaction, conflict.AggregateId, cancellationToken);
            else
                await UpsertServerMeetingAsync(connection, (SqliteTransaction)transaction, item.Meeting, cancellationToken);
            if (item is not null)
                await SaveServerStateAsync(connection, (SqliteTransaction)transaction, "meeting", conflict.AggregateId, item.Revision, item.DeletedAt, cancellationToken);
            else
                await DeleteServerStateAsync(connection, (SqliteTransaction)transaction, "meeting", conflict.AggregateId, cancellationToken);
        }
        else if (conflict.AggregateType == "series")
        {
            var item = latestServerState.RecurrenceSeries.FirstOrDefault(x => x.Series.Id == conflict.AggregateId);
            if (item is null || item.DeletedAt is not null)
            {
                var children = connection.CreateCommand();
                children.Transaction = (SqliteTransaction)transaction;
                children.CommandText = "UPDATE mutation_outbox SET status='superseded', last_error=NULL WHERE aggregate_type='meeting' AND aggregate_id IN (SELECT id FROM meetings WHERE recurrence_series_id=$series) AND status IN ('conflict','pending','retry','attempted');";
                children.Parameters.AddWithValue("$series", conflict.AggregateId.ToString("D"));
                await children.ExecuteNonQueryAsync(cancellationToken);
                await DeleteServerSeriesAsync(connection, (SqliteTransaction)transaction, conflict.AggregateId, cancellationToken);
            }
            else
                await UpsertServerSeriesAsync(connection, (SqliteTransaction)transaction, item.Series, cancellationToken);
            if (item is not null)
                await SaveServerStateAsync(connection, (SqliteTransaction)transaction, "series", conflict.AggregateId, item.Revision, item.DeletedAt, cancellationToken);
            else
                await DeleteServerStateAsync(connection, (SqliteTransaction)transaction, "series", conflict.AggregateId, cancellationToken);
        }
        else throw new InvalidOperationException($"Unsupported conflict aggregate type: {conflict.AggregateType}");

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<(string AggregateType, Guid AggregateId)> ReadConflictAggregateAsync(
        SqliteConnection connection, SqliteTransaction transaction, Guid mutationId, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT aggregate_type,aggregate_id FROM mutation_outbox WHERE mutation_id=$id AND status='conflict';";
        command.Parameters.AddWithValue("$id", mutationId.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("This conflict is no longer active. Refresh the conflict list.");
        return (reader.GetString(0), Guid.Parse(reader.GetString(1)));
    }

    private static async Task<(string Operation, string PayloadJson, DateTimeOffset CreatedAt)> ReadLatestAggregateMutationAsync(
        SqliteConnection connection, SqliteTransaction transaction, string type, Guid id, CancellationToken cancellationToken)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT operation,payload_json,created_at FROM mutation_outbox WHERE aggregate_type=$type AND aggregate_id=$id AND status IN ('conflict','pending','retry','attempted') ORDER BY created_at DESC,sequence DESC LIMIT 1;";
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("No local mutation remains for this conflict.");
        return (reader.GetString(0), reader.GetString(1), DateTimeOffset.Parse(reader.GetString(2)));
    }

    private static (int? Revision, bool Deleted) FindServerRevision(DayBellServerSnapshot snapshot, string type, Guid id)
    {
        if (type == "meeting")
        {
            var item = snapshot.Meetings.FirstOrDefault(x => x.Meeting.Id == id);
            return item is null ? (null, false) : (item.Revision, item.DeletedAt is not null);
        }
        if (type == "series")
        {
            var item = snapshot.RecurrenceSeries.FirstOrDefault(x => x.Series.Id == id);
            return item is null ? (null, false) : (item.Revision, item.DeletedAt is not null);
        }
        throw new InvalidOperationException($"Unsupported conflict aggregate type: {type}");
    }

    private static DateTimeOffset? FindServerDeletedAt(DayBellServerSnapshot snapshot, string type, Guid id) =>
        type == "meeting"
            ? snapshot.Meetings.FirstOrDefault(x => x.Meeting.Id == id)?.DeletedAt
            : snapshot.RecurrenceSeries.FirstOrDefault(x => x.Series.Id == id)?.DeletedAt;

    public async Task<int?> GetServerRevisionAsync(string aggregateType, Guid aggregateId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT revision FROM server_aggregate_state WHERE aggregate_type=$type AND aggregate_id=$id;";
        command.Parameters.AddWithValue("$type", aggregateType);
        command.Parameters.AddWithValue("$id", aggregateId.ToString("D"));
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToInt32(value);
    }

    public async Task CompleteMutationAsync(Guid mutationId, int serverRevision, bool deleted = false, CancellationToken cancellationToken = default)
    {
        if (serverRevision < 1) throw new ArgumentOutOfRangeException(nameof(serverRevision));
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var lookup = connection.CreateCommand();
        lookup.Transaction = (SqliteTransaction)transaction;
        lookup.CommandText = "SELECT aggregate_type, aggregate_id FROM mutation_outbox WHERE mutation_id=$id;";
        lookup.Parameters.AddWithValue("$id", mutationId.ToString("D"));
        await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("Outbox mutation was not found.");
        var aggregateType = reader.GetString(0);
        var aggregateId = reader.GetString(1);
        await reader.DisposeAsync();

        var state = connection.CreateCommand();
        state.Transaction = (SqliteTransaction)transaction;
        state.CommandText = """
            INSERT INTO server_aggregate_state(aggregate_type, aggregate_id, revision, deleted_at)
            VALUES($type,$id,$revision,$deleted)
            ON CONFLICT(aggregate_type, aggregate_id) DO UPDATE SET revision=excluded.revision, deleted_at=excluded.deleted_at;
            """;
        state.Parameters.AddWithValue("$type", aggregateType);
        state.Parameters.AddWithValue("$id", aggregateId);
        state.Parameters.AddWithValue("$revision", serverRevision);
        state.Parameters.AddWithValue("$deleted", deleted ? DateTimeOffset.UtcNow.ToString("O") : DBNull.Value);
        await state.ExecuteNonQueryAsync(cancellationToken);

        var committed = connection.CreateCommand();
        committed.Transaction = (SqliteTransaction)transaction;
        committed.CommandText = "UPDATE mutation_outbox SET status='committed', last_error=NULL, conflict_detail=NULL WHERE mutation_id=$id;";
        committed.Parameters.AddWithValue("$id", mutationId.ToString("D"));
        await committed.ExecuteNonQueryAsync(cancellationToken);

        var next = connection.CreateCommand();
        next.Transaction = (SqliteTransaction)transaction;
        next.CommandText = """
            UPDATE mutation_outbox SET expected_revision=$revision
            WHERE sequence=(
                SELECT MIN(sequence) FROM mutation_outbox
                WHERE aggregate_type=$type AND aggregate_id=$aggregate
                  AND status IN ('pending','retry')
            );
            """;
        next.Parameters.AddWithValue("$revision", serverRevision);
        next.Parameters.AddWithValue("$type", aggregateType);
        next.Parameters.AddWithValue("$aggregate", aggregateId);
        await next.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task MarkMutationConflictAsync(Guid mutationId, string detail, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "UPDATE mutation_outbox SET status='conflict', conflict_detail=$detail, last_error=$detail WHERE mutation_id=$id;";
        command.Parameters.AddWithValue("$id", mutationId.ToString("D"));
        command.Parameters.AddWithValue("$detail", detail);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<bool> HasPendingMutationAsync(
        string aggregateType, Guid aggregateId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM mutation_outbox
                WHERE aggregate_type=$type AND aggregate_id=$id
                  AND status IN ('pending','retry','attempted')
            );
            """;
        command.Parameters.AddWithValue("$type", aggregateType);
        command.Parameters.AddWithValue("$id", aggregateId.ToString("D"));
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    public async Task<bool> HasConflictedMutationAsync(string aggregateType, Guid aggregateId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM mutation_outbox WHERE aggregate_type=$type AND aggregate_id=$id AND status='conflict');";
        command.Parameters.AddWithValue("$type", aggregateType);
        command.Parameters.AddWithValue("$id", aggregateId.ToString("D"));
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken)) != 0;
    }

    public async Task MarkMutationAttemptedAsync(Guid mutationId, int? expectedRevision, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var lookup = connection.CreateCommand();
        lookup.Transaction = (SqliteTransaction)transaction;
        lookup.CommandText = "SELECT payload_json,created_at,attempt_count FROM mutation_outbox WHERE mutation_id=$id AND status IN ('pending','retry','attempted');";
        lookup.Parameters.AddWithValue("$id", mutationId.ToString("D"));
        await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        var payload = reader.GetString(0);
        var createdAt = DateTimeOffset.Parse(reader.GetString(1));
        var attemptCount = reader.GetInt32(2);
        await reader.DisposeAsync();
        if (attemptCount == 0)
        {
            var json = JsonNode.Parse(payload) as JsonObject
                ?? throw new InvalidOperationException("The outbox mutation payload is not a JSON object.");
            json["updated_at"] ??= createdAt.ToUniversalTime().ToString("O");
            payload = json.ToJsonString();
        }

        var update = connection.CreateCommand();
        update.Transaction = (SqliteTransaction)transaction;
        update.CommandText = """
            UPDATE mutation_outbox SET
                payload_json=$payload,
                status='attempted',
                attempt_count=attempt_count+1,
                last_error=NULL,
                expected_revision=COALESCE(expected_revision,$revision)
            WHERE mutation_id=$id AND status IN ('pending','retry','attempted');
            """;
        update.Parameters.AddWithValue("$id", mutationId.ToString("D"));
        update.Parameters.AddWithValue("$payload", payload);
        update.Parameters.AddWithValue("$revision", (object?)expectedRevision ?? DBNull.Value);
        await update.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public Task MarkMutationCommittedAsync(Guid mutationId, CancellationToken cancellationToken = default) =>
        UpdateOutboxAsync(mutationId, "UPDATE mutation_outbox SET status='committed', last_error=NULL WHERE mutation_id=$id;", null, cancellationToken);

    public Task RecordMutationFailureAsync(Guid mutationId, string error, CancellationToken cancellationToken = default) =>
        UpdateOutboxAsync(mutationId, "UPDATE mutation_outbox SET status='retry', last_error=$error WHERE mutation_id=$id AND status<>'conflict';", error, cancellationToken);

    public Task MarkMutationFailedAsync(Guid mutationId, string error, CancellationToken cancellationToken = default) =>
        UpdateOutboxAsync(mutationId, "UPDATE mutation_outbox SET status='failed', last_error=$error WHERE mutation_id=$id;", error, cancellationToken);

    private async Task UpdateOutboxAsync(Guid mutationId, string sql, string? error, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$id", mutationId.ToString("D"));
        if (error is not null) command.Parameters.AddWithValue("$error", error);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task EnqueueAsync(SqliteConnection connection, SqliteTransaction transaction, string type, Guid id, string operation, string payload, CancellationToken cancellationToken)
    {
        var createdAt = DateTimeOffset.UtcNow;
        var json = JsonNode.Parse(payload) as JsonObject
            ?? throw new InvalidOperationException("The outbox mutation payload is not a JSON object.");
        json["updated_at"] ??= createdAt.ToUniversalTime().ToString("O");
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO mutation_outbox (mutation_id, aggregate_type, aggregate_id, operation, payload_json, status, created_at) VALUES ($mutation,$type,$id,$operation,$payload,'pending',$created);";
        command.Parameters.AddWithValue("$mutation", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        command.Parameters.AddWithValue("$operation", operation);
        command.Parameters.AddWithValue("$payload", json.ToJsonString());
        command.Parameters.AddWithValue("$created", createdAt.ToUniversalTime().ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static Meeting ReadMeeting(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        MeetingAt = DateTimeOffset.Parse(reader.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind),
        Title = reader.GetString(2),
        Source = reader.GetString(3),
        Description = reader.GetString(4),
        LeadMinutes = reader.GetInt32(5),
        Cancelled = reader.GetInt32(6) != 0,
        Completed = reader.GetInt32(7) != 0,
        SnoozeUntil = reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8), null, System.Globalization.DateTimeStyles.RoundtripKind),
        SnoozeCount = reader.GetInt32(9),
        RecurrenceSeriesId = reader.IsDBNull(10) ? null : Guid.Parse(reader.GetString(10)),
        OccurrenceDate = reader.IsDBNull(11) ? null : DateOnly.Parse(reader.GetString(11)),
        IsRecurrenceException = reader.GetInt32(12) != 0,
        MeetingTypeId = reader.IsDBNull(13) ? null : Guid.Parse(reader.GetString(13)),
        RetainMedia = reader.GetInt32(14) != 0
    };

    private static WeeklyRecurrence ReadRecurrence(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        Title = reader.GetString(1),
        Source = reader.GetString(2),
        Description = reader.GetString(3),
        LeadMinutes = reader.GetInt32(4),
        DaysOfWeekMask = reader.GetInt32(5),
        LocalTimeMinutes = reader.GetInt32(6),
        TimeZoneId = reader.GetString(7),
        StartDate = DateOnly.Parse(reader.GetString(8)),
        EndDate = reader.IsDBNull(9) ? null : DateOnly.Parse(reader.GetString(9)),
        IsActive = reader.GetInt32(10) != 0,
        WeekdayTimes = reader.IsDBNull(11)
            ? new Dictionary<DayOfWeek, int>()
            : JsonSerializer.Deserialize<Dictionary<DayOfWeek, int>>(reader.GetString(11)) ?? new Dictionary<DayOfWeek, int>(),
        MeetingTypeId = reader.IsDBNull(12) ? null : Guid.Parse(reader.GetString(12))
    };
}
