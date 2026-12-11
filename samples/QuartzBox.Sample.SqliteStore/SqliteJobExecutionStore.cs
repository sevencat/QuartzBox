namespace QuartzBox.Sample.SqliteStore;

using System.Data;

using Microsoft.Data.Sqlite;

using QuartzBox;

/// <summary>
/// 用 SQLite 实现 <see cref="IJobExecutionStore"/> 的参考实现。
/// </summary>
/// <remarks>
/// <para>
/// 这个类的用途是证明「外部数据库只需实现三个方法」：Dashboard、监听器、统计都不需要改。
/// 换成 SQL Server / PostgreSQL / MySQL 时把 SQL 与参数占位符换掉即可，思路完全一致。
/// </para>
/// <para>
/// 两个要点：
/// <list type="bullet">
///   <item><see cref="SaveAsync"/> 必须是 <b>upsert</b>：同一次 firing 先写 Running、再写终态，
///   主键相同（Quartz 的 FireInstanceId），后写覆盖前写。</item>
///   <item>时间统一按 UTC 存（ISO 8601 文本），读出时保持 <see cref="DateTimeOffset"/> 的偏移为零。</item>
/// </list>
/// </para>
/// </remarks>
public sealed class SqliteJobExecutionStore : IJobExecutionStore, IJobExecutionStatisticsStore, IJobExecutionRetentionStore
{
    private readonly string connectionString;

    /// <summary>创建实例并确保表结构存在。</summary>
    /// <param name="connectionString">SQLite 连接串，例如 <c>Data Source=quartzbox.db</c>。</param>
    public SqliteJobExecutionStore(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        this.connectionString = connectionString;
        EnsureSchema();
    }

    /// <inheritdoc />
    public async ValueTask SaveAsync(JobExecutionRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        // upsert：主键是 Id（FireInstanceId），Running → 终态两次写入落到同一行。
        command.CommandText = """
            INSERT INTO job_executions (
                id, scheduler_name, instance_id, job_name, job_group, job_type,
                trigger_name, trigger_group, trigger_type,
                scheduled_fire_time_utc, fire_time_utc, started_at_utc, finished_at_utc,
                duration_ms, status, recovering, refire_count,
                result, exception_type, exception_message, exception_stack_trace, job_data_map)
            VALUES (
                $id, $schedulerName, $instanceId, $jobName, $jobGroup, $jobType,
                $triggerName, $triggerGroup, $triggerType,
                $scheduledFireTime, $fireTime, $startedAt, $finishedAt,
                $durationMs, $status, $recovering, $refireCount,
                $result, $exceptionType, $exceptionMessage, $exceptionStackTrace, $jobDataMap)
            ON CONFLICT(id) DO UPDATE SET
                scheduler_name = excluded.scheduler_name,
                instance_id = excluded.instance_id,
                job_name = excluded.job_name,
                job_group = excluded.job_group,
                job_type = excluded.job_type,
                trigger_name = excluded.trigger_name,
                trigger_group = excluded.trigger_group,
                trigger_type = excluded.trigger_type,
                scheduled_fire_time_utc = excluded.scheduled_fire_time_utc,
                fire_time_utc = excluded.fire_time_utc,
                started_at_utc = excluded.started_at_utc,
                finished_at_utc = excluded.finished_at_utc,
                duration_ms = excluded.duration_ms,
                status = excluded.status,
                recovering = excluded.recovering,
                refire_count = excluded.refire_count,
                result = excluded.result,
                exception_type = excluded.exception_type,
                exception_message = excluded.exception_message,
                exception_stack_trace = excluded.exception_stack_trace,
                job_data_map = excluded.job_data_map;
            """;

        command.Parameters.AddWithValue("$id", record.Id);
        command.Parameters.AddWithValue("$schedulerName", (object?) record.SchedulerName ?? DBNull.Value);
        command.Parameters.AddWithValue("$instanceId", (object?) record.InstanceId ?? DBNull.Value);
        command.Parameters.AddWithValue("$jobName", record.JobName);
        command.Parameters.AddWithValue("$jobGroup", record.JobGroup);
        command.Parameters.AddWithValue("$jobType", (object?) record.JobType ?? DBNull.Value);
        command.Parameters.AddWithValue("$triggerName", (object?) record.TriggerName ?? DBNull.Value);
        command.Parameters.AddWithValue("$triggerGroup", (object?) record.TriggerGroup ?? DBNull.Value);
        command.Parameters.AddWithValue("$triggerType", (object?) record.TriggerType ?? DBNull.Value);
        command.Parameters.AddWithValue("$scheduledFireTime", ToDb(record.ScheduledFireTimeUtc));
        command.Parameters.AddWithValue("$fireTime", ToDb(record.FireTimeUtc));
        command.Parameters.AddWithValue("$startedAt", ToDb(record.StartedAtUtc));
        command.Parameters.AddWithValue("$finishedAt", ToDb(record.FinishedAtUtc));
        command.Parameters.AddWithValue("$durationMs", (object?) record.Duration?.TotalMilliseconds ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", record.Status.ToString());
        command.Parameters.AddWithValue("$recovering", record.Recovering ? 1 : 0);
        command.Parameters.AddWithValue("$refireCount", record.RefireCount);
        command.Parameters.AddWithValue("$result", (object?) record.Result ?? DBNull.Value);
        command.Parameters.AddWithValue("$exceptionType", (object?) record.ExceptionType ?? DBNull.Value);
        command.Parameters.AddWithValue("$exceptionMessage", (object?) record.ExceptionMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$exceptionStackTrace", (object?) record.ExceptionStackTrace ?? DBNull.Value);

        // JobDataMap 一列存 JSON：用库自带的 JobExecutionJson 配置，保证与 API 输出同形。
        command.Parameters.AddWithValue(
            "$jobDataMap",
            record.JobDataMap is null
                ? DBNull.Value
                : System.Text.Json.JsonSerializer.Serialize(record.JobDataMap, JobExecutionJson.Options));

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<JobExecutionRecord?> FindAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        command.CommandText = "SELECT * FROM job_executions WHERE id = $id LIMIT 1;";
        command.Parameters.AddWithValue("$id", id);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? Read(reader) : null;
    }

    /// <inheritdoc />
    public async ValueTask<PagedResult<JobExecutionRecord>> QueryAsync(
        JobExecutionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (page, pageSize) = query.Normalize();
        var (where, parameters) = BuildFilter(query);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = $"SELECT COUNT(*) FROM job_executions{where};";
        Bind(countCommand, parameters);

        var total = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT * FROM job_executions{where}
            ORDER BY started_at_utc {(query.OldestFirst ? "ASC" : "DESC")}
            LIMIT $take OFFSET $skip;
            """;

        Bind(command, parameters);
        command.Parameters.AddWithValue("$take", pageSize);
        command.Parameters.AddWithValue("$skip", (page - 1) * pageSize);

        var items = new List<JobExecutionRecord>(pageSize);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(Read(reader));
        }

        return new PagedResult<JobExecutionRecord>(items, total, page, pageSize);
    }

    /// <inheritdoc />
    public async ValueTask<JobExecutionStatistics> GetStatisticsAsync(
        JobExecutionQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var (where, parameters) = BuildFilter(query);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        // 一次查询拿到计数与最近时间；耗时分布单独取（要算 P95，SQL 里做不划算）。
        command.CommandText = $"""
            SELECT
                COUNT(*) AS total,
                SUM(CASE WHEN status = 'Succeeded' THEN 1 ELSE 0 END) AS succeeded,
                SUM(CASE WHEN status = 'Failed' THEN 1 ELSE 0 END) AS failed,
                SUM(CASE WHEN status = 'Cancelled' THEN 1 ELSE 0 END) AS cancelled,
                SUM(CASE WHEN status = 'Running' THEN 1 ELSE 0 END) AS running,
                MAX(CASE WHEN status = 'Succeeded' THEN finished_at_utc END) AS last_succeeded,
                MAX(CASE WHEN status = 'Failed' THEN finished_at_utc END) AS last_failed
            FROM job_executions{where};
            """;

        Bind(command, parameters);

        int total = 0, succeeded = 0, failed = 0, cancelled = 0, running = 0;
        DateTimeOffset? lastSucceeded = null;
        DateTimeOffset? lastFailed = null;

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                total = reader.GetInt32(0);
                succeeded = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                failed = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                cancelled = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
                running = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);
                lastSucceeded = reader.IsDBNull(5) ? null : ParseTimestamp(reader.GetString(5));
                lastFailed = reader.IsDBNull(6) ? null : ParseTimestamp(reader.GetString(6));
            }
        }

        var durations = new List<double>();

        await using (var durationCommand = connection.CreateCommand())
        {
            durationCommand.CommandText = $"SELECT duration_ms FROM job_executions{where} AND duration_ms IS NOT NULL;";
            Bind(durationCommand, parameters);

            await using var reader = await durationCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                durations.Add(reader.GetDouble(0));
            }
        }

        TimeSpan? average = null;
        TimeSpan? p95 = null;

        if (durations.Count > 0)
        {
            durations.Sort();
            average = TimeSpan.FromMilliseconds(durations.Average());
            var index = Math.Clamp((int) Math.Ceiling(0.95 * durations.Count) - 1, 0, durations.Count - 1);
            p95 = TimeSpan.FromMilliseconds(durations[index]);
        }

        return new JobExecutionStatistics(
            total,
            succeeded,
            failed,
            cancelled,
            running,
            average,
            p95,
            lastSucceeded,
            lastFailed,
            await CountConsecutiveFailuresAsync(connection, query, cancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async ValueTask<int> DeleteOlderThanAsync(DateTimeOffset olderThanUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        command.CommandText = "DELETE FROM job_executions WHERE started_at_utc < $cutoff;";
        command.Parameters.AddWithValue("$cutoff", ToDb(olderThanUtc));

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> CountConsecutiveFailuresAsync(
        SqliteConnection connection,
        JobExecutionQuery query,
        CancellationToken cancellationToken)
    {
        var (where, parameters) = BuildFilter(query);

        await using var command = connection.CreateCommand();

        // 按时间倒序取状态，遇到第一个非失败（且非运行中）就停。
        command.CommandText = $"""
            SELECT status FROM job_executions{where}
            ORDER BY started_at_utc DESC
            LIMIT 100;
            """;

        Bind(command, parameters);

        var consecutive = 0;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var status = reader.GetString(0);

            if (status == nameof(JobExecutionStatus.Failed))
            {
                consecutive++;
                continue;
            }

            if (status == nameof(JobExecutionStatus.Running))
            {
                continue;
            }

            break;
        }

        return consecutive;
    }

    private static (string Where, Dictionary<string, object?> Parameters) BuildFilter(JobExecutionQuery query)
    {
        var clauses = new List<string>();
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);

        if (!string.IsNullOrEmpty(query.JobName))
        {
            clauses.Add("job_name = $jobName");
            parameters["$jobName"] = query.JobName;
        }

        if (!string.IsNullOrEmpty(query.JobGroup))
        {
            clauses.Add("job_group = $jobGroup");
            parameters["$jobGroup"] = query.JobGroup;
        }

        if (!string.IsNullOrEmpty(query.Text))
        {
            clauses.Add("(job_name LIKE $text OR job_group LIKE $text OR job_type LIKE $text)");
            parameters["$text"] = $"%{query.Text}%";
        }

        if (query.Statuses is { Count: > 0 })
        {
            var names = query.Statuses.Select(static item => $"'{item}'").ToArray();
            clauses.Add($"status IN ({string.Join(", ", names)})");
        }

        if (query.OnlyFailed)
        {
            clauses.Add("status IN ('Failed', 'Cancelled')");
        }

        if (query.FromUtc is { } from)
        {
            clauses.Add("started_at_utc >= $from");
            parameters["$from"] = ToDb(from);
        }

        if (query.ToUtc is { } to)
        {
            clauses.Add("started_at_utc <= $to");
            parameters["$to"] = ToDb(to);
        }

        // 调用方总会追加条件时（例如统计里的 duration_ms IS NOT NULL），这里统一用 AND 连接。
        return (clauses.Count == 0 ? string.Empty : $" WHERE {string.Join(" AND ", clauses)}", parameters);
    }

    private static void Bind(SqliteCommand command, Dictionary<string, object?> parameters)
    {
        foreach (var pair in parameters)
        {
            command.Parameters.AddWithValue(pair.Key, pair.Value ?? DBNull.Value);
        }
    }

    private static JobExecutionRecord Read(SqliteDataReader reader)
    {
        return new JobExecutionRecord
        {
            Id = reader.GetString(reader.GetOrdinal("id")),
            SchedulerName = GetString(reader, "scheduler_name"),
            InstanceId = GetString(reader, "instance_id"),
            JobName = reader.GetString(reader.GetOrdinal("job_name")),
            JobGroup = reader.GetString(reader.GetOrdinal("job_group")),
            JobType = GetString(reader, "job_type"),
            TriggerName = GetString(reader, "trigger_name"),
            TriggerGroup = GetString(reader, "trigger_group"),
            TriggerType = GetString(reader, "trigger_type"),
            ScheduledFireTimeUtc = GetTimestamp(reader, "scheduled_fire_time_utc"),
            FireTimeUtc = GetTimestamp(reader, "fire_time_utc"),
            StartedAtUtc = GetTimestamp(reader, "started_at_utc") ?? DateTimeOffset.UnixEpoch,
            FinishedAtUtc = GetTimestamp(reader, "finished_at_utc"),
            Duration = GetDouble(reader, "duration_ms") is { } ms ? TimeSpan.FromMilliseconds(ms) : null,
            Status = Enum.TryParse<JobExecutionStatus>(GetString(reader, "status"), out var status)
                ? status
                : JobExecutionStatus.Running,
            Recovering = reader.GetInt32(reader.GetOrdinal("recovering")) != 0,
            RefireCount = reader.GetInt32(reader.GetOrdinal("refire_count")),
            Result = GetString(reader, "result"),
            ExceptionType = GetString(reader, "exception_type"),
            ExceptionMessage = GetString(reader, "exception_message"),
            ExceptionStackTrace = GetString(reader, "exception_stack_trace"),
            JobDataMap = GetString(reader, "job_data_map") is { } json
                ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json, JobExecutionJson.Options)
                : null,
        };
    }

    private static string? GetString(SqliteDataReader reader, string column)
    {
        var index = reader.GetOrdinal(column);
        return reader.IsDBNull(index) ? null : reader.GetString(index);
    }

    private static double? GetDouble(SqliteDataReader reader, string column)
    {
        var index = reader.GetOrdinal(column);
        return reader.IsDBNull(index) ? null : reader.GetDouble(index);
    }

    private static DateTimeOffset? GetTimestamp(SqliteDataReader reader, string column) =>
        GetString(reader, column) is { } text ? ParseTimestamp(text) : null;

    /// <summary>
    /// 转成 SQLite 参数值。注意必须返回 <see cref="DBNull.Value"/> 而不是 null：
    /// <c>AddWithValue(name, null)</c> 会抛 "Value must be set."。
    /// </summary>
    private static object ToDb(DateTimeOffset? value) =>
        value is null ? DBNull.Value : value.Value.ToUniversalTime().ToString("O");

    private static DateTimeOffset? ParseTimestamp(string text) =>
        DateTimeOffset.TryParse(text, out var parsed) ? parsed.ToUniversalTime() : null;

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        // WAL 让「监听器写 + Dashboard 读」并发时不互相阻塞。
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return connection;
    }

    private void EnsureSchema()
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS job_executions (
                id TEXT PRIMARY KEY,
                scheduler_name TEXT NULL,
                instance_id TEXT NULL,
                job_name TEXT NOT NULL,
                job_group TEXT NOT NULL,
                job_type TEXT NULL,
                trigger_name TEXT NULL,
                trigger_group TEXT NULL,
                trigger_type TEXT NULL,
                scheduled_fire_time_utc TEXT NULL,
                fire_time_utc TEXT NULL,
                started_at_utc TEXT NOT NULL,
                finished_at_utc TEXT NULL,
                duration_ms REAL NULL,
                status TEXT NOT NULL,
                recovering INTEGER NOT NULL DEFAULT 0,
                refire_count INTEGER NOT NULL DEFAULT 0,
                result TEXT NULL,
                exception_type TEXT NULL,
                exception_message TEXT NULL,
                exception_stack_trace TEXT NULL,
                job_data_map TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_job_executions_started ON job_executions (started_at_utc DESC);
            CREATE INDEX IF NOT EXISTS ix_job_executions_job ON job_executions (job_group, job_name, started_at_utc DESC);
            CREATE INDEX IF NOT EXISTS ix_job_executions_status ON job_executions (status, started_at_utc DESC);
            """;

        command.ExecuteNonQuery();
    }
}
