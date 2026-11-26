namespace Monitoring.Domain.Models;

/// <summary>
/// IIS 用户/客户端 5 分钟聚合。所有有日志记录的请求都会进入该模型，包含成功和失败请求。
/// </summary>
public sealed class IisUserActivitySummary
{
    public DateTime BucketStart { get; set; }
    public long? EnvironmentId { get; set; }
    public long ServerId { get; set; }
    public long? WebApplicationId { get; set; }
    public long? SiteCollectionId { get; set; }
    public string Username { get; set; } = "(anonymous)";
    public string ClientIp { get; set; } = "(unknown)";
    public string ClientFamily { get; set; } = "Unknown";
    public string ClientConfidence { get; set; } = "Low";
    public string ActionGroup { get; set; } = "Other";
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
    public string? SampleUri { get; set; }
    public string? SampleUserAgent { get; set; }
}
