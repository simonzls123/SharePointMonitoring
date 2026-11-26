using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Worker.Jobs;

/// <summary>数据保留策略（设计文档 4.5）。可配置。</summary>
public sealed class RetentionOptions
{
    public int IisRequestRawDays { get; set; } = 30;       // 异常明细(慢/错/敏感)长保留
    public int IisRequestRawNormalHours { get; set; } = 6;  // 正常明细聚合后短保留(小时)，避免海量长期堆积
    public int Request5minSummaryDays { get; set; } = 180;  // 5 分钟 90-180
    public int RequestQuality5minDays { get; set; } = 180;
    public int IisUserActivityDays { get; set; } = 180;     // 用户/客户端行为聚合，支持长期排行与趋势
    public int RequestHourlySummaryDays { get; set; } = 730; // 小时 rollup 保留 2 年
    public int RequestDailySummaryDays { get; set; } = 1095; // 天 rollup 保留 3 年（长期趋势）
    public int ServerPerfHourlyDays { get; set; } = 730;
    public int CapacityHourlyDays { get; set; } = 730;
    public int SharePointHealthHourlyDays { get; set; } = 730;
    public int ServerPerfDetailDays { get; set; } = 90;
    public int W3wpProcessDays { get; set; } = 90;
    public int ProcessForensicsDays { get; set; } = 90;
    public int ProcessActivityHistoryDays { get; set; } = 7;
    public int ProcessActivityResultDays { get; set; } = 14;
    public int SqlConnectionDays { get; set; } = 90;
    public int SqlRequestDays { get; set; } = 90;
    public int SqlFileIoDays { get; set; } = 90;
    public int SqlPerfDays { get; set; } = 90;
    public int SqlPerfHourlyDays { get; set; } = 730;
    public int SqlWaitDeltaDays { get; set; } = 180;
    public int ServerPerfDays { get; set; } = 90;
    public int SqlTopQueryDays { get; set; } = 30;
    public int SqlIndexHealthDays { get; set; } = 60;
    public int SqlAgReplicaDays { get; set; } = 30;
    public int AlertEventDays { get; set; } = 1095;          // 3 年
    public int SiteRiskScoreDays { get; set; } = 1095;
    public int SiteDailySnapshotDays { get; set; } = 1095;
    public int ContentDbDailySnapshotDays { get; set; } = 1095;
    public int AuditLogDays { get; set; } = 1095;
    public int ArchiveEventDays { get; set; } = 1095;
    public int IngestBatchDays { get; set; } = 30;
    public int UlsLogRawDays { get; set; } = 14;        // ULS 原始行只为错误类下钻短期保留
    public int UlsLogSummaryDays { get; set; } = 180;   // ULS 5 分钟汇总（趋势主力，长保）
    public int EventLogRawDays { get; set; } = 30;       // 事件日志原始行

    /// <summary>单批 DELETE 大小（避免大事务）。</summary>
    public int BatchSize { get; set; } = 5000;

    /// <summary>
    /// 海量 raw 表（uls/event/iis）单批 DELETE 大小：刻意 &lt; 5000 以避开 SQL Server ~5000 行锁升级阈值，
    /// 防止在与 SharePoint 内容库共享的繁忙实例上把行锁升级成表 X 锁、阻塞内容库写入（自伤）。
    /// </summary>
    public int RawTableBatchSize { get; set; } = 2000;

    /// <summary>raw 表批间让步延时（毫秒）：每删一批后 await Task.Delay 让出锁/日志吞吐，缓解与内容库争用。</summary>
    public int RawTableBatchDelayMs { get; set; } = 100;
}

/// <summary>
/// 数据保留/清理任务（设计文档 9.4 / 4.5）。
/// 每天低峰期执行。按时间戳分批删除超期数据,避免长事务。
/// 错误/慢请求/大文件 raw 不在第一阶段做差异保留(简化)。
/// </summary>
public sealed class DataRetentionJob
{
    private readonly RetentionOptions _options;

    /// <summary>可选日志（由宿主注入）。</summary>
    public ILogger? Logger { get; set; }

    public DataRetentionJob(RetentionOptions? options = null) => _options = options ?? new RetentionOptions();

    public async Task<RetentionReport> RunAsync(MonitoringDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        var report = new RetentionReport();
        // IIS 明细分级保留：正常行(聚合后)短留数小时、异常行(慢/错/敏感)长留数十天，砍长期堆积 ~90%
        // 海量 raw 表用更小批 + 批间延时，避开锁升级、不与内容库争锁（共享实例自伤防护）
        var rawNormal = await DeleteOlderThanThreshold(db, "iis_request_raw", "request_time",
            nowUtc.AddHours(-Math.Max(1, _options.IisRequestRawNormalHours)), ct, " AND is_anomaly = 0", _options.RawTableBatchSize, _options.RawTableBatchDelayMs);
        var rawAnomaly = await DeleteOlderThanThreshold(db, "iis_request_raw", "request_time",
            nowUtc.AddDays(-Math.Max(1, _options.IisRequestRawDays)), ct, " AND is_anomaly = 1", _options.RawTableBatchSize, _options.RawTableBatchDelayMs);
        report.Deleted["iis_request_raw"] = rawNormal + rawAnomaly;
        report.Deleted["iis_request_raw_normal"] = rawNormal;
        report.Deleted["iis_request_raw_anomaly"] = rawAnomaly;
        report.Deleted["request_5min_summary"] = await DeleteOlderThan(db, "request_5min_summary", "bucket_start", _options.Request5minSummaryDays, nowUtc, ct);
        report.Deleted["request_quality_5min"] = await DeleteOlderThan(db, "request_quality_5min", "bucket_start", _options.RequestQuality5minDays, nowUtc, ct);
        report.Deleted["iis_user_activity_5min"] = await DeleteOlderThan(db, "iis_user_activity_5min", "bucket_start", _options.IisUserActivityDays, nowUtc, ct);
        report.Deleted["request_hourly_summary"] = await DeleteOlderThan(db, "request_hourly_summary", "bucket_start", _options.RequestHourlySummaryDays, nowUtc, ct);
        report.Deleted["request_daily_summary"] = await DeleteOlderThan(db, "request_daily_summary", "bucket_start", _options.RequestDailySummaryDays, nowUtc, ct);
        report.Deleted["server_perf_hourly"] = await DeleteOlderThan(db, "server_perf_hourly", "bucket_start", _options.ServerPerfHourlyDays, nowUtc, ct);
        report.Deleted["capacity_hourly"] = await DeleteOlderThan(db, "capacity_hourly", "bucket_start", _options.CapacityHourlyDays, nowUtc, ct);
        report.Deleted["sharepoint_health_hourly"] = await DeleteOlderThan(db, "sharepoint_health_hourly", "bucket_start", _options.SharePointHealthHourlyDays, nowUtc, ct);
        report.Deleted["server_perf_detail_1min"] = await DeleteOlderThan(db, "server_perf_detail_1min", "collect_time", _options.ServerPerfDetailDays, nowUtc, ct);
        report.Deleted["w3wp_process_1min"] = await DeleteOlderThan(db, "w3wp_process_1min", "collect_time", _options.W3wpProcessDays, nowUtc, ct);
        report.Deleted["process_forensics_snapshot"] = await DeleteOlderThan(db, "process_forensics_snapshot", "collect_time", _options.ProcessForensicsDays, nowUtc, ct);
        report.Deleted["process_activity_history"] = await DeleteOlderThan(db, "process_activity_history", "bucket_utc", Math.Clamp(_options.ProcessActivityHistoryDays, 1, 30), nowUtc, ct, batchSize: 200, delayMs: 100);
        report.Deleted["process_activity_result"] = await DeleteOlderThan(db, "process_activity_result", "received_utc", Math.Clamp(_options.ProcessActivityResultDays, 1, 90), nowUtc, ct, batchSize: 50, delayMs: 100);
        report.Deleted["process_activity_request"] = await DeleteOlderThan(db, "process_activity_request", "created_utc", 14, nowUtc, ct, batchSize: 200, delayMs: 100);
        report.Deleted["sql_connection_1min"] = await DeleteOlderThan(db, "sql_connection_1min", "collect_time", _options.SqlConnectionDays, nowUtc, ct);
        report.Deleted["sql_request_1min"] = await DeleteOlderThan(db, "sql_request_1min", "collect_time", _options.SqlRequestDays, nowUtc, ct);
        report.Deleted["sql_file_io_1min"] = await DeleteOlderThan(db, "sql_file_io_1min", "collect_time", _options.SqlFileIoDays, nowUtc, ct);
        report.Deleted["sql_perf_1min"] = await DeleteOlderThan(db, "sql_perf_1min", "collect_time", _options.SqlPerfDays, nowUtc, ct);
        report.Deleted["sql_perf_hourly"] = await DeleteOlderThan(db, "sql_perf_hourly", "bucket_start", _options.SqlPerfHourlyDays, nowUtc, ct);
        report.Deleted["sql_wait_delta_5min"] = await DeleteOlderThan(db, "sql_wait_delta_5min", "bucket_start", _options.SqlWaitDeltaDays, nowUtc, ct);
        report.Deleted["server_perf_1min"] = await DeleteOlderThan(db, "server_perf_1min", "collect_time", _options.ServerPerfDays, nowUtc, ct);
        report.Deleted["sql_top_query"] = await DeleteOlderThan(db, "sql_top_query", "collect_time", _options.SqlTopQueryDays, nowUtc, ct);
        report.Deleted["sql_index_health"] = await DeleteOlderThan(db, "sql_index_health", "collect_time", _options.SqlIndexHealthDays, nowUtc, ct);
        report.Deleted["sql_ag_replica"] = await DeleteOlderThan(db, "sql_ag_replica", "collect_time", _options.SqlAgReplicaDays, nowUtc, ct);
        report.Deleted["alert_event"] = await DeleteOlderThan(db, "alert_event", "last_triggered_at", _options.AlertEventDays, nowUtc, ct, statusFilter: " AND status IN ('Closed','Resolved')");
        report.Deleted["site_risk_score_daily"] = await DeleteOlderThan(db, "site_risk_score_daily", "score_date", _options.SiteRiskScoreDays, nowUtc, ct);
        report.Deleted["site_daily_snapshot"] = await DeleteOlderThan(db, "site_daily_snapshot", "snapshot_date", _options.SiteDailySnapshotDays, nowUtc, ct);
        report.Deleted["content_db_daily_snapshot"] = await DeleteOlderThan(db, "content_db_daily_snapshot", "snapshot_date", _options.ContentDbDailySnapshotDays, nowUtc, ct);
        report.Deleted["audit_log"] = await DeleteOlderThan(db, "audit_log", "created_at", _options.AuditLogDays, nowUtc, ct);
        report.Deleted["archive_event"] = await DeleteOlderThan(db, "archive_event", "created_at", _options.ArchiveEventDays, nowUtc, ct);
        report.Deleted["ingest_batch"] = await DeleteOlderThan(db, "ingest_batch", "received_at", _options.IngestBatchDays, nowUtc, ct);
        // ULS / 事件日志：原始明细短期保留（小批+延时防自伤），汇总长保（行数小，常规批）
        report.Deleted["uls_log_raw"] = await DeleteOlderThan(db, "uls_log_raw", "timestamp", _options.UlsLogRawDays, nowUtc, ct, batchSize: _options.RawTableBatchSize, delayMs: _options.RawTableBatchDelayMs);
        report.Deleted["event_log_raw"] = await DeleteOlderThan(db, "event_log_raw", "time_created", _options.EventLogRawDays, nowUtc, ct, batchSize: _options.RawTableBatchSize, delayMs: _options.RawTableBatchDelayMs);
        report.Deleted["uls_log_summary"] = await DeleteOlderThan(db, "uls_log_summary", "bucket_start", _options.UlsLogSummaryDays, nowUtc, ct);
        return report;
    }

    private Task<int> DeleteOlderThan(MonitoringDbContext db, string table, string timeColumn, int days,
        DateTime nowUtc, CancellationToken ct, string? statusFilter = null, int? batchSize = null, int delayMs = 0)
        => days <= 0 ? Task.FromResult(0) : DeleteOlderThanThreshold(db, table, timeColumn, nowUtc.AddDays(-days), ct, statusFilter, batchSize, delayMs);

    private async Task<int> DeleteOlderThanThreshold(MonitoringDbContext db, string table, string timeColumn,
        DateTime threshold, CancellationToken ct, string? statusFilter = null, int? batchSizeOverride = null, int delayMs = 0)
    {
        var batchSize = batchSizeOverride ?? _options.BatchSize;

        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);

        // 表名/列名来自上方硬编码清单，不含外部输入；时间阈值走参数化避免格式/注入问题
        string sql;
        if (conn.GetType().Name.Contains("SqlConnection", StringComparison.OrdinalIgnoreCase))
        {
            // SQL Server: DELETE TOP (N)
            sql = $"DELETE TOP ({batchSize}) FROM [{table}] WHERE [{timeColumn}] < {{0}}{statusFilter}";
        }
        else
        {
            // SQLite: DELETE WHERE rowid IN (SELECT rowid ... LIMIT N)
            sql = $"DELETE FROM \"{table}\" WHERE rowid IN (SELECT rowid FROM \"{table}\" WHERE \"{timeColumn}\" < {{0}}{statusFilter} LIMIT {batchSize})";
        }

        var totalDeleted = 0;
        while (true)
        {
            int affected;
            try { affected = await db.Database.ExecuteSqlRawAsync(sql, new object[] { threshold }, ct); }
            catch (Exception ex)
            {
                // 表/列不存在（如精简部署）时跳过该表，但留痕便于排查
                Logger?.LogWarning(ex, "保留清理跳过表 {Table}（已删除 {Deleted} 行）", table, totalDeleted);
                break;
            }

            totalDeleted += affected;
            if (affected < batchSize) break;
            // 批间让步：在共享繁忙实例上把锁/日志吞吐还给内容库，避免连续大事务拖垮 SharePoint
            if (delayMs > 0) await Task.Delay(delayMs, ct);
        }
        return totalDeleted;
    }
}

public sealed class RetentionReport
{
    public Dictionary<string, int> Deleted { get; } = new();
    public int Total => Deleted.Values.Sum();
}
