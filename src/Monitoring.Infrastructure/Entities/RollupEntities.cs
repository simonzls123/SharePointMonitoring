using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Monitoring.Infrastructure.Entities;

/// <summary>
/// request_hourly_summary 表：5 分钟聚合的小时级 rollup（多级降采样，设计文档 9.4 扩展）。
/// 长跨度查询走此表避免全扫 5 分钟明细；5 分钟数据到期清理后，小时/天级 rollup 仍保留长期趋势。
/// 分位为「窗口内 5 分钟 P95/P99 的最大值」（保守上界），AvgMs 为按请求数加权平均；
/// 精确可合并分位需落直方图，标记 PercentileQuality=Rollup 以示近似。
/// </summary>
[Table("request_hourly_summary")]
public class RequestHourlySummary
{
    [Key] public long Id { get; set; }
    public DateTime BucketStart { get; set; }
    public long? EnvironmentId { get; set; }
    public long ServerId { get; set; }
    public long? WebApplicationId { get; set; }
    public long? SiteCollectionId { get; set; }
    [MaxLength(50)] public string RequestType { get; set; } = string.Empty;
    public long RequestCount { get; set; }
    public long Error4xxCount { get; set; }
    public long Error5xxCount { get; set; }
    public long Status503Count { get; set; }
    [Precision(10, 2)] public decimal AvgMs { get; set; }
    public int P95Ms { get; set; }
    public int P99Ms { get; set; }
    public int MaxMs { get; set; }
    public long BytesSent { get; set; }
    public int UniqueUserCount { get; set; }
    [MaxLength(20)] public string PercentileQuality { get; set; } = "Rollup";
}

/// <summary>request_daily_summary 表：天级 rollup（由小时级再卷积）。语义同 hourly。</summary>
[Table("request_daily_summary")]
public class RequestDailySummary
{
    [Key] public long Id { get; set; }
    public DateTime BucketStart { get; set; }
    public long? EnvironmentId { get; set; }
    public long ServerId { get; set; }
    public long? WebApplicationId { get; set; }
    public long? SiteCollectionId { get; set; }
    [MaxLength(50)] public string RequestType { get; set; } = string.Empty;
    public long RequestCount { get; set; }
    public long Error4xxCount { get; set; }
    public long Error5xxCount { get; set; }
    public long Status503Count { get; set; }
    [Precision(10, 2)] public decimal AvgMs { get; set; }
    public int P95Ms { get; set; }
    public int P99Ms { get; set; }
    public int MaxMs { get; set; }
    public long BytesSent { get; set; }
    public int UniqueUserCount { get; set; }
    [MaxLength(20)] public string PercentileQuality { get; set; } = "Rollup";
}

/// <summary>
/// dirty_aggregation_window 表：晚到/乱序数据回补（设计文档 8 扩展）。
/// 采集明细入库时，把其所属 5 分钟窗口标记为脏；回补任务重算这些窗口，避免窗口关闭后晚到数据永久缺失。
/// </summary>
[Table("dirty_aggregation_window")]
public class DirtyAggregationWindow
{
    [Key] public long Id { get; set; }
    /// <summary>5 分钟窗口起点（UTC，对齐 5 分钟）。</summary>
    public DateTime BucketStart { get; set; }
    public DateTime MarkedAt { get; set; }
    public bool Processed { get; set; }
}

/// <summary>
/// aggregation_checkpoint 表：聚合执行水位。记录已成功聚合到的 5 分钟桶，
/// 用于 Worker 重启后回补宕机期间漏算的窗口（缺口检测）。
/// </summary>
[Table("aggregation_checkpoint")]
public class AggregationCheckpoint
{
    [Key] public int Id { get; set; }
    public DateTime LastAggregatedBucket { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// uls_log_summary 表：ULS 诊断日志的 5 分钟降采样汇总（回答"能不能算好再插入"）。
/// 维度 = server × Area(product 列) × Category × Level × 5 分钟桶。趋势/看板/告警查此表，
/// 而非全扫 uls_log_raw 海量明细；原始行只为错误类短期保留供下钻（见 DataRetentionJob）。
/// event_count = sum(occurrence_count)（agent 端 ReadIncremental 已按 Correlation|Category|Message 合并计数）。
/// distinct_correlation_count = 【本桶内】distinct correlation 数（多少个不同请求受影响）；
///   跨 agent/跨桶不可精确再聚合——agent 端聚合模式下中心对各 agent 本桶值求和=上界近似，不做跨桶 distinct。
/// 属性名固定：FirstSeenUtc/LastSeenUtc（勿写 FirstSeenUTC——连续大写会被 snake_case 约定拆成 first_seen_u_t_c，
///   与 sql/18 硬编码列名 first_seen_utc 不符，导致双 Provider 列名漂移）。
/// </summary>
[Table("uls_log_summary")]
public class UlsLogSummary
{
    [Key] public long Id { get; set; }
    /// <summary>5 分钟窗口起点（UTC，对齐 5 分钟）。</summary>
    public DateTime BucketStart { get; set; }
    public long ServerId { get; set; }
    [MaxLength(100)] public string? ServerName { get; set; }
    /// <summary>ULS Area（如 "SharePoint Foundation"），承载 Product 语义。</summary>
    [MaxLength(200)] public string? Product { get; set; }
    [MaxLength(200)] public string? Category { get; set; }
    [MaxLength(30)] public string Level { get; set; } = string.Empty;
    public long EventCount { get; set; }
    public int DistinctCorrelationCount { get; set; }
    [MaxLength(4000)] public string? SampleMessage { get; set; }
    [MaxLength(64)] public string? SampleCorrelationId { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
}
