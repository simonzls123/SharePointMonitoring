using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Monitoring.Infrastructure.Entities;

/// <summary>发布、配置、补丁、备份和基础设施变更，用于与容量峰值异常做时间关联。</summary>
[Table("capacity_change_event")]
public class CapacityChangeEvent
{
    [Key] public long Id { get; set; }
    public DateTime OccurredUtc { get; set; }
    [MaxLength(30)] public string ChangeType { get; set; } = "Config";
    [MaxLength(200)] public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    [MaxLength(100)] public string? Owner { get; set; }
    [MaxLength(200)] public string? ExternalId { get; set; }
    [MaxLength(30)] public string Source { get; set; } = "Manual";
    [MaxLength(500)] public string? AffectedServers { get; set; }
    public long? EnvironmentId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>外部只读合成事务探针目标。探针只读少量字节，不保存业务文档内容。</summary>
[Table("availability_probe_target")]
public class AvailabilityProbeTarget
{
    [Key] public long Id { get; set; }
    [MaxLength(200)] public string Name { get; set; } = string.Empty;
    [MaxLength(1000)] public string Url { get; set; } = string.Empty;
    [MaxLength(30)] public string ProbeKind { get; set; } = "Page";
    public int ExpectedStatusMin { get; set; } = 200;
    public int ExpectedStatusMax { get; set; } = 399;
    public int TimeoutSeconds { get; set; } = 20;
    public int IntervalMinutes { get; set; } = 5;
    public bool Enabled { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    [MaxLength(500)] public string? Notes { get; set; }
}

/// <summary>一次外部 HTTP 合成探测结果，分别记录 DNS、连接、TLS、TTFB 和下载时间。</summary>
[Table("availability_probe_result")]
public class AvailabilityProbeResult
{
    [Key] public long Id { get; set; }
    public long TargetId { get; set; }
    public DateTime StartedUtc { get; set; }
    public DateTime CompletedUtc { get; set; }
    public bool Success { get; set; }
    public int? StatusCode { get; set; }
    public int? DnsMs { get; set; }
    public int? ConnectMs { get; set; }
    public int? TlsMs { get; set; }
    public int? TtfbMs { get; set; }
    public int? DownloadMs { get; set; }
    public int TotalMs { get; set; }
    public int BytesRead { get; set; }
    [MaxLength(100)] public string? ErrorCode { get; set; }
    [MaxLength(2000)] public string? ErrorMessage { get; set; }
    [MaxLength(200)] public string? ServerHeader { get; set; }
}

/// <summary>真实浏览器上报的导航/RTT 观测；默认只存聚合后的数字，不保存页面内容或输入。</summary>
[Table("client_latency_observation")]
public class ClientLatencyObservation
{
    [Key] public long Id { get; set; }
    [MaxLength(1000)] public string TargetUrl { get; set; } = string.Empty;
    [MaxLength(200)] public string? PageName { get; set; }
    public DateTime RecordedAtUtc { get; set; }
    [MaxLength(100)] public string? Browser { get; set; }
    [MaxLength(50)] public string? DeviceType { get; set; }
    public int? DnsMs { get; set; }
    public int? TtfbMs { get; set; }
    public int? DownloadMs { get; set; }
    public int? DomContentLoadedMs { get; set; }
    public int? LoadMs { get; set; }
    public int? StableMs { get; set; }
    public int? StatusCode { get; set; }
    public bool Success { get; set; }
    [MaxLength(100)] public string? ClientUser { get; set; }
    [MaxLength(1000)] public string? UserAgent { get; set; }
    [MaxLength(2000)] public string? ErrorMessage { get; set; }
}

/// <summary>Health Analyzer 当前报告明细，保留严重级别、分类、说明和处理建议。</summary>
[Table("sharepoint_health_finding")]
public class SharePointHealthFinding
{
    [Key] public long Id { get; set; }
    public long SnapshotId { get; set; }
    [MaxLength(500)] public string Title { get; set; } = string.Empty;
    [MaxLength(50)] public string? Severity { get; set; }
    [MaxLength(200)] public string? Category { get; set; }
    public string? Explanation { get; set; }
    public string? Remedy { get; set; }
    [MaxLength(50)] public string? ReportStatus { get; set; }
    [MaxLength(1000)] public string? SourceUrl { get; set; }
}

/// <summary>SharePoint 服务应用/服务实例快照，覆盖 Search、Office Online、Secure Store 等。</summary>
[Table("sharepoint_service_status")]
public class SharePointServiceStatus
{
    [Key] public long Id { get; set; }
    public long SnapshotId { get; set; }
    [MaxLength(300)] public string ServiceName { get; set; } = string.Empty;
    [MaxLength(300)] public string? ServiceType { get; set; }
    [MaxLength(50)] public string? Status { get; set; }
    public bool? Healthy { get; set; }
}

/// <summary>
/// 进程异常现场。仅在主机 CPU 或单进程 CPU 越阈值时写入，保留当时的 Top N 进程证据，
/// 供事后区分“总 CPU 高”与“某一个进程把 CPU 拉满”。</summary>
[Table("process_forensics_snapshot")]
public class ProcessForensicsSnapshot
{
    [Key] public long Id { get; set; }
    public DateTime CollectTime { get; set; }
    public long ServerId { get; set; }
    [Precision(10, 2)] public decimal? HostCpuPercent { get; set; }
    [MaxLength(300)] public string TriggerReason { get; set; } = string.Empty;
    public int ProcessCount { get; set; }
    public string ProcessesJson { get; set; } = "[]";
    public int? PrimaryProcessId { get; set; }
    [MaxLength(300)] public string? PrimaryProcessName { get; set; }
    [MaxLength(2000)] public string? PrimaryExecutablePath { get; set; }
    public string? PrimaryCommandLine { get; set; }
    [Precision(10, 2)] public decimal? PrimaryCpuPercent { get; set; }
    public long? PrimaryPrivateBytes { get; set; }
    public int? PrimaryThreadCount { get; set; }
    public DateTime? PrimaryStartUtc { get; set; }
    public int? PrimaryParentProcessId { get; set; }
    [MaxLength(2000)] public string? DumpPath { get; set; }
    public long? DumpBytes { get; set; }
    [MaxLength(100)] public string? DumpStatus { get; set; }
}
