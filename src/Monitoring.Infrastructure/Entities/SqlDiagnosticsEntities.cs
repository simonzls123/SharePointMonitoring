using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Monitoring.Infrastructure.Entities;

/// <summary>
/// sql_top_query 表（设计文档 7.3 扩展）。按 query_hash 聚合的 Top 资源消耗查询（对标 DPA/SQL Monitor）。
/// 来自 sys.dm_exec_query_stats + sys.dm_exec_sql_text + sys.dm_exec_query_plan。
/// </summary>
[Table("sql_top_query")]
public class SqlTopQuery
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long SqlServerId { get; set; }
    [MaxLength(64)] public string QueryHash { get; set; } = string.Empty;
    [MaxLength(200)] public string? DatabaseName { get; set; }
    public long ExecutionCount { get; set; }
    public long TotalWorkerTimeMs { get; set; }   // 累计 CPU
    public long TotalElapsedTimeMs { get; set; }
    public long TotalLogicalReads { get; set; }
    public long TotalLogicalWrites { get; set; }
    public long AvgWorkerTimeMs { get; set; }
    public long AvgElapsedTimeMs { get; set; }
    /// <summary>SQL 文本（截断）。</summary>
    public string? SqlText { get; set; }
    /// <summary>执行计划 XML（仅对 Top N 捕获，截断）。</summary>
    public string? QueryPlanXml { get; set; }
}

/// <summary>
/// sql_index_health 表（设计文档 7.3 扩展）。索引健康：缺失索引收益 / 碎片率 / 未使用索引。
/// 来自 dm_db_missing_index_* / dm_db_index_physical_stats(采样) / dm_db_index_usage_stats。
/// </summary>
[Table("sql_index_health")]
public class SqlIndexHealth
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long SqlServerId { get; set; }
    [MaxLength(200)] public string? DatabaseName { get; set; }
    /// <summary>Missing / Fragmented / Unused / StaleStats。</summary>
    [MaxLength(30)] public string Kind { get; set; } = string.Empty;
    [MaxLength(400)] public string? ObjectName { get; set; }
    [MaxLength(400)] public string? IndexName { get; set; }
    /// <summary>缺失索引的预估收益分；碎片项为碎片率%；统计信息项为距上次更新天数。</summary>
    [Precision(18, 2)] public decimal Metric { get; set; }
    public string? Detail { get; set; }
}

/// <summary>
/// sql_ag_replica 表（设计文档 7.3 扩展）。AlwaysOn 可用性组副本状态与 send/redo 队列。
/// 来自 sys.dm_hadr_database_replica_states + sys.availability_replicas + sys.dm_hadr_availability_replica_states。
/// </summary>
[Table("sql_ag_replica")]
public class SqlAgReplica
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long SqlServerId { get; set; }
    [MaxLength(200)] public string? AgName { get; set; }
    [MaxLength(200)] public string? ReplicaServer { get; set; }
    [MaxLength(200)] public string? DatabaseName { get; set; }
    [MaxLength(50)] public string? Role { get; set; }            // PRIMARY/SECONDARY
    [MaxLength(50)] public string? SynchronizationState { get; set; } // SYNCHRONIZED/SYNCHRONIZING/NOT SYNCHRONIZING
    [MaxLength(50)] public string? SynchronizationHealth { get; set; } // HEALTHY/PARTIALLY_HEALTHY/NOT_HEALTHY
    public long SendQueueKb { get; set; }
    public long RedoQueueKb { get; set; }
    /// <summary>估算数据丢失（秒），来自 last_commit_time 差。</summary>
    public int? EstimatedDataLossSeconds { get; set; }
}
