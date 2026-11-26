using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Monitoring.Infrastructure.Entities;

/// <summary>site_daily_snapshot 表（设计文档 9.2 / 12.x）。</summary>
[Table("site_daily_snapshot")]
public class SiteDailySnapshot
{
    [Key] public long Id { get; set; }
    public DateTime SnapshotDate { get; set; }
    public long SiteCollectionId { get; set; }
    public long? ContentDatabaseId { get; set; }
    public long StorageBytes { get; set; }
    public long Growth1dBytes { get; set; }
    public long Growth30dBytes { get; set; }
    public long DocumentCount { get; set; }
    public int LibraryCount { get; set; }
    public int ListCount { get; set; }
    public long VersionBytes { get; set; }
    public long RecycleBinBytes { get; set; }
    public DateTime? LastContentModified { get; set; }
    public long RequestCount30d { get; set; }
    public int ActiveUser30d { get; set; }
    public long SlowRequestCount30d { get; set; }
    [Precision(10, 2)] public decimal RiskScore { get; set; }
    [MaxLength(100)] public string? Recommendation { get; set; }
    public string? RecommendationReason { get; set; }
}

/// <summary>content_db_daily_snapshot 表。</summary>
[Table("content_db_daily_snapshot")]
public class ContentDbDailySnapshot
{
    [Key] public long Id { get; set; }
    public DateTime SnapshotDate { get; set; }
    public long ContentDatabaseId { get; set; }
    public long DataSizeBytes { get; set; }
    public long LogSizeBytes { get; set; }
    public int SiteCount { get; set; }
    public long? LargestSiteId { get; set; }
    [Precision(10, 4)] public decimal LargestSiteRatio { get; set; }
    public long Growth30dBytes { get; set; }
    public long Projected90dBytes { get; set; }
    public int? BackupDurationMin { get; set; }
    [MaxLength(30)] public string RiskLevel { get; set; } = "Normal";

    /// <summary>预计还有多少天触及红线（200GB）；null 表示当前不增长或已超限。</summary>
    public int? DaysToRedThreshold { get; set; }
}

/// <summary>iis_request_raw 表。明细量大，保留 7-30 天，长期只保留聚合。</summary>
[Table("iis_request_raw")]
public class IisRequestRaw
{
    [Key] public long Id { get; set; }
    public long ServerId { get; set; }
    public DateTime RequestTime { get; set; }
    [MaxLength(200)] public string? CsHost { get; set; }
    [MaxLength(20)] public string? CsMethod { get; set; }
    [MaxLength(2000)] public string UriStem { get; set; } = string.Empty;
    // 默认明文（内网定位用）；MaskSensitiveData=true 时存 SHA256 hash。列名去 Hash 后缀以符语义。
    [MaxLength(2000)] public string? UriQuery { get; set; }
    [MaxLength(256)] public string? Username { get; set; }
    [MaxLength(100)] public string? ClientIp { get; set; }
    [MaxLength(1000)] public string? UserAgent { get; set; }
    [MaxLength(2000)] public string? Referer { get; set; }
    /// <summary>识别出的用户动作：Download/Upload/Delete/Search/PageView/CsomCall/ProjectServerOp 等。</summary>
    [MaxLength(30)] public string? Action { get; set; }
    public int StatusCode { get; set; }
    public int SubStatus { get; set; }
    public long Win32Status { get; set; }
    public long BytesSent { get; set; }
    public long BytesReceived { get; set; }
    public int TimeTakenMs { get; set; }
    [MaxLength(50)] public string? RequestType { get; set; }
    public long? SiteCollectionId { get; set; }
    [MaxLength(200)] public string LineKey { get; set; } = string.Empty;
    /// <summary>
    /// 是否异常请求（慢/错误/敏感动作）。聚合基于全量 raw，但保留分级：
    /// 正常行(false)聚合后短保留(数小时)，异常行(true)长保留(数十天)可追溯——避免明细海量长期堆积。
    /// </summary>
    public bool IsAnomaly { get; set; }
}

/// <summary>
/// request_5min_summary 表。Agent 高流量模式会把同一窗口分片上报；中心幂等累加计数，
/// 跨片分位和唯一用户数标记为 Approximate。
/// </summary>
[Table("request_5min_summary")]
public class Request5minSummary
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
    [MaxLength(20)] public string PercentileQuality { get; set; } = "Exact";
}

/// <summary>请求体验质量分片：P50/P75、慢请求阈值计数、静态/401/大文件分口径。</summary>
[Table("request_quality_5min")]
public class RequestQuality5min
{
    [Key] public long Id { get; set; }
    public DateTime BucketStart { get; set; }
    public long ServerId { get; set; }
    public long? WebApplicationId { get; set; }
    public long? SiteCollectionId { get; set; }
    [MaxLength(50)] public string RequestType { get; set; } = string.Empty;
    public long RequestCount { get; set; }
    public long DynamicRequestCount { get; set; }
    public long StaticRequestCount { get; set; }
    public long Auth401Count { get; set; }
    [Precision(10, 2)] public decimal AvgMs { get; set; }
    public int P50Ms { get; set; }
    public int P75Ms { get; set; }
    public int P95Ms { get; set; }
    public int P99Ms { get; set; }
    public int MaxMs { get; set; }
    public long Slow1sCount { get; set; }
    public long Slow3sCount { get; set; }
    public long Slow5sCount { get; set; }
    public long FileSizeSmallCount { get; set; }
    public long FileSize1To10MbCount { get; set; }
    public long FileSize10To100MbCount { get; set; }
    public long FileSizeOver100MbCount { get; set; }
    [MaxLength(20)] public string PercentileQuality { get; set; } = "Exact";
}

/// <summary>
/// IIS 用户/客户端 5 分钟聚合。统计口径为全部 IIS 记录，成功、401、4xx、5xx 均不会被过滤。
/// 同一窗口可能由 Agent 分片上报，中心按 GroupKey 幂等累加。
/// </summary>
[Table("iis_user_activity_5min")]
public class IisUserActivity5min
{
    [Key] public long Id { get; set; }
    [MaxLength(64)] public string GroupKey { get; set; } = string.Empty;
    public DateTime BucketStart { get; set; }
    public long? EnvironmentId { get; set; }
    public long ServerId { get; set; }
    public long? WebApplicationId { get; set; }
    public long? SiteCollectionId { get; set; }
    [MaxLength(256)] public string Username { get; set; } = "(anonymous)";
    [MaxLength(100)] public string ClientIp { get; set; } = "(unknown)";
    [MaxLength(50)] public string ClientFamily { get; set; } = "Unknown";
    [MaxLength(20)] public string ClientConfidence { get; set; } = "Low";
    [MaxLength(50)] public string ActionGroup { get; set; } = "Other";
    public bool IsWebDav { get; set; }
    public bool IsAutomation { get; set; }
    public long RequestCount { get; set; }
    public long SuccessCount { get; set; }
    public long FailureCount { get; set; }
    public long Error4xxCount { get; set; }
    public long Error5xxCount { get; set; }
    public long WebDavOperationCount { get; set; }
    public long WriteOperationCount { get; set; }
    public int DistinctUriCount { get; set; }
    public long BytesSent { get; set; }
    public long BytesReceived { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    [MaxLength(2000)] public string? SampleUri { get; set; }
    [MaxLength(1000)] public string? SampleUserAgent { get; set; }
}

/// <summary>sql_connection_1min 表。</summary>
[Table("sql_connection_1min")]
public class SqlConnection1min
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long SqlServerId { get; set; }
    [MaxLength(200)] public string? DatabaseName { get; set; }
    [MaxLength(200)] public string? HostName { get; set; }
    [MaxLength(200)] public string? LoginName { get; set; }
    [MaxLength(400)] public string? ProgramName { get; set; }
    [MaxLength(50)] public string? Status { get; set; }
    public int ConnectionCount { get; set; }
}

/// <summary>sql_request_1min 表。</summary>
[Table("sql_request_1min")]
public class SqlRequest1min
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long SqlServerId { get; set; }
    [MaxLength(200)] public string? DatabaseName { get; set; }
    public int ActiveRequests { get; set; }
    public int BlockedSessions { get; set; }
    public int MaxBlockingSeconds { get; set; }
    public long TotalCpuMs { get; set; }
    public long TotalElapsedMs { get; set; }
    public long TotalReads { get; set; }
    public long TotalWrites { get; set; }
}

/// <summary>sql_wait_delta_5min 表。</summary>
[Table("sql_wait_delta_5min")]
public class SqlWaitDelta5min
{
    [Key] public long Id { get; set; }
    public DateTime BucketStart { get; set; }
    public long SqlServerId { get; set; }
    [MaxLength(120)] public string WaitType { get; set; } = string.Empty;
    public long WaitingTasksDelta { get; set; }
    public long WaitTimeMsDelta { get; set; }
    public long SignalWaitTimeMsDelta { get; set; }
}

/// <summary>sql_file_io_1min 表。</summary>
[Table("sql_file_io_1min")]
public class SqlFileIo1min
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long SqlServerId { get; set; }
    [MaxLength(200)] public string? DatabaseName { get; set; }
    [MaxLength(20)] public string FileType { get; set; } = string.Empty;
    [MaxLength(1000)] public string? PhysicalName { get; set; }
    [Precision(10, 2)] public decimal ReadLatencyMs { get; set; }
    [Precision(10, 2)] public decimal WriteLatencyMs { get; set; }
    public long SizeOnDiskBytes { get; set; }
}

/// <summary>server_perf_1min 表。</summary>
[Table("server_perf_1min")]
public class ServerPerf1min
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long ServerId { get; set; }
    [Precision(10, 2)] public decimal CpuPercent { get; set; }
    [Precision(10, 2)] public decimal ProcessorQueueLength { get; set; }
    public long MemoryAvailableMb { get; set; }
    [Precision(10, 2)] public decimal MemoryAvailablePercent { get; set; }
    [Precision(10, 2)] public decimal DiskFreePercentMin { get; set; }
    public int IisCurrentConnections { get; set; }
    public int AspnetRequestsQueued { get; set; }
    public int AspnetRequestWaitTimeMs { get; set; }
}

/// <summary>主机级 WFE 容量明细。高级计数器缺失时保留 NULL，不能用 0 伪装健康。</summary>
[Table("server_perf_detail_1min")]
public class ServerPerfDetail1min
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long ServerId { get; set; }
    [Precision(10, 2)] public decimal? DiskReadLatencyMs { get; set; }
    [Precision(10, 2)] public decimal? DiskWriteLatencyMs { get; set; }
    [Precision(10, 2)] public decimal? DiskReadIops { get; set; }
    [Precision(10, 2)] public decimal? DiskWriteIops { get; set; }
    [Precision(10, 2)] public decimal? DiskQueueLength { get; set; }
    [Precision(18, 2)] public decimal? NicRxBytesPerSec { get; set; }
    [Precision(18, 2)] public decimal? NicTxBytesPerSec { get; set; }
    [Precision(10, 2)] public decimal? NicUtilizationPercent { get; set; }
    [Precision(10, 2)] public decimal? AspnetRequestsPerSec { get; set; }
    [Precision(10, 2)] public decimal? AspnetRequestsExecuting { get; set; }
    public long? AspnetRequestsRejectedDelta { get; set; }
    [Precision(10, 2)] public decimal? GcTimePercent { get; set; }
    [Precision(10, 2)] public decimal? PagesPerSec { get; set; }
    [Precision(10, 2)] public decimal? PageFaultsPerSec { get; set; }
    /// <summary>逐卷剩余空间 JSON；缺失时为 NULL，不能把未知卷伪装成 100%。</summary>
    public string? DiskVolumesJson { get; set; }
    /// <summary>按 CPU 排序的 Top 5 进程，用于解释主机 CPU 峰值。</summary>
    public string? TopProcessesJson { get; set; }
}

/// <summary>每个 IIS 应用池/w3wp 的进程级资源，支持定位单站点工作进程饱和。</summary>
[Table("w3wp_process_1min")]
public class W3wpProcess1min
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long ServerId { get; set; }
    [MaxLength(200)] public string AppPoolName { get; set; } = "(unknown)";
    public int? ProcessId { get; set; }
    [MaxLength(100)] public string ProcessInstance { get; set; } = string.Empty;
    [Precision(10, 2)] public decimal? CpuPercent { get; set; }
    public long? PrivateBytes { get; set; }
    public long? WorkingSetBytes { get; set; }
    public int? ThreadCount { get; set; }
    public int? HandleCount { get; set; }
    [Precision(10, 2)] public decimal? GcTimePercent { get; set; }
}

/// <summary>SQL Server 实例容量指标（1 分钟），来自 sys.dm_os_performance_counters。</summary>
[Table("sql_perf_1min")]
public class SqlPerf1min
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long SqlServerId { get; set; }
    [Precision(10, 2)] public decimal? CpuPercent { get; set; }
    public long? MemoryUsedMb { get; set; }
    [Precision(18, 2)] public decimal? BatchRequestsPerSec { get; set; }
    [Precision(18, 2)] public decimal? TransactionsPerSec { get; set; }
    [Precision(18, 2)] public decimal? CompilationsPerSec { get; set; }
    [Precision(18, 2)] public decimal? RecompilationsPerSec { get; set; }
    [Precision(10, 2)] public decimal? BufferCacheHitRatio { get; set; }
    public long? PageLifeExpectancySec { get; set; }
    public int? UserConnections { get; set; }
    [Precision(18, 2)] public decimal? LockWaitsPerSec { get; set; }
    [Precision(18, 2)] public decimal? LatchWaitsPerSec { get; set; }
    /// <summary>SQL 主机 CPU，不把 SQL Server 进程 CPU 误当成整台主机 CPU。</summary>
    [Precision(10, 2)] public decimal? HostCpuPercent { get; set; }
    public long? PhysicalMemoryMb { get; set; }
    public long? AvailablePhysicalMemoryMb { get; set; }
    /// <summary>SQL 主机卷容量 JSON（卷名、总/可用字节）。</summary>
    public string? VolumeMetricsJson { get; set; }
}
