using System.Data;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Monitoring.SqlCollector.Sql;

public enum SqlCollectorWriteFailureKind
{
    None,
    Transient,
    Authentication,
    Permanent,
    /// <summary>环境/权限/版本问题（229/208/2812/18456/51160-51169 等）：隔离出队避免头阻塞，保留批次文件，高优先级告警（总 PRD v2 10.5）。</summary>
    BlockedConfiguration
}

public readonly record struct SqlCollectorWriteResult(
    bool Delivered,
    SqlCollectorWriteFailureKind FailureKind = SqlCollectorWriteFailureKind.None,
    string? Detail = null)
{
    public static SqlCollectorWriteResult Success() => new(true);
    public static SqlCollectorWriteResult Failure(SqlCollectorWriteFailureKind kind, string? detail = null)
        => new(false, kind, detail);
}

/// <summary>SqlCollector 数据面抽象；实现必须按批写入，禁止逐行数据库调用。</summary>
public interface ISqlCollectorBatchWriter
{
    Task<SqlCollectorWriteResult> WriteAsync(string batchJson, CancellationToken ct = default);
}

/// <summary>
/// SqlCollector 的生产数据面：一次 RPC 使用 10 个 TVP 把整轮指标直接写入 Monitoring DB。
/// 写入身份由 SQL ORIGINAL_LOGIN() 绑定到唯一 server_node，payload 中的 sqlServerId 不参与授权。
/// </summary>
public sealed class SqlCollectorStoredProcedureWriter : ISqlCollectorBatchWriter
{
    internal const string ProcedureName = "ingest.usp_ingest_sql_collector_batch_v1";

    private readonly string _connectionString;
    private readonly string _expectedCollectorId;
    private readonly int _commandTimeoutSeconds;
    private readonly int _maxAttempts;
    private readonly Action<string>? _log;

    public SqlCollectorStoredProcedureWriter(
        string connectionString,
        string expectedCollectorId,
        int commandTimeoutSeconds = 120,
        int maxAttempts = 3,
        bool requireSecureTransport = true,
        bool requireIntegratedSecurity = true,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("SqlCollector:MonitoringConnectionString 不能为空");
        if (string.IsNullOrWhiteSpace(expectedCollectorId))
            throw new InvalidOperationException("SqlCollector:CollectorId 不能为空");

        var builder = new SqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = "SharePointMonitoring.SqlCollector.Writer"
        };
        if (requireIntegratedSecurity && !builder.IntegratedSecurity)
            throw new InvalidOperationException("生产 SQL 指标入库必须使用 Windows 集成认证");
        if (requireSecureTransport && IsEncryptionDisabled(builder))
            throw new InvalidOperationException("生产 SQL 指标入库必须启用 Encrypt=True（或 Mandatory/Strict）");
        _connectionString = builder.ConnectionString;
        _expectedCollectorId = expectedCollectorId.Trim();
        _commandTimeoutSeconds = Math.Max(5, commandTimeoutSeconds);
        _maxAttempts = Math.Max(1, maxAttempts);
        _log = log;
    }

    public async Task<SqlCollectorWriteResult> WriteAsync(string batchJson, CancellationToken ct = default)
    {
        SqlCollectorIngestBatch batch;
        try
        {
            batch = SqlCollectorIngestBatch.Parse(batchJson);
            if (!string.Equals(batch.CollectorId, _expectedCollectorId, StringComparison.OrdinalIgnoreCase))
                return SqlCollectorWriteResult.Failure(
                    SqlCollectorWriteFailureKind.Permanent,
                    $"批次 CollectorId={batch.CollectorId} 与本服务授权 CollectorId={_expectedCollectorId} 不一致");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException or OverflowException)
        {
            return SqlCollectorWriteResult.Failure(SqlCollectorWriteFailureKind.Permanent, ex.Message);
        }

        var last = SqlCollectorWriteResult.Failure(SqlCollectorWriteFailureKind.Transient);
        for (var attempt = 1; attempt <= _maxAttempts; attempt++)
        {
            try
            {
                await using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync(ct).ConfigureAwait(false);
                if (batch.HasMainRows)
                {
                    await using var command = new SqlCommand(ProcedureName, connection)
                    {
                        CommandType = CommandType.StoredProcedure,
                        CommandTimeout = _commandTimeoutSeconds
                    };
                    command.Parameters.Add("@batch_id", SqlDbType.NVarChar, 100).Value = batch.BatchId;
                    command.Parameters.Add("@collector_id", SqlDbType.NVarChar, 100).Value = batch.CollectorId;
                    AddTvp(command, "@connections", "ingest.SqlConnectionV1", batch.Connections);
                    AddTvp(command, "@requests", "ingest.SqlRequestV1", batch.Requests);
                    AddTvp(command, "@waits", "ingest.SqlWaitV1", batch.Waits);
                    AddTvp(command, "@file_io", "ingest.SqlFileIoV1", batch.FileIo);
                    AddTvp(command, "@deadlocks", "ingest.SqlDeadlockV1", batch.Deadlocks);
                    AddTvp(command, "@tempdb", "ingest.SqlTempDbV1", batch.TempDb);
                    AddTvp(command, "@backups", "ingest.SqlBackupV1", batch.Backups);
                    AddTvp(command, "@top_queries", "ingest.SqlTopQueryV1", batch.TopQueries);
                    AddTvp(command, "@index_health", "ingest.SqlIndexHealthV1", batch.IndexHealth);
                    AddTvp(command, "@ag_replicas", "ingest.SqlAgReplicaV1", batch.AgReplicas);
                    // 现场缺陷（2026-09-23）：解析端把 sql_database_log 收进 batch.DatabaseLogs，
                    // 这里却漏传了 @database_logs，导致日志使用率被静默丢弃。
                    AddTvp(command, "@database_logs", "ingest.SqlDatabaseLogV1", batch.DatabaseLogs);
                    await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
                if (batch.SqlPerf.Rows.Count > 0)
                    await ExecuteSqlPerfAsync(connection, batch, ct).ConfigureAwait(false);
                if (!batch.HasMainRows && batch.SqlPerf.Rows.Count == 0)
                    return SqlCollectorWriteResult.Failure(SqlCollectorWriteFailureKind.Permanent, "SQL 批次没有可写入的指标");
                return SqlCollectorWriteResult.Success();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return SqlCollectorWriteResult.Failure(SqlCollectorWriteFailureKind.Transient, "SQL 指标入库已取消");
            }
            catch (SqlException ex)
            {
                var kind = Classify(ex);
                last = SqlCollectorWriteResult.Failure(kind, $"SQL {ex.Number}: {ex.Message}");
                // 必须带上 ex.Message：现场只看到"错误 2601"时无法判断是哪个唯一索引，
                // 排障只能靠猜测（2026-09-22 实际为此多绕了一大圈）。
                _log?.Invoke($"SQL 指标批量入库失败（第 {attempt}/{_maxAttempts} 次，{kind}，错误 {ex.Number}）：{ex.Message}");
                if (kind != SqlCollectorWriteFailureKind.Transient) return last;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                last = SqlCollectorWriteResult.Failure(SqlCollectorWriteFailureKind.Transient, ex.Message);
                _log?.Invoke($"SQL 指标批量入库异常（第 {attempt}/{_maxAttempts} 次）：{ex.Message}");
            }

            if (attempt < _maxAttempts)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    return SqlCollectorWriteResult.Failure(SqlCollectorWriteFailureKind.Transient, "SQL 重试等待已取消");
                }
            }
        }

        return last;
    }

    private static void AddTvp(SqlCommand command, string parameterName, string typeName, DataTable value)
    {
        var parameter = command.Parameters.Add(parameterName, SqlDbType.Structured);
        parameter.TypeName = typeName;
        parameter.Value = value;
    }

    private static async Task ExecuteSqlPerfAsync(
        SqlConnection connection, SqlCollectorIngestBatch batch, CancellationToken ct)
    {
        await using var command = new SqlCommand("ingest.usp_ingest_sql_perf_v1", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 120
        };
        command.Parameters.Add("@batch_id", SqlDbType.NVarChar, 100).Value = batch.BatchId;
        command.Parameters.Add("@collector_id", SqlDbType.NVarChar, 100).Value = batch.CollectorId;
        AddTvp(command, "@sql_perf", "ingest.SqlPerfV1", batch.SqlPerf);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static bool IsEncryptionDisabled(SqlConnectionStringBuilder builder)
    {
        var value = Convert.ToString(builder["Encrypt"], CultureInfo.InvariantCulture) ?? string.Empty;
        return value.Equals("False", StringComparison.OrdinalIgnoreCase)
               || value.Equals("Optional", StringComparison.OrdinalIgnoreCase)
               || value.Equals("No", StringComparison.OrdinalIgnoreCase);
    }

    internal static SqlCollectorWriteFailureKind Classify(SqlException ex)
    {
        // 环境/权限/版本问题（登录、对象、存储过程不存在、主体绑定）：BlockedConfiguration，隔离出队+高优先级告警（R2）。
        if (ex.Number is 18456 or 4060 or 229 or 916 or 208 or 2812 || ex.Number is >= 51160 and <= 51169)
            return SqlCollectorWriteFailureKind.BlockedConfiguration;
        if (ex.Number is >= 51170 and <= 51179)
            return SqlCollectorWriteFailureKind.Permanent;
        // 唯一键冲突（2601 唯一索引 / 2627 唯一约束）：重放同一批次永远还是冲突，
        // 按 Transient 处理会让补传队列**永久卡在队头**（现场 2026-08-06 起 25 批积压、
        // 事件日志每轮一条 2601）。批次已幂等（见 sql\44），这里再兜一层：判永久并隔离该批，
        // 队列继续前进，坏批次文件留在 spool\quarantine 可人工回放。
        if (ex.Number is 2601 or 2627)
            return SqlCollectorWriteFailureKind.Permanent;
        return SqlCollectorWriteFailureKind.Transient;
    }
}

/// <summary>把稳定批次 JSON 转成 TVP 内存行集；转换过程不会访问数据库。</summary>
public sealed class SqlCollectorIngestBatch
{
    private SqlCollectorIngestBatch(string batchId, string collectorId)
    {
        BatchId = batchId;
        CollectorId = collectorId;
        Connections = NewTable(
            ("collect_time", typeof(DateTime)), ("database_name", typeof(string)), ("host_name", typeof(string)),
            ("login_name", typeof(string)), ("program_name", typeof(string)), ("status", typeof(string)),
            ("connection_count", typeof(int)));
        Requests = NewTable(
            ("collect_time", typeof(DateTime)), ("database_name", typeof(string)), ("active_requests", typeof(int)),
            ("blocked_sessions", typeof(int)), ("max_blocking_seconds", typeof(int)), ("total_cpu_ms", typeof(long)),
            ("total_elapsed_ms", typeof(long)), ("total_reads", typeof(long)), ("total_writes", typeof(long)));
        Waits = NewTable(
            ("bucket_start", typeof(DateTime)), ("wait_type", typeof(string)), ("waiting_tasks_delta", typeof(long)),
            ("wait_time_ms_delta", typeof(long)), ("signal_wait_time_ms_delta", typeof(long)));
        FileIo = NewTable(
            ("collect_time", typeof(DateTime)), ("database_name", typeof(string)), ("file_type", typeof(string)),
            ("physical_name", typeof(string)), ("read_latency_ms", typeof(decimal)),
            ("write_latency_ms", typeof(decimal)), ("size_on_disk_bytes", typeof(long)));
        Deadlocks = NewTable(
            ("event_time", typeof(DateTime)), ("database_name", typeof(string)), ("victim_process", typeof(int)),
            ("application", typeof(string)), ("host_name", typeof(string)), ("input_buffer", typeof(string)));
        TempDb = NewTable(
            ("collect_time", typeof(DateTime)), ("total_size_bytes", typeof(long)), ("used_bytes", typeof(long)),
            ("version_store_bytes", typeof(long)), ("user_objects_bytes", typeof(long)),
            ("internal_objects_bytes", typeof(long)), ("used_percent", typeof(decimal)));
        Backups = NewTable(
            ("database_name", typeof(string)), ("backup_set_id", typeof(long)), ("backup_start", typeof(DateTime)), ("backup_finish", typeof(DateTime)),
            ("duration_minutes", typeof(int)), ("type", typeof(string)), ("backup_size", typeof(long)),
            ("compressed_size", typeof(long)));
        TopQueries = NewTable(
            ("collect_time", typeof(DateTime)), ("query_hash", typeof(string)), ("database_name", typeof(string)),
            ("execution_count", typeof(long)), ("total_worker_time_ms", typeof(long)),
            ("total_elapsed_time_ms", typeof(long)), ("total_logical_reads", typeof(long)),
            ("total_logical_writes", typeof(long)), ("avg_worker_time_ms", typeof(long)),
            ("avg_elapsed_time_ms", typeof(long)), ("sql_text", typeof(string)), ("query_plan_xml", typeof(string)));
        IndexHealth = NewTable(
            ("collect_time", typeof(DateTime)), ("database_name", typeof(string)), ("kind", typeof(string)),
            ("object_name", typeof(string)), ("index_name", typeof(string)), ("metric", typeof(decimal)),
            ("detail", typeof(string)));
        AgReplicas = NewTable(
            ("collect_time", typeof(DateTime)), ("ag_name", typeof(string)), ("replica_server", typeof(string)),
            ("database_name", typeof(string)), ("role", typeof(string)), ("synchronization_state", typeof(string)),
            ("synchronization_health", typeof(string)), ("send_queue_kb", typeof(long)),
            ("redo_queue_kb", typeof(long)), ("estimated_data_loss_seconds", typeof(int)));
        DatabaseLogs = NewTable(
            ("collect_time", typeof(DateTime)), ("database_name", typeof(string)),
            ("log_size_bytes", typeof(long)), ("log_used_bytes", typeof(long)), ("log_used_percent", typeof(decimal)));
        SqlPerf = NewTable(
            ("collect_time", typeof(DateTime)), ("cpu_percent", typeof(decimal)),
            ("memory_used_mb", typeof(long)), ("batch_requests_per_sec", typeof(decimal)),
            ("transactions_per_sec", typeof(decimal)), ("compilations_per_sec", typeof(decimal)),
            ("recompilations_per_sec", typeof(decimal)), ("buffer_cache_hit_ratio", typeof(decimal)),
            ("page_life_expectancy_sec", typeof(long)), ("user_connections", typeof(int)),
            ("lock_waits_per_sec", typeof(decimal)), ("latch_waits_per_sec", typeof(decimal)),
            ("host_cpu_percent", typeof(decimal)), ("physical_memory_mb", typeof(long)),
            ("available_physical_memory_mb", typeof(long)), ("volume_metrics_json", typeof(string)));
    }

    public string BatchId { get; }
    public string CollectorId { get; }
    public int ItemCount { get; private set; }
    public bool HasMainRows =>
        Connections.Rows.Count + Requests.Rows.Count + Waits.Rows.Count + FileIo.Rows.Count +
        Deadlocks.Rows.Count + TempDb.Rows.Count + Backups.Rows.Count + TopQueries.Rows.Count +
        IndexHealth.Rows.Count + AgReplicas.Rows.Count + DatabaseLogs.Rows.Count > 0;
    public DataTable Connections { get; }
    public DataTable Requests { get; }
    public DataTable Waits { get; }
    public DataTable FileIo { get; }
    public DataTable Deadlocks { get; }
    public DataTable TempDb { get; }
    public DataTable Backups { get; }
    public DataTable TopQueries { get; }
    public DataTable IndexHealth { get; }
    public DataTable AgReplicas { get; }
    /// <summary>sql_database_log（R4：日志使用率，SQL_LOG_USAGE 数据源）。</summary>
    public DataTable DatabaseLogs { get; }
    public DataTable SqlPerf { get; }

    public static SqlCollectorIngestBatch Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("SqlCollector 批次根节点必须是对象");

        var batchId = RequiredText(root, "batchId", 100);
        var collectorId = TryProperty(root, "collectorId", out var collectorElement)
            ? RequiredText(collectorElement, "collectorId", 100, elementIsValue: true)
            : RequiredText(root, "agentId", 100); // 兼容切换前尚未补传的 HTTP spool
        var items = Property(root, "items");
        if (items.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("SqlCollector 批次 items 必须是数组");

        var batch = new SqlCollectorIngestBatch(batchId, collectorId);
        foreach (var item in items.EnumerateArray())
        {
            var type = RequiredText(item, "type", 50).ToLowerInvariant();
            var payload = Property(item, "payload");
            if (payload.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{type} payload 必须是对象");
            batch.Add(type, payload);
            batch.ItemCount++;
        }
        return batch;
    }

    private void Add(string type, JsonElement p)
    {
        switch (type)
        {
            case "sql_connection":
                Connections.Rows.Add(Utc(p, "collectTime"), DbText(p, "databaseName", 200), DbText(p, "hostName", 200),
                    DbText(p, "loginName", 200), DbText(p, "programName", 400), DbText(p, "status", 50), Int32(p, "connectionCount"));
                break;
            case "sql_request":
                Requests.Rows.Add(Utc(p, "collectTime"), DbText(p, "databaseName", 200), Int32(p, "activeRequests"),
                    Int32(p, "blockedSessions"), Int32(p, "maxBlockingSeconds"), Int64(p, "totalCpuMs"),
                    Int64(p, "totalElapsedMs"), Int64(p, "totalReads"), Int64(p, "totalWrites"));
                break;
            case "sql_wait":
                Waits.Rows.Add(Utc(p, "bucketStart"), RequiredText(p, "waitType", 120), Int64(p, "waitingTasksDelta"),
                    Int64(p, "waitTimeMsDelta"), Int64(p, "signalWaitTimeMsDelta"));
                break;
            case "sql_file_io":
                FileIo.Rows.Add(Utc(p, "collectTime"), DbText(p, "databaseName", 200), RequiredText(p, "fileType", 20),
                    DbText(p, "physicalName", 1000), Decimal(p, "readLatencyMs"), Decimal(p, "writeLatencyMs"),
                    Int64(p, "sizeOnDiskBytes"));
                break;
            case "sql_deadlock":
                Deadlocks.Rows.Add(Utc(p, "eventTime"), DbText(p, "databaseName", 200), Int32(p, "victimProcess"),
                    DbText(p, "application", 400), DbText(p, "hostName", 200), DbText(p, "inputBuffer"));
                break;
            case "sql_tempdb":
                TempDb.Rows.Add(Utc(p, "collectTime"), Int64(p, "totalSizeBytes"), Int64(p, "usedBytes"),
                    Int64(p, "versionStoreBytes"), Int64(p, "userObjectsBytes"), Int64(p, "internalObjectsBytes"),
                    Decimal(p, "usedPercent"));
                break;
            case "sql_backup":
                Backups.Rows.Add(RequiredText(p, "databaseName", 200), DbInt64(p, "backupSetId"),
                    Utc(p, "backupStart"), Utc(p, "backupFinish"),
                    Int32(p, "durationMinutes"), RequiredText(p, "type", 20), Int64(p, "backupSize"),
                    DbInt64(p, "compressedSize"));
                break;
            case "sql_top_query":
                TopQueries.Rows.Add(Utc(p, "collectTime"), RequiredText(p, "queryHash", 64), DbText(p, "databaseName", 200),
                    Int64(p, "executionCount"), Int64(p, "totalWorkerTimeMs"), Int64(p, "totalElapsedTimeMs"),
                    Int64(p, "totalLogicalReads"), Int64(p, "totalLogicalWrites"), Int64(p, "avgWorkerTimeMs"),
                    Int64(p, "avgElapsedTimeMs"), DbText(p, "sqlText"), DbText(p, "queryPlanXml"));
                break;
            case "sql_index_health":
                IndexHealth.Rows.Add(Utc(p, "collectTime"), DbText(p, "databaseName", 200), RequiredText(p, "kind", 30),
                    DbText(p, "objectName", 400), DbText(p, "indexName", 400), Decimal(p, "metric"), DbText(p, "detail"));
                break;
            case "sql_ag_replica":
                AgReplicas.Rows.Add(Utc(p, "collectTime"), DbText(p, "agName", 200), DbText(p, "replicaServer", 200),
                    DbText(p, "databaseName", 200), DbText(p, "role", 50), DbText(p, "synchronizationState", 50),
                    DbText(p, "synchronizationHealth", 50), Int64(p, "sendQueueKb"), Int64(p, "redoQueueKb"),
                    DbInt32(p, "estimatedDataLossSeconds"));
                break;
            case "sql_database_log":
                DatabaseLogs.Rows.Add(Utc(p, "collectTime"), RequiredText(p, "databaseName", 200),
                    Int64(p, "logSizeBytes"), Int64(p, "logUsedBytes"), Decimal(p, "logUsedPercent"));
                break;
            case "sql_perf":
                SqlPerf.Rows.Add(
                    Utc(p, "collectTime"), DbDecimal(p, "cpuPercent"), DbInt64(p, "memoryUsedMb"),
                    DbDecimal(p, "batchRequestsPerSec"), DbDecimal(p, "transactionsPerSec"),
                    DbDecimal(p, "compilationsPerSec"), DbDecimal(p, "recompilationsPerSec"),
                    DbDecimal(p, "bufferCacheHitRatio"), DbInt64(p, "pageLifeExpectancySec"),
                    DbInt32(p, "userConnections"), DbDecimal(p, "lockWaitsPerSec"),
                    DbDecimal(p, "latchWaitsPerSec"), DbDecimal(p, "hostCpuPercent"),
                    DbInt64(p, "physicalMemoryMb"), DbInt64(p, "availablePhysicalMemoryMb"),
                    DbText(p, "volumeMetricsJson"));
                break;
            default:
                throw new InvalidDataException($"SQL Collector 直连通道不支持采集类型：{type}");
        }
    }

    private static DataTable NewTable(params (string Name, Type Type)[] columns)
    {
        var table = new DataTable { Locale = CultureInfo.InvariantCulture };
        foreach (var (name, type) in columns) table.Columns.Add(name, type);
        return table;
    }

    private static JsonElement Property(JsonElement element, string name)
    {
        if (TryProperty(element, name, out var value)) return value;
        throw new InvalidDataException($"缺少字段 {name}");
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty(name, out value)) return true;
            foreach (var property in element.EnumerateObject())
            {
                if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static string RequiredText(JsonElement element, string name, int max, bool elementIsValue = false)
    {
        var value = elementIsValue ? element : Property(element, name);
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"字段 {name} 必须是字符串");
        var text = value.GetString()?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > max)
            throw new InvalidDataException($"字段 {name} 为空或超过 {max} 字符");
        return text;
    }

    private static object DbText(JsonElement element, string name, int? max = null)
    {
        if (!TryProperty(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return DBNull.Value;
        if (value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"字段 {name} 必须是字符串或 null");
        var text = value.GetString();
        if (text == null) return DBNull.Value;
        return max.HasValue && text.Length > max.Value ? text[..max.Value] : text;
    }

    private static DateTime Utc(JsonElement element, string name)
    {
        var value = Property(element, name);
        if (!value.TryGetDateTime(out var result))
            throw new InvalidDataException($"字段 {name} 必须是日期时间");
        return result.Kind == DateTimeKind.Utc ? result : result.ToUniversalTime();
    }

    private static int Int32(JsonElement element, string name)
        => Property(element, name).TryGetInt32(out var value)
            ? value
            : throw new InvalidDataException($"字段 {name} 必须是 Int32");

    private static long Int64(JsonElement element, string name)
        => Property(element, name).TryGetInt64(out var value)
            ? value
            : throw new InvalidDataException($"字段 {name} 必须是 Int64");

    private static decimal Decimal(JsonElement element, string name)
        => Property(element, name).TryGetDecimal(out var value)
            ? value
            : throw new InvalidDataException($"字段 {name} 必须是 Decimal");

    private static object DbDecimal(JsonElement element, string name)
        => !TryProperty(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? DBNull.Value
            : value.TryGetDecimal(out var result) ? result : throw new InvalidDataException($"字段 {name} 必须是 Decimal");

    private static object DbInt32(JsonElement element, string name)
        => !TryProperty(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? DBNull.Value
            : value.TryGetInt32(out var result)
                ? result
                : throw new InvalidDataException($"字段 {name} 必须是 Int32 或 null");

    private static object DbInt64(JsonElement element, string name)
        => !TryProperty(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? DBNull.Value
            : value.TryGetInt64(out var result)
                ? result
                : throw new InvalidDataException($"字段 {name} 必须是 Int64 或 null");
}
