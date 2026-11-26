using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Aggregation;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 5 分钟 IIS 请求聚合（设计文档 10.1 / 16）。
/// 将 iis_request_raw 明细按 server/site/type/5 分钟窗口聚合为 request_5min_summary。
/// 复用 Domain 的 RequestAggregator 保证分位口径一致。窗口内幂等重算。
/// </summary>
public sealed class MetricAggregationJob
{
    private readonly RequestAggregator _aggregator = new();

    public async Task<int> RunAsync(MonitoringDbContext db, DateTime windowStartUtc, DateTime windowEndUtc, CancellationToken ct = default)
    {
        var raws = await db.IisRequestRaws
            .Where(r => r.RequestTime >= windowStartUtc && r.RequestTime < windowEndUtc)
            .ToListAsync(ct);
        if (raws.Count == 0) return 0;

        // 删除该范围已有聚合，保证重算幂等
        var existing = db.Request5minSummaries.Where(s => s.BucketStart >= windowStartUtc && s.BucketStart < windowEndUtc);
        db.Request5minSummaries.RemoveRange(existing);
        await db.SaveChangesAsync(ct);

        var total = 0;
        foreach (var byServer in raws.GroupBy(r => r.ServerId))
        {
            var records = byServer.Select(ToRecord).ToList();
            var summaries = _aggregator.Aggregate(records, byServer.Key);
            foreach (var s in summaries)
            {
                db.Request5minSummaries.Add(new Request5minSummary
                {
                    BucketStart = s.BucketStart,
                    EnvironmentId = s.EnvironmentId,
                    ServerId = s.ServerId,
                    WebApplicationId = s.WebApplicationId,
                    SiteCollectionId = s.SiteCollectionId,
                    RequestType = s.RequestType.ToString(),
                    RequestCount = s.RequestCount,
                    Error4xxCount = s.Error4xxCount,
                    Error5xxCount = s.Error5xxCount,
                    Status503Count = s.Status503Count,
                    AvgMs = (decimal)s.AvgMs,
                    P95Ms = s.P95Ms,
                    P99Ms = s.P99Ms,
                    MaxMs = s.MaxMs,
                    BytesSent = s.BytesSent,
                    UniqueUserCount = s.UniqueUserCount,
                    PercentileQuality = s.PercentileQuality.ToString()
                });
                total++;
            }
        }

        await db.SaveChangesAsync(ct);
        return total;
    }

    private static IisLogRecord ToRecord(IisRequestRaw r)
    {
        var type = Enum.TryParse<RequestType>(r.RequestType, out var t) ? t : RequestType.Other;
        var tags = RequestTag.None;
        if (r.BytesSent >= 52_428_800) tags |= RequestTag.LargeDownload;
        return new IisLogRecord
        {
            RequestTimeUtc = r.RequestTime,
            UriStem = r.UriStem,
            StatusCode = r.StatusCode,
            TimeTakenMs = r.TimeTakenMs,
            BytesSent = r.BytesSent,
            Username = r.Username,
            SiteCollectionId = r.SiteCollectionId,
            Classification = new RequestClassification(type, tags)
        };
    }
}
