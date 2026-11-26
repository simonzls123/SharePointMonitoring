using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Monitoring.Agent.Upload;

/// <summary>
/// Monitoring.Agent 的生产数据面：单次 RPC 通过多个 TVP 把整批数据交给受限存储过程。
/// Agent 身份由 SQL ORIGINAL_LOGIN() 映射，payload 中的 serverId/environmentId 不作为授权依据。
/// </summary>
public sealed class SqlStoredProcedureUploadClient : IUploadClient
{
    internal const string ProcedureName = "ingest.usp_ingest_monitoring_batch_v1";
    private readonly string _connectionString;
    private readonly string _expectedAgentId;
    private readonly int _commandTimeoutSeconds;
    private readonly int _maxAttempts;
    private readonly Action<string>? _log;

    public SqlStoredProcedureUploadClient(
        string connectionString,
        string expectedAgentId,
        int commandTimeoutSeconds = 120,
        int maxAttempts = 3,
        bool requireSecureTransport = true,
        bool requireIntegratedSecurity = true,
        Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Agent:SqlConnectionString 不能为空");
        if (string.IsNullOrWhiteSpace(expectedAgentId))
            throw new InvalidOperationException("Agent:AgentId 不能为空");

        var builder = new SqlConnectionStringBuilder(connectionString)
        {
            ApplicationName = "SharePointMonitoring.Agent"
        };
        if (requireIntegratedSecurity && !builder.IntegratedSecurity)
            throw new InvalidOperationException("生产 SQL 入库必须使用 Windows 集成认证；如确需 SQL 登录须显式关闭 RequireIntegratedSqlSecurity");
        if (requireSecureTransport && IsEncryptionDisabled(builder))
            throw new InvalidOperationException("生产 SQL 入库必须启用 Encrypt=True（或 Mandatory/Strict）");
        _connectionString = builder.ConnectionString;
        _expectedAgentId = expectedAgentId;
        _commandTimeoutSeconds = Math.Max(5, commandTimeoutSeconds);
        _maxAttempts = Math.Max(1, maxAttempts);
        _log = log;
    }

    public async Task<UploadAttemptResult> SendAsync(string batchJson, CancellationToken ct = default)
    {
        SqlIngestBatch batch;
        try
        {
            batch = SqlIngestBatch.Parse(batchJson);
            if (!string.Equals(batch.AgentId, _expectedAgentId, StringComparison.OrdinalIgnoreCase))
                return UploadAttemptResult.Failure(
                    UploadFailureKind.Permanent,
                    detail: $"批次 AgentId={batch.AgentId} 与本机授权 AgentId={_expectedAgentId} 不一致");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FormatException or OverflowException)
        {
            return UploadAttemptResult.Failure(UploadFailureKind.Permanent, detail: ex.Message);
        }

        UploadAttemptResult last = UploadAttemptResult.Failure(UploadFailureKind.Transient);
        for (var attempt = 1; attempt <= _maxAttempts; attempt++)
        {
            try
            {
                await using var connection = new SqlConnection(_connectionString);
                await connection.OpenAsync(ct).ConfigureAwait(false);
                await using var command = new SqlCommand(ProcedureName, connection)
                {
                    CommandType = CommandType.StoredProcedure,
                    CommandTimeout = _commandTimeoutSeconds
                };
                command.Parameters.Add("@batch_id", SqlDbType.NVarChar, 100).Value = batch.BatchId;
                command.Parameters.Add("@agent_id", SqlDbType.NVarChar, 100).Value = batch.AgentId;
                AddTvp(command, "@iis_raw", "ingest.IisRequestRawV1", batch.IisRaw);
                AddTvp(command, "@request_summary", "ingest.Request5minSummaryV1", batch.RequestSummaries);
                AddTvp(command, "@user_activity", "ingest.IisUserActivityV1", batch.UserActivities);
                AddTvp(command, "@uls_raw", "ingest.UlsLogRawV1", batch.UlsRows);
                AddTvp(command, "@event_raw", "ingest.EventLogRawV1", batch.EventRows);
                AddTvp(command, "@server_perf", "ingest.ServerPerfV1", batch.PerfRows);
                AddTvp(command, "@app_pool", "ingest.AppPoolStatusV1", batch.AppPoolRows);
                AddTvp(command, "@service_status", "ingest.ServiceStatusV1", batch.ServiceRows);

                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (batch.ServerPerfDetails.Rows.Count > 0 || batch.W3wpProcesses.Rows.Count > 0)
                    await ExecuteAdvancedAsync(connection, batch, ct).ConfigureAwait(false);
                if (batch.RequestQuality.Rows.Count > 0)
                    await ExecuteRequestQualityAsync(connection, batch, ct).ConfigureAwait(false);
                return UploadAttemptResult.Success();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return UploadAttemptResult.Failure(UploadFailureKind.Transient, detail: "SQL 入库已取消");
            }
            catch (SqlException ex)
            {
                var kind = Classify(ex);
                last = UploadAttemptResult.Failure(kind, detail: $"SQL {ex.Number}: {ex.Message}");
                _log?.Invoke($"SQL 批量入库失败（第 {attempt}/{_maxAttempts} 次，{kind}，错误 {ex.Number}）：{ex.Message}");
                if (kind != UploadFailureKind.Transient) return last;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException)
            {
                last = UploadAttemptResult.Failure(UploadFailureKind.Transient, detail: ex.Message);
                _log?.Invoke($"SQL 批量入库异常（第 {attempt}/{_maxAttempts} 次）：{ex.Message}");
            }

            if (attempt < _maxAttempts)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    return UploadAttemptResult.Failure(UploadFailureKind.Transient, detail: "SQL 重试等待已取消");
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

    private static async Task ExecuteAdvancedAsync(
        SqlConnection connection, SqlIngestBatch batch, CancellationToken ct)
    {
        await using var command = new SqlCommand("ingest.usp_ingest_server_perf_advanced_v1", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 120
        };
        command.Parameters.Add("@batch_id", SqlDbType.NVarChar, 100).Value = batch.BatchId;
        command.Parameters.Add("@agent_id", SqlDbType.NVarChar, 100).Value = batch.AgentId;
        AddTvp(command, "@server_perf_detail", "ingest.ServerPerfDetailV1", batch.ServerPerfDetails);
        AddTvp(command, "@w3wp_process", "ingest.W3wpProcessV1", batch.W3wpProcesses);
                    AddTvp(command, "@process_forensics", "ingest.ProcessForensicsV1", batch.ProcessForensics);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task ExecuteRequestQualityAsync(
        SqlConnection connection, SqlIngestBatch batch, CancellationToken ct)
    {
        await using var command = new SqlCommand("ingest.usp_ingest_request_quality_v1", connection)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 120
        };
        command.Parameters.Add("@batch_id", SqlDbType.NVarChar, 100).Value = batch.BatchId;
        command.Parameters.Add("@agent_id", SqlDbType.NVarChar, 100).Value = batch.AgentId;
        AddTvp(command, "@quality", "ingest.RequestQualityV1", batch.RequestQuality);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static bool IsEncryptionDisabled(SqlConnectionStringBuilder builder)
    {
        var value = Convert.ToString(builder["Encrypt"], CultureInfo.InvariantCulture) ?? string.Empty;
        return value.Equals("False", StringComparison.OrdinalIgnoreCase)
               || value.Equals("Optional", StringComparison.OrdinalIgnoreCase)
               || value.Equals("No", StringComparison.OrdinalIgnoreCase);
    }

    internal static UploadFailureKind Classify(SqlException ex)
    {
        // 环境/权限/版本问题（登录、对象、存储过程不存在、主体绑定）：保留 FIFO、降频重试、高优先级告警，不隔离（R2/总 PRD v2 10.5）。
        if (ex.Number is 18456 or 4060 or 229 or 916 or 208 or 2812 || ex.Number is >= 51060 and <= 51069)
            return UploadFailureKind.BlockedConfiguration;
        // 存储过程明确判定为坏批次/越界数据，隔离该批，避免毒批永久阻塞队列。
        if (ex.Number is >= 51070 and <= 51079)
            return UploadFailureKind.Permanent;
        // 超时、死锁、限流、故障转移和网络错误均保留重试；未知 SQL 错误也按可恢复处理，优先保证数据不丢。
        return UploadFailureKind.Transient;
    }
}

/// <summary>把 Agent 的稳定 batch JSON 一次性转换为 SQL TVP；只构造内存行集，不产生逐行数据库调用。</summary>
internal sealed class SqlIngestBatch
{
    private SqlIngestBatch(string batchId, string agentId)
    {
        BatchId = batchId;
        AgentId = agentId;
        IisRaw = NewTable(
            ("request_time", typeof(DateTime)), ("cs_host", typeof(string)), ("cs_method", typeof(string)),
            ("uri_stem", typeof(string)), ("uri_query", typeof(string)), ("username", typeof(string)),
            ("client_ip", typeof(string)), ("user_agent", typeof(string)), ("referer", typeof(string)),
            ("action", typeof(string)), ("status_code", typeof(int)), ("sub_status", typeof(int)),
            ("win32_status", typeof(long)), ("bytes_sent", typeof(long)), ("bytes_received", typeof(long)),
            ("time_taken_ms", typeof(int)), ("request_type", typeof(string)),
            ("site_collection_id", typeof(long)), ("line_key", typeof(string)));
        RequestSummaries = NewTable(
            ("bucket_start", typeof(DateTime)), ("web_application_id", typeof(long)), ("site_collection_id", typeof(long)),
            ("request_type", typeof(string)), ("request_count", typeof(long)), ("error4xx_count", typeof(long)),
            ("error5xx_count", typeof(long)), ("status503_count", typeof(long)), ("avg_ms", typeof(decimal)),
            ("p95_ms", typeof(int)), ("p99_ms", typeof(int)), ("max_ms", typeof(int)),
            ("bytes_sent", typeof(long)), ("unique_user_count", typeof(int)), ("percentile_quality", typeof(string)));
        UserActivities = NewTable(
            ("group_key", typeof(string)), ("bucket_start", typeof(DateTime)), ("web_application_id", typeof(long)),
            ("site_collection_id", typeof(long)), ("username", typeof(string)), ("client_ip", typeof(string)),
            ("client_family", typeof(string)), ("client_confidence", typeof(string)), ("action_group", typeof(string)),
            ("is_web_dav", typeof(bool)), ("is_automation", typeof(bool)), ("request_count", typeof(long)),
            ("success_count", typeof(long)), ("failure_count", typeof(long)), ("error4xx_count", typeof(long)),
            ("error5xx_count", typeof(long)), ("web_dav_operation_count", typeof(long)),
            ("write_operation_count", typeof(long)), ("distinct_uri_count", typeof(int)),
            ("bytes_sent", typeof(long)), ("bytes_received", typeof(long)), ("first_seen_utc", typeof(DateTime)),
            ("last_seen_utc", typeof(DateTime)), ("sample_uri", typeof(string)), ("sample_user_agent", typeof(string)));
        UlsRows = NewTable(
            ("timestamp", typeof(DateTime)), ("process", typeof(string)), ("product", typeof(string)),
            ("category", typeof(string)), ("level", typeof(string)), ("correlation_id", typeof(string)),
            ("message", typeof(string)), ("server_name", typeof(string)), ("occurrence_count", typeof(int)),
            ("line_key", typeof(string)));
        EventRows = NewTable(
            ("time_created", typeof(DateTime)), ("log_name", typeof(string)), ("event_id", typeof(int)),
            ("provider", typeof(string)), ("level", typeof(byte)), ("machine_name", typeof(string)),
            ("message", typeof(string)), ("correlation_activity_id", typeof(string)), ("line_key", typeof(string)));
        PerfRows = NewTable(
            ("collect_time", typeof(DateTime)), ("cpu_percent", typeof(decimal)),
            ("processor_queue_length", typeof(decimal)), ("memory_available_mb", typeof(long)),
            ("memory_available_percent", typeof(decimal)), ("disk_free_percent_min", typeof(decimal)),
            ("iis_current_connections", typeof(int)), ("aspnet_requests_queued", typeof(int)),
            ("aspnet_request_wait_time_ms", typeof(int)));
        ServerPerfDetails = NewTable(
            ("collect_time", typeof(DateTime)), ("disk_read_latency_ms", typeof(decimal)),
            ("disk_write_latency_ms", typeof(decimal)), ("disk_read_iops", typeof(decimal)),
            ("disk_write_iops", typeof(decimal)), ("disk_queue_length", typeof(decimal)),
            ("nic_rx_bytes_per_sec", typeof(decimal)), ("nic_tx_bytes_per_sec", typeof(decimal)),
            ("nic_utilization_percent", typeof(decimal)), ("aspnet_requests_per_sec", typeof(decimal)),
            ("aspnet_requests_executing", typeof(decimal)), ("aspnet_requests_rejected_delta", typeof(long)),
            ("gc_time_percent", typeof(decimal)), ("pages_per_sec", typeof(decimal)),
            ("page_faults_per_sec", typeof(decimal)), ("disk_volumes_json", typeof(string)),
            ("top_processes_json", typeof(string)));
        W3wpProcesses = NewTable(
            ("collect_time", typeof(DateTime)), ("app_pool_name", typeof(string)),
            ("process_id", typeof(int)), ("process_instance", typeof(string)),
            ("cpu_percent", typeof(decimal)), ("private_bytes", typeof(long)),
            ("working_set_bytes", typeof(long)), ("thread_count", typeof(int)),
            ("handle_count", typeof(int)), ("gc_time_percent", typeof(decimal)));
        RequestQuality = NewTable(
            ("bucket_start", typeof(DateTime)), ("web_application_id", typeof(long)),
            ("site_collection_id", typeof(long)), ("request_type", typeof(string)),
            ("request_count", typeof(long)), ("dynamic_request_count", typeof(long)),
            ("static_request_count", typeof(long)), ("auth401_count", typeof(long)),
            ("avg_ms", typeof(decimal)), ("p50_ms", typeof(int)), ("p75_ms", typeof(int)),
            ("p95_ms", typeof(int)), ("p99_ms", typeof(int)), ("max_ms", typeof(int)),
            ("slow1s_count", typeof(long)), ("slow3s_count", typeof(long)),
            ("slow5s_count", typeof(long)), ("file_size_small_count", typeof(long)),
            ("file_size_1_10mb_count", typeof(long)), ("file_size_10_100mb_count", typeof(long)),
            ("file_size_over_100mb_count", typeof(long)), ("percentile_quality", typeof(string)));
        AppPoolRows = NewTable(
            ("collect_time", typeof(DateTime)), ("name", typeof(string)), ("state", typeof(string)),
            ("process_id", typeof(int)), ("last_recycle_utc", typeof(DateTime)),
            ("unplanned_recycle_count24h", typeof(int)), ("recycle_reasons_24h", typeof(string)));
        ServiceRows = NewTable(
            ("collect_time", typeof(DateTime)), ("service_name", typeof(string)),
            ("display_name", typeof(string)), ("status", typeof(string)));
        ProcessForensics = NewTable(
            ("collect_time", typeof(DateTime)), ("host_cpu_percent", typeof(decimal)),
            ("trigger_reason", typeof(string)), ("process_count", typeof(int)),
            ("processes_json", typeof(string)), ("primary_process_id", typeof(int)),
            ("primary_process_name", typeof(string)), ("primary_executable_path", typeof(string)),
            ("primary_command_line", typeof(string)), ("primary_cpu_percent", typeof(decimal)),
            ("primary_private_bytes", typeof(long)), ("primary_thread_count", typeof(int)),
            ("primary_start_utc", typeof(DateTime)), ("primary_parent_process_id", typeof(int)),
            ("dump_path", typeof(string)), ("dump_bytes", typeof(long)), ("dump_status", typeof(string)));
    }

    public string BatchId { get; }
    public string AgentId { get; }
    public int ItemCount { get; private set; }
    public DataTable IisRaw { get; }
    public DataTable RequestSummaries { get; }
    public DataTable UserActivities { get; }
    public DataTable UlsRows { get; }
    public DataTable EventRows { get; }
    public DataTable PerfRows { get; }
    public DataTable ServerPerfDetails { get; }
    public DataTable W3wpProcesses { get; }
    public DataTable RequestQuality { get; }
    public DataTable AppPoolRows { get; }
    public DataTable ServiceRows { get; }
    public DataTable ProcessForensics { get; }

    public static SqlIngestBatch Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("SQL 入库批次根节点必须是对象");
        var batchId = RequiredText(root, "batchId", 100);
        var agentId = RequiredText(root, "agentId", 100);
        var items = Property(root, "items");
        if (items.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("SQL 入库批次 items 必须是数组");

        var batch = new SqlIngestBatch(batchId, agentId);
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
            case "iis_request":
                IisRaw.Rows.Add(
                    Utc(p, "requestTime"), DbText(p, "csHost", 200), DbText(p, "csMethod", 20),
                    RequiredText(p, "uriStem", 2000), DbText(p, "uriQuery", 2000), DbText(p, "username", 256),
                    DbText(p, "clientIp", 100), DbText(p, "userAgent", 1000), DbText(p, "referer", 2000),
                    DbText(p, "action", 30), Int32(p, "statusCode"), Int32(p, "subStatus"),
                    Int64(p, "win32Status"), Int64(p, "bytesSent"), Int64(p, "bytesReceived"),
                    Int32(p, "timeTakenMs"), DbText(p, "requestType", 50), DbInt64(p, "siteCollectionId"),
                    RequiredText(p, "lineKey", 200));
                break;
            case "request_5min":
                RequestSummaries.Rows.Add(
                    Utc(p, "bucketStart"), DbInt64(p, "webApplicationId"), DbInt64(p, "siteCollectionId"),
                    RequiredText(p, "requestType", 50), Int64(p, "requestCount"), Int64(p, "error4xxCount"),
                    Int64(p, "error5xxCount"), Int64(p, "status503Count"), Decimal(p, "avgMs"),
                    Int32(p, "p95Ms"), Int32(p, "p99Ms"), Int32(p, "maxMs"),
                    Int64(p, "bytesSent"), Int32(p, "uniqueUserCount"), RequiredText(p, "percentileQuality", 20));
                break;
            case "iis_user_5min":
                AddUserActivity(p);
                break;
            case "uls_log":
                UlsRows.Rows.Add(
                    Utc(p, "timestamp"), DbText(p, "process", 200), DbText(p, "product", 200),
                    DbText(p, "category", 200), DbText(p, "level", 30), DbText(p, "correlationId", 64),
                    DbText(p, "message", 4000), DbText(p, "serverName", 100), Math.Max(1, Int32(p, "occurrenceCount")),
                    RequiredText(p, "lineKey", 200));
                break;
            case "event_log":
                EventRows.Rows.Add(
                    Utc(p, "timeCreated"), RequiredText(p, "logName", 100), Int32(p, "eventId"),
                    DbText(p, "provider", 200), Byte(p, "level"), DbText(p, "machineName", 200),
                    DbText(p, "message", 8000), DbText(p, "correlationActivityId", 64), RequiredText(p, "lineKey", 200));
                break;
            case "server_perf":
                PerfRows.Rows.Add(
                    Utc(p, "collectTime"), Decimal(p, "cpuPercent"), Decimal(p, "processorQueueLength"),
                    Int64(p, "memoryAvailableMb"), Decimal(p, "memoryAvailablePercent"), Decimal(p, "diskFreePercentMin"),
                    Int32(p, "iisCurrentConnections"), Int32(p, "aspnetRequestsQueued"), Int32(p, "aspnetRequestWaitTimeMs"));
                break;
            case "server_perf_detail":
                ServerPerfDetails.Rows.Add(
                    Utc(p, "collectTime"), DbDecimal(p, "diskReadLatencyMs"), DbDecimal(p, "diskWriteLatencyMs"),
                    DbDecimal(p, "diskReadIops"), DbDecimal(p, "diskWriteIops"), DbDecimal(p, "diskQueueLength"),
                    DbDecimal(p, "nicRxBytesPerSec"), DbDecimal(p, "nicTxBytesPerSec"),
                    DbDecimal(p, "nicUtilizationPercent"), DbDecimal(p, "aspnetRequestsPerSec"),
                    DbDecimal(p, "aspnetRequestsExecuting"), DbInt64(p, "aspnetRequestsRejectedDelta"),
                    DbDecimal(p, "gcTimePercent"), DbDecimal(p, "pagesPerSec"), DbDecimal(p, "pageFaultsPerSec"),
                    DbText(p, "diskVolumesJson", 200_000), DbText(p, "topProcessesJson", 200_000));
                break;
            case "w3wp_process":
                W3wpProcesses.Rows.Add(
                    Utc(p, "collectTime"), NormalizedText(p, "appPoolName", "(unknown)", 200),
                    DbInt32(p, "processId"), RequiredText(p, "processInstance", 100),
                    DbDecimal(p, "cpuPercent"), DbInt64(p, "privateBytes"), DbInt64(p, "workingSetBytes"),
                    DbInt32(p, "threadCount"), DbInt32(p, "handleCount"), DbDecimal(p, "gcTimePercent"));
                break;
            case "request_quality":
                RequestQuality.Rows.Add(
                    Utc(p, "bucketStart"), DbInt64(p, "webApplicationId"), DbInt64(p, "siteCollectionId"),
                    RequiredText(p, "requestType", 50), Int64(p, "requestCount"), Int64(p, "dynamicRequestCount"),
                    Int64(p, "staticRequestCount"), Int64(p, "auth401Count"), Decimal(p, "avgMs"),
                    Int32(p, "p50Ms"), Int32(p, "p75Ms"), Int32(p, "p95Ms"), Int32(p, "p99Ms"),
                    Int32(p, "maxMs"), Int64(p, "slow1sCount"), Int64(p, "slow3sCount"),
                    Int64(p, "slow5sCount"), Int64(p, "fileSizeSmallCount"),
                    Int64(p, "fileSize1To10MbCount"), Int64(p, "fileSize10To100MbCount"),
                    Int64(p, "fileSizeOver100MbCount"), RequiredText(p, "percentileQuality", 20));
                break;
            case "app_pool":
                AppPoolRows.Rows.Add(
                    Utc(p, "collectTime"), RequiredText(p, "name", 200), RequiredText(p, "state", 30),
                    DbInt32(p, "processId"), DbUtc(p, "lastRecycleUtc"), Int32(p, "unplannedRecycleCount24h"),
                    DbText(p, "recycleReasons24h", 500));
                break;
            case "service_status":
                ServiceRows.Rows.Add(
                    Utc(p, "collectTime"), RequiredText(p, "serviceName", 200),
                    DbText(p, "displayName", 300), RequiredText(p, "status", 30));
                break;
            case "process_forensics":
                ProcessForensics.Rows.Add(
                    Utc(p, "collectTime"), DbDecimal(p, "hostCpuPercent"),
                    RequiredText(p, "triggerReason", 300), Int32(p, "processCount"),
                    RequiredText(p, "processesJson", 2_000_000),
                    DbInt32(p, "primaryProcessId"), DbText(p, "primaryProcessName", 300),
                    DbText(p, "primaryExecutablePath", 2000), DbText(p, "primaryCommandLine", 100_000),
                    DbDecimal(p, "primaryCpuPercent"), DbInt64(p, "primaryPrivateBytes"),
                    DbInt32(p, "primaryThreadCount"), DbUtc(p, "primaryStartUtc"),
                    DbInt32(p, "primaryParentProcessId"), DbText(p, "dumpPath", 2000),
                    DbInt64(p, "dumpBytes"), DbText(p, "dumpStatus", 100));
                break;
            default:
                throw new InvalidDataException($"SQL 直连通道不支持采集类型：{type}");
        }
    }

    private void AddUserActivity(JsonElement p)
    {
        var serverId = Int64(p, "serverId");
        var bucket = Utc(p, "bucketStart");
        var webApp = NullableInt64(p, "webApplicationId");
        var site = NullableInt64(p, "siteCollectionId");
        var username = NormalizedText(p, "username", "(anonymous)", 256);
        var clientIp = NormalizedText(p, "clientIp", "(unknown)", 100);
        var family = NormalizedText(p, "clientFamily", "Unknown", 50);
        var confidence = NormalizedText(p, "clientConfidence", "Low", 20);
        var action = NormalizedText(p, "actionGroup", "Other", 50);
        var isWebDav = Boolean(p, "isWebDav");
        var isAutomation = Boolean(p, "isAutomation");
        var groupKey = Sha256(string.Join("|",
            serverId.ToString(CultureInfo.InvariantCulture), bucket.Ticks.ToString(CultureInfo.InvariantCulture),
            webApp?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            site?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            username, clientIp, family, confidence, action, isWebDav, isAutomation));

        UserActivities.Rows.Add(
            groupKey, bucket, Db(webApp), Db(site), username, clientIp, family, confidence, action,
            isWebDav, isAutomation, Int64(p, "requestCount"), Int64(p, "successCount"), Int64(p, "failureCount"),
            Int64(p, "error4xxCount"), Int64(p, "error5xxCount"), Int64(p, "webDavOperationCount"),
            Int64(p, "writeOperationCount"), Int32(p, "distinctUriCount"), Int64(p, "bytesSent"),
            Int64(p, "bytesReceived"), Utc(p, "firstSeenUtc"), Utc(p, "lastSeenUtc"),
            DbText(p, "sampleUri", 2000), DbText(p, "sampleUserAgent", 1000));
    }

    private static DataTable NewTable(params (string Name, Type Type)[] columns)
    {
        var table = new DataTable { Locale = CultureInfo.InvariantCulture };
        foreach (var (name, type) in columns) table.Columns.Add(name, type);
        return table;
    }

    private static JsonElement Property(JsonElement element, string name)
    {
        if (element.TryGetProperty(name, out var value)) return value;
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        throw new InvalidDataException($"缺少字段 {name}");
    }

    private static bool TryProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        value = default;
        return false;
    }

    private static string RequiredText(JsonElement element, string name, int maxLength)
    {
        var value = Text(element, name, maxLength);
        return string.IsNullOrWhiteSpace(value) ? throw new InvalidDataException($"字段 {name} 不能为空") : value;
    }

    private static string? Text(JsonElement element, string name, int maxLength)
    {
        if (!TryProperty(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (value.ValueKind != JsonValueKind.String) throw new InvalidDataException($"字段 {name} 必须是字符串");
        var text = value.GetString();
        return text is { Length: > 0 } && text.Length > maxLength ? text[..maxLength] : text;
    }

    private static object DbText(JsonElement element, string name, int maxLength) => Db(Text(element, name, maxLength));

    private static string NormalizedText(JsonElement element, string name, string fallback, int maxLength)
    {
        var text = Text(element, name, maxLength);
        return string.IsNullOrWhiteSpace(text) || text == "-" ? fallback : text.Trim();
    }

    private static DateTime Utc(JsonElement element, string name)
    {
        var value = Property(element, name);
        if (value.ValueKind != JsonValueKind.String || !value.TryGetDateTime(out var result))
            throw new InvalidDataException($"字段 {name} 必须是日期时间");
        return result.Kind switch
        {
            DateTimeKind.Utc => result,
            DateTimeKind.Local => result.ToUniversalTime(),
            _ => DateTime.SpecifyKind(result, DateTimeKind.Utc)
        };
    }

    private static object DbUtc(JsonElement element, string name)
        => !TryProperty(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? DBNull.Value
            : Utc(element, name);

    private static int Int32(JsonElement element, string name)
        => Property(element, name).TryGetInt32(out var value)
            ? value
            : throw new InvalidDataException($"字段 {name} 必须是 Int32");

    private static long Int64(JsonElement element, string name)
        => Property(element, name).TryGetInt64(out var value)
            ? value
            : throw new InvalidDataException($"字段 {name} 必须是 Int64");

    private static object DbInt32(JsonElement element, string name)
        => !TryProperty(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? DBNull.Value
            : value.TryGetInt32(out var result) ? result : throw new InvalidDataException($"字段 {name} 必须是 Int32");

    private static long? NullableInt64(JsonElement element, string name)
        => !TryProperty(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? null
            : value.TryGetInt64(out var result) ? result : throw new InvalidDataException($"字段 {name} 必须是 Int64");

    private static object DbInt64(JsonElement element, string name) => Db(NullableInt64(element, name));

    private static decimal Decimal(JsonElement element, string name)
        => Property(element, name).TryGetDecimal(out var value)
            ? value
            : throw new InvalidDataException($"字段 {name} 必须是 Decimal");

    private static object DbDecimal(JsonElement element, string name)
        => !TryProperty(element, name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? DBNull.Value
            : value.TryGetDecimal(out var result) ? result : throw new InvalidDataException($"字段 {name} 必须是 Decimal");

    private static byte Byte(JsonElement element, string name)
        => Property(element, name).TryGetByte(out var value)
            ? value
            : throw new InvalidDataException($"字段 {name} 必须是 Byte");

    private static bool Boolean(JsonElement element, string name)
    {
        var value = Property(element, name);
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidDataException($"字段 {name} 必须是 Boolean")
        };
    }

    private static object Db(object? value) => value ?? DBNull.Value;

    private static string Sha256(string input)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
}
