using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Monitoring.Infrastructure.Entities;

/// <summary>event_log_raw 表（设计文档 7.1.8）。Windows Event Log 增量采集。</summary>
[Table("event_log_raw")]
public class EventLogRaw
{
    [Key] public long Id { get; set; }
    public long ServerId { get; set; }
    public DateTime TimeCreated { get; set; }
    [MaxLength(100)] public string LogName { get; set; } = string.Empty;
    public int EventId { get; set; }
    [MaxLength(200)] public string? Provider { get; set; }
    public byte Level { get; set; } // 1=Critical 2=Error 3=Warning
    [MaxLength(200)] public string? MachineName { get; set; }
    public string? Message { get; set; }
    [MaxLength(64)] public string? CorrelationActivityId { get; set; }
    [MaxLength(200)] public string LineKey { get; set; } = string.Empty;
}

/// <summary>uls_log_raw 表（设计文档 7.2.10）。SharePoint ULS 增量采集（已合并重复）。</summary>
[Table("uls_log_raw")]
public class UlsLogRaw
{
    [Key] public long Id { get; set; }
    public long ServerId { get; set; }
    public DateTime Timestamp { get; set; }
    [MaxLength(200)] public string? Process { get; set; }
    [MaxLength(200)] public string? Product { get; set; }
    [MaxLength(200)] public string? Category { get; set; }
    [MaxLength(30)] public string? Level { get; set; }
    [MaxLength(64)] public string? CorrelationId { get; set; }
    public string? Message { get; set; }
    [MaxLength(100)] public string? ServerName { get; set; }
    public int OccurrenceCount { get; set; } = 1;
    [MaxLength(200)] public string LineKey { get; set; } = string.Empty;
}

/// <summary>app_pool_status 表（设计文档 7.1.7）。IIS 应用池状态。</summary>
[Table("app_pool_status")]
public class AppPoolStatusRow
{
    [Key] public long Id { get; set; }
    public long ServerId { get; set; }
    public DateTime CollectTime { get; set; }
    [MaxLength(200)] public string Name { get; set; } = string.Empty;
    [MaxLength(30)] public string State { get; set; } = string.Empty;
    public int? ProcessId { get; set; }
    public DateTime? LastRecycleUtc { get; set; }
    public int UnplannedRecycleCount24h { get; set; }
}

/// <summary>windows_service_status 表（设计文档 7.4）。关键 Windows 服务状态。</summary>
[Table("windows_service_status")]
public class WindowsServiceStatusRow
{
    [Key] public long Id { get; set; }
    public long ServerId { get; set; }
    public DateTime CollectTime { get; set; }
    [MaxLength(200)] public string ServiceName { get; set; } = string.Empty;
    [MaxLength(300)] public string? DisplayName { get; set; }
    [MaxLength(30)] public string Status { get; set; } = string.Empty;
}

/// <summary>sql_deadlock_1min 表（设计文档 7.3.6）。SQL 死锁事件。</summary>
[Table("sql_deadlock_1min")]
public class SqlDeadlock1min
{
    [Key] public long Id { get; set; }
    public DateTime EventTime { get; set; }
    public long SqlServerId { get; set; }
    [MaxLength(200)] public string? DatabaseName { get; set; }
    public int VictimProcess { get; set; }
    [MaxLength(400)] public string? Application { get; set; }
    [MaxLength(200)] public string? HostName { get; set; }
    public string? InputBuffer { get; set; }
}

/// <summary>sql_tempdb_1min 表（设计文档 7.3.10）。TempDB 使用率。</summary>
[Table("sql_tempdb_1min")]
public class SqlTempDb1min
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long SqlServerId { get; set; }
    public long TotalSizeBytes { get; set; }
    public long UsedBytes { get; set; }
    public long VersionStoreBytes { get; set; }
    public long UserObjectsBytes { get; set; }
    public long InternalObjectsBytes { get; set; }
    [Precision(10, 2)] public decimal UsedPercent { get; set; }
}

/// <summary>sql_database_log_1min 表（R4：DatabaseCapacity/LogUsage，SQL_LOG_USAGE 数据源）。</summary>
[Table("sql_database_log_1min")]
public class SqlDatabaseLog1min
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long SqlServerId { get; set; }
    [MaxLength(200)] public string DatabaseName { get; set; } = string.Empty;
    public long LogSizeBytes { get; set; }
    public long LogUsedBytes { get; set; }
    [Precision(10, 2)] public decimal LogUsedPercent { get; set; }
}

/// <summary>sql_backup_history 表（设计文档 7.3.11）。备份历史。</summary>
[Table("sql_backup_history")]
public class SqlBackupHistory
{
    [Key] public long Id { get; set; }
    public long SqlServerId { get; set; }
    [MaxLength(200)] public string DatabaseName { get; set; } = string.Empty;
    public DateTime BackupStart { get; set; }
    public DateTime BackupFinish { get; set; }
    public int DurationMinutes { get; set; }
    [MaxLength(20)] public string Type { get; set; } = string.Empty; // D/L/I
    public long BackupSize { get; set; }
    public long? CompressedSize { get; set; }
}
