using Monitoring.Domain.Models;

namespace Monitoring.Domain.Rules;

/// <summary>
/// 第一阶段内置预警规则。对应设计文档 11.2。
/// 固定阈值规则的阈值为指标绝对值；基线类规则（*_BASELINE）的阈值语义为
/// 「高于同时段基线中位数的倍数」，基线由 Worker 的 BaselineCalculationJob 每日计算。
/// </summary>
public static class BuiltInAlertRules
{
    public static IReadOnlyList<AlertRuleDefinition> GetDefaults() => new List<AlertRuleDefinition>
    {
        // —— IIS / API ——
        new() { RuleCode = "ASPNET_REQUESTS_QUEUED", RuleName = "ASP.NET 请求排队", ScopeType = "Server",
            MetricName = "aspnet_requests_queued", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 0, RedThreshold = 100, DurationMinutes = 5, Unit = "count" },

        new() { RuleCode = "PAGE_P95_SLOW", RuleName = "页面慢请求 P95", ScopeType = "Site",
            MetricName = "page_p95_ms", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 2000, RedThreshold = 5000, DurationMinutes = 1, Unit = "ms" },

        new() { RuleCode = "API_P95_SLOW", RuleName = "API 慢请求 P95", ScopeType = "Site",
            MetricName = "api_p95_ms", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 1000, RedThreshold = 3000, DurationMinutes = 1, Unit = "ms" },

        new() { RuleCode = "HTTP_5XX_RATE", RuleName = "HTTP 5xx 错误率", ScopeType = "Site",
            MetricName = "http_5xx_ratio", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 0.01, RedThreshold = 0.05, DurationMinutes = 1, Unit = "ratio" },

        new() { RuleCode = "HTTP_503", RuleName = "HTTP 503 服务不可用", ScopeType = "Site",
            MetricName = "status_503_count", Comparison = ThresholdComparison.GreaterOrEqual,
            YellowThreshold = 1, RedThreshold = 5, DurationMinutes = 1, Unit = "count" },

        // —— 基线类（阈值 = 高于同时段基线中位数的倍数）——
        new() { RuleCode = "IIS_CONN_BASELINE", RuleName = "IIS 连接数高于同时段基线", ScopeType = "Server",
            MetricName = "iis_current_connections", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 2, RedThreshold = 5, DurationMinutes = 5, Unit = "倍" },

        new() { RuleCode = "PAGE_REQ_BASELINE", RuleName = "页面请求量高于同时段基线", ScopeType = "Site",
            MetricName = "page_request_count", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 2, RedThreshold = 3, DurationMinutes = 5, Unit = "倍" },

        // —— IIS 用户/工具批量行为（按滚动 10 分钟窗口）——
        new() { RuleCode = "WEBDAV_BULK", RuleName = "WebDAV 批量操作", ScopeType = "UserActivity",
            MetricName = "webdav_operations_10m", Comparison = ThresholdComparison.GreaterOrEqual,
            YellowThreshold = 300, RedThreshold = 1000, DurationMinutes = 1, Unit = "次/10分钟" },

        new() { RuleCode = "BULK_WRITE", RuleName = "用户批量写操作", ScopeType = "UserActivity",
            MetricName = "write_operations_10m", Comparison = ThresholdComparison.GreaterOrEqual,
            YellowThreshold = 30, RedThreshold = 100, DurationMinutes = 1, Unit = "次/10分钟" },

        new() { RuleCode = "AUTOMATION_BURST", RuleName = "自动化工具高频访问", ScopeType = "UserActivity",
            MetricName = "automation_requests_10m", Comparison = ThresholdComparison.GreaterOrEqual,
            YellowThreshold = 500, RedThreshold = 2000, DurationMinutes = 1, Unit = "次/10分钟" },

        new() { RuleCode = "BULK_DOWNLOAD_BYTES", RuleName = "用户批量下行流量", ScopeType = "UserActivity",
            MetricName = "bytes_sent_10m", Comparison = ThresholdComparison.GreaterOrEqual,
            YellowThreshold = 2147483648, RedThreshold = 10737418240, DurationMinutes = 1, Unit = "bytes/10分钟" },

        // —— SQL ——
        new() { RuleCode = "SQL_BLOCKING_DURATION", RuleName = "SQL 阻塞持续", ScopeType = "DB",
            MetricName = "blocked_sessions", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 0, DurationMinutes = 5, Unit = "count" },

        new() { RuleCode = "SQL_BLOCKING_CHAIN", RuleName = "SQL 阻塞链过长", ScopeType = "DB",
            MetricName = "max_blocking_seconds", Comparison = ThresholdComparison.GreaterThan,
            RedThreshold = 60, DurationMinutes = 1, Unit = "s" },

        new() { RuleCode = "SQL_DEADLOCK", RuleName = "SQL 死锁", ScopeType = "DB",
            MetricName = "deadlock_count", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 0, DurationMinutes = 1, Unit = "count" },

        new() { RuleCode = "SQL_DATA_READ_LATENCY", RuleName = "数据文件读延迟", ScopeType = "DB",
            MetricName = "data_read_latency_ms", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 15, RedThreshold = 50, DurationMinutes = 1, Unit = "ms" },

        new() { RuleCode = "SQL_LOG_WRITE_LATENCY", RuleName = "日志文件写延迟", ScopeType = "DB",
            MetricName = "log_write_latency_ms", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 15, RedThreshold = 50, DurationMinutes = 1, Unit = "ms" },

        new() { RuleCode = "SQL_TEMPDB_USAGE", RuleName = "TempDB 使用率", ScopeType = "DB",
            MetricName = "tempdb_used_percent", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 70, RedThreshold = 85, DurationMinutes = 1, Unit = "%" },

        new() { RuleCode = "SQL_LOG_USAGE", RuleName = "日志文件使用率", ScopeType = "DB",
            MetricName = "log_used_percent", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 70, RedThreshold = 85, DurationMinutes = 1, Unit = "%" },

        // 现场缺口（2026-09-23）：内置 33 条规则里**没有任何备份规则** ——
        // 实测内容库 WSS_Content 处于 FULL 恢复模型、**从来没有过完整备份**（所以连 BACKUP LOG 都被 SQL 拒绝），
        // 事务日志一路涨到 94% 才被 SQL_LOG_USAGE 报出来。备份是最后一层防线，必须单独有规则。
        // 阈值按"每日一次完整备份"的常规运维约定：超过 26 小时黄、超过 50 小时红；
        // **从来没备份过**按"无限大"处理（直接红）。
        new() { RuleCode = "SQL_BACKUP_AGE", RuleName = "数据库备份过期/缺失", ScopeType = "DB",
            MetricName = "backup_age_hours", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 26, RedThreshold = 50, DurationMinutes = 1, Unit = "小时" },

        new() { RuleCode = "SQL_AG_UNHEALTHY", RuleName = "AlwaysOn AG 副本不健康", ScopeType = "DB",
            MetricName = "ag_unhealthy_replicas", Comparison = ThresholdComparison.GreaterOrEqual,
            YellowThreshold = 1, RedThreshold = 1, DurationMinutes = 1, Unit = "个" },

        // —— 容量 ——
        new() { RuleCode = "CONTENT_DB_SIZE", RuleName = "Content DB 容量", ScopeType = "DB",
            MetricName = "data_size_gb", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 160, RedThreshold = 200, DurationMinutes = 1, Unit = "GB" },

        new() { RuleCode = "SITE_SIZE", RuleName = "Site Collection 容量", ScopeType = "Site",
            MetricName = "storage_gb", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 80, RedThreshold = 150, DurationMinutes = 1, Unit = "GB" },

        new() { RuleCode = "DISK_FREE", RuleName = "磁盘剩余空间", ScopeType = "Server",
            MetricName = "disk_free_percent", Comparison = ThresholdComparison.LessThan,
            YellowThreshold = 20, RedThreshold = 10, DurationMinutes = 1, Unit = "%" },

        new() { RuleCode = "WFE_DISK_LATENCY", RuleName = "WFE 磁盘延迟", ScopeType = "Server",
            MetricName = "wfe_disk_latency_ms", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 20, RedThreshold = 50, DurationMinutes = 5, Unit = "ms" },

        new() { RuleCode = "NIC_UTILIZATION", RuleName = "WFE 网卡利用率", ScopeType = "Server",
            MetricName = "nic_utilization_percent", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 50, RedThreshold = 70, DurationMinutes = 5, Unit = "%" },

        new() { RuleCode = "REQUESTS_REJECTED", RuleName = "ASP.NET 请求拒绝", ScopeType = "Server",
            MetricName = "aspnet_requests_rejected_delta", Comparison = ThresholdComparison.GreaterOrEqual,
            YellowThreshold = 1, RedThreshold = 5, DurationMinutes = 1, Unit = "count" },

        // —— 服务器资源 ——
        new() { RuleCode = "CPU_HIGH", RuleName = "CPU 使用率过高", ScopeType = "Server",
            MetricName = "cpu_percent", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 75, RedThreshold = 85, DurationMinutes = 5, Unit = "%" },

        new() { RuleCode = "SQL_CPU_HIGH", RuleName = "SQL CPU 使用率过高", ScopeType = "SQL",
            MetricName = "sql_cpu_percent", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 70, RedThreshold = 85, DurationMinutes = 5, Unit = "%" },

        new() { RuleCode = "PROCESS_CPU_HIGH", RuleName = "单进程 CPU 过高", ScopeType = "Server",
            MetricName = "process_cpu_percent", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 60, RedThreshold = 85, DurationMinutes = 1, Unit = "%" },

        new() { RuleCode = "MEMORY_LOW", RuleName = "可用内存过低", ScopeType = "Server",
            MetricName = "memory_available_percent", Comparison = ThresholdComparison.LessThan,
            YellowThreshold = 20, RedThreshold = 10, DurationMinutes = 1, Unit = "%" },

        // —— SharePoint 健康 ——
        new() { RuleCode = "HEALTH_CRITICAL", RuleName = "Health Analyzer Critical", ScopeType = "Server",
            MetricName = "health_critical_count", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 0, DurationMinutes = 1, Unit = "count" },

        new() { RuleCode = "TIMER_JOB_FAILED", RuleName = "Timer Job 失败", ScopeType = "Server",
            MetricName = "timer_job_failed_count", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 0, DurationMinutes = 1, Unit = "count" },

        // —— Agent 失联（阈值 = 未上报心跳的分钟数）。心跳返回即解除（恢复确认 1 周期）——
        new() { RuleCode = "AGENT_OFFLINE", RuleName = "Agent 心跳失联", ScopeType = "Server",
            MetricName = "heartbeat_silence_minutes", Comparison = ThresholdComparison.GreaterOrEqual,
            YellowThreshold = 5, RedThreshold = 15, DurationMinutes = 1, RecoveryPeriods = 1, Unit = "分钟" },

        // —— 归档系统（PRD v3 R10-5：心跳中断 / 扫描停滞 / 复核失败率 / 归档失败率 / 存储不可用 / 打开错误）——
        new() { RuleCode = "ARCHIVE_AGENT_OFFLINE", RuleName = "归档 Agent 心跳中断", ScopeType = "Archive",
            MetricName = "archive_agent_silence_minutes", Comparison = ThresholdComparison.GreaterOrEqual,
            YellowThreshold = 10, RedThreshold = 30, DurationMinutes = 1, RecoveryPeriods = 1, Unit = "分钟" },

        new() { RuleCode = "ARCHIVE_SCAN_STALLED", RuleName = "归档扫描停滞", ScopeType = "Archive",
            MetricName = "archive_scan_running_minutes", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 60, RedThreshold = 180, DurationMinutes = 1, RecoveryPeriods = 1, Unit = "分钟" },

        new() { RuleCode = "ARCHIVE_REVIEW_REJECT_RATE", RuleName = "归档复核失败率", ScopeType = "Archive",
            MetricName = "archive_review_reject_ratio", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 0.30, RedThreshold = 0.60, DurationMinutes = 5, Unit = "ratio" },

        new() { RuleCode = "ARCHIVE_JOB_FAIL_RATE", RuleName = "归档任务失败率", ScopeType = "Archive",
            MetricName = "archive_job_fail_ratio", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 0.20, RedThreshold = 0.50, DurationMinutes = 5, Unit = "ratio" },

        new() { RuleCode = "ARCHIVE_STORAGE_UNAVAILABLE", RuleName = "归档存储不可用", ScopeType = "Archive",
            MetricName = "archive_storage_error_count", Comparison = ThresholdComparison.GreaterOrEqual,
            YellowThreshold = 1, RedThreshold = 3, DurationMinutes = 1, Unit = "count" },

        new() { RuleCode = "ARCHIVE_OPEN_ERROR_RATE", RuleName = "归档打开错误率", ScopeType = "Archive",
            MetricName = "archive_open_error_ratio", Comparison = ThresholdComparison.GreaterThan,
            YellowThreshold = 0.10, RedThreshold = 0.30, DurationMinutes = 5, Unit = "ratio" },
    };
}
