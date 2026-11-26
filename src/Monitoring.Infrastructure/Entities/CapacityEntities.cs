using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Monitoring.Infrastructure.Entities;

/// <summary>
/// 服务器性能小时汇总。由 Worker 从 server_perf_1min 重算，供长期容量趋势使用。
/// </summary>
[Table("server_perf_hourly")]
public class ServerPerfHourly
{
    [Key]
    public long Id { get; set; }
    public DateTime BucketStart { get; set; }
    public long ServerId { get; set; }
    public int SampleCount { get; set; }
    [Precision(10, 2)] public decimal CpuAvg { get; set; }
    [Precision(10, 2)] public decimal CpuP95 { get; set; }
    [Precision(10, 2)] public decimal CpuMax { get; set; }
    [Precision(10, 2)] public decimal ProcessorQueueAvg { get; set; }
    [Precision(10, 2)] public decimal ProcessorQueueP95 { get; set; }
    public long MemoryAvailableMinMb { get; set; }
    [Precision(10, 2)] public decimal MemoryAvailableAvgPercent { get; set; }
    [Precision(10, 2)] public decimal DiskFreeMinPercent { get; set; }
    public int IisConnectionsAvg { get; set; }
    public int IisConnectionsPeak { get; set; }
    public int AspnetRequestsQueuedP95 { get; set; }
    public int AspnetRequestWaitMsP95 { get; set; }
    [Precision(10, 2)] public decimal? DiskReadLatencyMsP95 { get; set; }
    [Precision(10, 2)] public decimal? DiskWriteLatencyMsP95 { get; set; }
    [Precision(10, 2)] public decimal? DiskReadIopsAvg { get; set; }
    [Precision(10, 2)] public decimal? DiskWriteIopsAvg { get; set; }
    [Precision(10, 2)] public decimal? NicUtilizationPercentP95 { get; set; }
    [Precision(10, 2)] public decimal? AspnetRequestsPerSecAvg { get; set; }
    [Precision(10, 2)] public decimal? AspnetRequestsExecutingP95 { get; set; }
    public long? AspnetRequestsRejectedTotal { get; set; }
    [Precision(10, 2)] public decimal? GcTimePercentP95 { get; set; }
    [Precision(10, 2)] public decimal? PagesPerSecAvg { get; set; }
    [Precision(10, 2)] public decimal? W3wpCpuPercentP95 { get; set; }
    public long? W3wpPrivateBytesMax { get; set; }
    public int? W3wpThreadsMax { get; set; }
}

/// <summary>
/// 容量小时汇总。ActiveUserCount 为小时内去重业务用户数，PeakActiveUsers5m 为
/// 该小时内最大 5 分钟窗口用户数；RPS 只使用 5 分钟请求摘要，不存放原始明细。
/// </summary>
[Table("capacity_hourly")]
public class CapacityHourly
{
    [Key]
    public long Id { get; set; }
    public DateTime BucketStart { get; set; }
    public long ServerId { get; set; }
    public int ActiveUserCount { get; set; }
    public int PeakActiveUsers5m { get; set; }
    public long RequestCount { get; set; }
    public long DynamicRequestCount { get; set; }
    [Precision(18, 3)] public decimal PeakRps { get; set; }
    [Precision(18, 3)] public decimal AverageRps { get; set; }
    public int P95Ms { get; set; }
    public int P99Ms { get; set; }
    public int P50Ms { get; set; }
    public int P75Ms { get; set; }
    public long Slow1sCount { get; set; }
    public long Slow3sCount { get; set; }
    public long Slow5sCount { get; set; }
    public long StaticRequestCount { get; set; }
    public long Auth401Count { get; set; }
    public long FileSizeSmallCount { get; set; }
    public long FileSize1To10MbCount { get; set; }
    public long FileSize10To100MbCount { get; set; }
    public long FileSizeOver100MbCount { get; set; }
    public long Error4xxCount { get; set; }
    public long Error5xxCount { get; set; }
    public long Status503Count { get; set; }
    public long BytesSent { get; set; }
    public long BytesReceived { get; set; }
    public long WebDavOperationCount { get; set; }
    public long AutomationRequestCount { get; set; }
}

/// <summary>SQL Server 实例容量小时汇总，供容量驾驶舱判断 SQL 限制层。</summary>
[Table("sql_perf_hourly")]
public class SqlPerfHourly
{
    [Key] public long Id { get; set; }
    public DateTime BucketStart { get; set; }
    public long SqlServerId { get; set; }
    public int SampleCount { get; set; }
    [Precision(10, 2)] public decimal? CpuAvg { get; set; }
    [Precision(10, 2)] public decimal? CpuP95 { get; set; }
    [Precision(10, 2)] public decimal? CpuMax { get; set; }
    public long? MemoryUsedAvgMb { get; set; }
    [Precision(18, 2)] public decimal? BatchRequestsAvg { get; set; }
    [Precision(18, 2)] public decimal? BatchRequestsP95 { get; set; }
    [Precision(18, 2)] public decimal? TransactionsAvg { get; set; }
    [Precision(18, 2)] public decimal? CompilationsAvg { get; set; }
    [Precision(18, 2)] public decimal? RecompilationsAvg { get; set; }
    [Precision(10, 2)] public decimal? BufferCacheHitRatioAvg { get; set; }
    public long? PageLifeExpectancyMinSec { get; set; }
    public long? PageLifeExpectancyAvgSec { get; set; }
    public int? UserConnectionsAvg { get; set; }
    public int? UserConnectionsPeak { get; set; }
    [Precision(18, 2)] public decimal? LockWaitsP95 { get; set; }
    [Precision(18, 2)] public decimal? LatchWaitsP95 { get; set; }
    [Precision(10, 2)] public decimal? HostCpuAvg { get; set; }
    [Precision(10, 2)] public decimal? HostCpuP95 { get; set; }
    public long? PhysicalMemoryMb { get; set; }
    public long? AvailablePhysicalMemoryMinMb { get; set; }
    [Precision(10, 2)] public decimal? AvailablePhysicalMemoryAvgPercent { get; set; }
}

/// <summary>SharePoint 平台小时健康快照：从真实事件日志、ULS、服务和应用池状态派生。</summary>
[Table("sharepoint_health_hourly")]
public class SharePointHealthHourly
{
    [Key] public long Id { get; set; }
    public DateTime BucketStart { get; set; }
    public long ServerId { get; set; }
    public int HealthAnalyzerCriticalCount { get; set; }
    public int HealthAnalyzerWarningCount { get; set; }
    public int TimerJobFailureCount { get; set; }
    public int SearchErrorCount { get; set; }
    public int UlsUnexpectedCount { get; set; }
    public int AppPoolUnplannedRecycleCount { get; set; }
    public bool? WfeServiceHealthy { get; set; }
    public bool? SearchServiceHealthy { get; set; }
    public bool? DistributedCacheHealthy { get; set; }
    [MaxLength(30)] public string? SearchCrawlStatus { get; set; }
    public int? SearchCrawlDurationMinutes { get; set; }
    public int? SearchQueryErrorCount { get; set; }
    public int? SearchCrawlErrorCount { get; set; }
    public bool? OfficeOnlineHealthy { get; set; }
    [MaxLength(20)] public string Status { get; set; } = "UNKNOWN";
    [MaxLength(500)] public string? Reason { get; set; }
}

/// <summary>
/// 农场侧 Access.Collector 通过 SharePoint Server Object Model 采集的平台健康快照。
/// Health Analyzer 来自中央管理站点的 SPHealthReportsList，Timer Job 来自 SPJobHistory，
/// Search/Distributed Cache/WFE 来自 SPServiceInstance。保留 NULL 表示该源不可用。
/// </summary>
[Table("sharepoint_health_snapshot")]
public class SharePointHealthSnapshot
{
    [Key] public long Id { get; set; }
    [MaxLength(100)] public string CollectorId { get; set; } = string.Empty;
    [MaxLength(200)] public string MachineName { get; set; } = string.Empty;
    [MaxLength(100)] public string? FarmId { get; set; }
    public long? ServerNodeId { get; set; }
    public DateTime CollectedAtUtc { get; set; }
    public int? HealthAnalyzerCriticalCount { get; set; }
    public int? HealthAnalyzerWarningCount { get; set; }
    public int? HealthAnalyzerSuccessCount { get; set; }
    public int? TimerJobFailureCount { get; set; }
    public int? TimerJobSucceededCount { get; set; }
    public int? TimerJobHistoryCount { get; set; }
    public bool? WfeServiceHealthy { get; set; }
    public bool? SearchServiceHealthy { get; set; }
    public bool? DistributedCacheHealthy { get; set; }
    [MaxLength(30)] public string? SearchCrawlStatus { get; set; }
    public int? SearchCrawlDurationMinutes { get; set; }
    public int? SearchQueryErrorCount { get; set; }
    public int? SearchCrawlErrorCount { get; set; }
    public bool? OfficeOnlineHealthy { get; set; }
    [MaxLength(200)] public string? OfficeOnlineStatus { get; set; }
    [MaxLength(30)] public string? SearchServiceStatus { get; set; }
    [MaxLength(30)] public string? DistributedCacheStatus { get; set; }
    [MaxLength(2000)] public string? Reasons { get; set; }
}

/// <summary>
/// Worker 自身心跳（单行，Id=1）。用于区分“Worker 停摆导致聚合停更”和“业务空闲/采集器失败”。
/// </summary>
[Table("worker_heartbeat")]
public class WorkerHeartbeat
{
    [Key] public long Id { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    [MaxLength(30)] public string Status { get; set; } = "Running";
    [MaxLength(50)] public string? Version { get; set; }
}

/// <summary>容量压测档案。记录真实执行场景和目标规模，不把模拟结果写入历史趋势。</summary>
[Table("load_test_run")]
public class LoadTestRun
{
    [Key] public long Id { get; set; }
    [MaxLength(200)] public string Name { get; set; } = string.Empty;
    [MaxLength(1000)] public string TargetUrl { get; set; } = string.Empty;
    public string? ScenarioJson { get; set; }
    public int TargetConcurrentUsers { get; set; }
    [MaxLength(30)] public string Status { get; set; } = "Draft";
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    [MaxLength(100)] public string? CreatedBy { get; set; }
    public string? Notes { get; set; }
    [MaxLength(100)] public string? TestedVersion { get; set; }
    [MaxLength(1000)] public string? SiteUrl { get; set; }
    [MaxLength(500)] public string? ContentLibrary { get; set; }
    [MaxLength(200)] public string? Bottleneck { get; set; }
    public string? Conclusion { get; set; }
}

/// <summary>压测分档结果；每档必须记录实际 RPS、SLI、错误率和当时资源曲线摘要。</summary>
[Table("load_test_step")]
public class LoadTestStep
{
    [Key] public long Id { get; set; }
    public long RunId { get; set; }
    public int PercentOfTarget { get; set; }
    public int Concurrency { get; set; }
    public int DurationSeconds { get; set; }
    /// <summary>实际负载窗口（UTC）。用于把 SLI 与同期 WFE/SQL 资源曲线绑定。</summary>
    public DateTime? StartedUtc { get; set; }
    public DateTime? FinishedUtc { get; set; }
    public long RequestCount { get; set; }
    public long ErrorCount { get; set; }
    [Precision(18, 3)] public decimal RpsAvg { get; set; }
    public int P50Ms { get; set; }
    public int P75Ms { get; set; }
    public int P95Ms { get; set; }
    public int P99Ms { get; set; }
    [Precision(10, 2)] public decimal? WfeCpuP95 { get; set; }
    [Precision(10, 2)] public decimal? SqlCpuP95 { get; set; }
    [MaxLength(30)] public string Status { get; set; } = "Unknown";
    public string? Notes { get; set; }
}
