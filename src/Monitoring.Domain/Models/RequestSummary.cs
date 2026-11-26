using Monitoring.Domain.Enums;

namespace Monitoring.Domain.Models;

/// <summary>5 分钟请求聚合结果。对应 request_5min_summary 表与设计文档 10.1。</summary>
public sealed class RequestSummary
{
    public DateTime BucketStart { get; set; }
    public long? EnvironmentId { get; set; }
    public long ServerId { get; set; }
    public long? WebApplicationId { get; set; }
    public long? SiteCollectionId { get; set; }
    public RequestType RequestType { get; set; }

    public long RequestCount { get; set; }
    public long Error4xxCount { get; set; }
    public long Error5xxCount { get; set; }
    public long Status503Count { get; set; }
    public double AvgMs { get; set; }
    public int P50Ms { get; set; }
    public int P75Ms { get; set; }
    public int P95Ms { get; set; }
    public int P99Ms { get; set; }
    public int MaxMs { get; set; }
    public long Slow1sCount { get; set; }
    public long Slow3sCount { get; set; }
    public long Slow5sCount { get; set; }
    public long StaticRequestCount { get; set; }
    public long Auth401Count { get; set; }
    public long DynamicRequestCount { get; set; }
    public long FileSizeSmallCount { get; set; }
    public long FileSize1To10MbCount { get; set; }
    public long FileSize10To100MbCount { get; set; }
    public long FileSizeOver100MbCount { get; set; }
    public long BytesSent { get; set; }
    public int UniqueUserCount { get; set; }

    public PercentileQuality PercentileQuality { get; set; } = PercentileQuality.Exact;
}
