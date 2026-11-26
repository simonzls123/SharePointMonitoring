using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Enums;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 从 5 分钟请求摘要和用户行为摘要生成容量小时数据。
/// 活跃用户按小时从 user/bucket 去重，PeakActiveUsers5m 按 5 分钟桶计数后取小时最大值。
/// </summary>
public sealed class CapacityHourlyJob
{
    public Task<int> RunRangeAsync(MonitoringDbContext db, DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
        => RunAsync(db, toUtc, ct, lookbackHours: 0, fromUtc: fromUtc, toUtc: toUtc);

    public async Task<int> RunAsync(
        MonitoringDbContext db,
        DateTime nowUtc,
        CancellationToken ct = default,
        int lookbackHours = 26,
        DateTime? fromUtc = null,
        DateTime? toUtc = null)
    {
        var since = FloorHour(fromUtc ?? nowUtc.AddHours(-lookbackHours));
        var until = toUtc.HasValue ? FloorHour(toUtc.Value) : (DateTime?)null;
        var requestQuery = db.Request5minSummaries.AsNoTracking().Where(x => x.BucketStart >= since);
        if (until.HasValue) requestQuery = requestQuery.Where(x => x.BucketStart < until.Value);
        var requestRows = await requestQuery
            .Select(x => new
            {
                x.ServerId,
                x.BucketStart,
                x.RequestType,
                x.RequestCount,
                x.P95Ms,
                x.P99Ms,
                x.Error4xxCount,
                x.Error5xxCount,
                x.Status503Count,
                x.BytesSent
            })
            .ToListAsync(ct);

        var userQuery = db.IisUserActivities.AsNoTracking()
            .Where(x => x.BucketStart >= since && x.Username != "(anonymous)");
        if (until.HasValue) userQuery = userQuery.Where(x => x.BucketStart < until.Value);
        var userRows = await userQuery
            .GroupBy(x => new { x.ServerId, x.BucketStart, x.Username })
            .Select(g => new
            {
                g.Key.ServerId,
                g.Key.BucketStart,
                g.Key.Username,
                RequestCount = g.Sum(x => x.RequestCount),
                WebDavCount = g.Sum(x => x.WebDavOperationCount),
                AutomationCount = g.Sum(x => x.IsAutomation ? x.RequestCount : 0),
                BytesReceived = g.Sum(x => x.BytesReceived)
            })
            .ToListAsync(ct);

        var qualityQuery = db.RequestQuality5mins.AsNoTracking().Where(x => x.BucketStart >= since);
        if (until.HasValue) qualityQuery = qualityQuery.Where(x => x.BucketStart < until.Value);
        var qualityRows = await qualityQuery.ToListAsync(ct);

        if (requestRows.Count == 0 && userRows.Count == 0 && qualityRows.Count == 0) return 0;
        var serverIds = requestRows.Select(x => x.ServerId)
            .Concat(userRows.Select(x => x.ServerId))
            .Concat(qualityRows.Select(x => x.ServerId))
            .Distinct()
            .ToList();

        var requestHourly = requestRows
            .GroupBy(x => new { x.ServerId, Bucket = FloorHour(x.BucketStart) })
            .ToDictionary(g => (g.Key.ServerId, g.Key.Bucket), g => g.ToList());
        var requestBuckets = requestRows
            .GroupBy(x => new { x.ServerId, x.BucketStart })
            .ToDictionary(
                g => (g.Key.ServerId, g.Key.BucketStart),
                g => g.Where(x => x.RequestType != RequestType.Static.ToString())
                    .Sum(x => x.RequestCount) / 300d);
        // Dynamic RPS must exclude 401/auth handshakes and static assets. The
        // request summary has no 401 split, so prefer request_quality_5min.
        var dynamicBuckets = qualityRows
            .GroupBy(x => new { x.ServerId, x.BucketStart })
            .ToDictionary(
                g => (g.Key.ServerId, g.Key.BucketStart),
                g => g.Sum(x => x.DynamicRequestCount) / 300d);
        var userBuckets = userRows
            .GroupBy(x => new { x.ServerId, x.BucketStart })
            .ToDictionary(g => (g.Key.ServerId, g.Key.BucketStart), g => g.Select(x => x.Username).Distinct().Count());
        var userHourly = userRows
            .GroupBy(x => new { x.ServerId, Bucket = FloorHour(x.BucketStart) })
            .ToDictionary(g => (g.Key.ServerId, g.Key.Bucket), g => g.ToList());
        var qualityHourly = qualityRows
            .GroupBy(x => new { x.ServerId, Bucket = FloorHour(x.BucketStart) })
            .ToDictionary(g => (g.Key.ServerId, g.Key.Bucket), g => g.ToList());

        var aggregated = new List<CapacityHourly>();
        foreach (var serverId in serverIds)
        {
            var requestServers = requestHourly.Where(x => x.Key.ServerId == serverId).ToList();
            var userServers = userHourly.Where(x => x.Key.ServerId == serverId).ToList();
            var qualityServers = qualityHourly.Where(x => x.Key.ServerId == serverId).ToList();
            var hours = requestServers.Select(x => x.Key.Bucket)
                .Concat(userServers.Select(x => x.Key.Bucket))
                .Concat(qualityServers.Select(x => x.Key.Bucket))
                .Where(x => !until.HasValue || x < until.Value)
                .Distinct()
                .OrderBy(x => x);

            foreach (var hour in hours)
            {
                var requestGroup = requestServers.FirstOrDefault(x => x.Key.Bucket == hour).Value;
                var userGroup = userServers.FirstOrDefault(x => x.Key.Bucket == hour).Value;
                var qualityGroup = qualityServers.FirstOrDefault(x => x.Key.Bucket == hour).Value;
                var requestCount = requestGroup?.Sum(x => x.RequestCount) ?? 0;
                var dynamicCount = qualityGroup?.Sum(x => x.DynamicRequestCount)
                    ?? requestGroup?.Where(x => x.RequestType != RequestType.Static.ToString())
                        .Sum(x => x.RequestCount) ?? 0;
                var hourBuckets = requestBuckets
                    .Where(x => x.Key.ServerId == serverId &&
                                x.Key.BucketStart >= hour &&
                                x.Key.BucketStart < hour.AddHours(1))
                    .Select(x => x.Value)
                    .ToList();
                var dynamicHourBuckets = dynamicBuckets
                    .Where(x => x.Key.ServerId == serverId &&
                                x.Key.BucketStart >= hour &&
                                x.Key.BucketStart < hour.AddHours(1))
                    .Select(x => x.Value)
                    .ToList();
                var activeUserCount = userGroup?.Select(x => x.Username).Distinct().Count() ?? 0;
                var peakUsers = userBuckets
                    .Where(x => x.Key.ServerId == serverId &&
                                x.Key.BucketStart >= hour &&
                                x.Key.BucketStart < hour.AddHours(1))
                    .Select(x => x.Value)
                    .DefaultIfEmpty(0)
                    .Max();

                aggregated.Add(new CapacityHourly
                {
                    BucketStart = hour,
                    ServerId = serverId,
                    ActiveUserCount = activeUserCount,
                    PeakActiveUsers5m = peakUsers,
                    RequestCount = requestCount,
                    DynamicRequestCount = dynamicCount,
                    PeakRps = (decimal)Math.Round(
                        dynamicHourBuckets.Count > 0
                            ? dynamicHourBuckets.Max()
                            : hourBuckets.DefaultIfEmpty(0).Max(), 3),
                    AverageRps = (decimal)Math.Round(dynamicCount / 3600d, 3),
                    P95Ms = requestGroup?.Max(x => x.P95Ms) ?? 0,
                    P99Ms = requestGroup?.Max(x => x.P99Ms) ?? 0,
                    P50Ms = qualityGroup?.Max(x => x.P50Ms) ?? 0,
                    P75Ms = qualityGroup?.Max(x => x.P75Ms) ?? 0,
                    Slow1sCount = qualityGroup?.Sum(x => x.Slow1sCount) ?? 0,
                    Slow3sCount = qualityGroup?.Sum(x => x.Slow3sCount) ?? 0,
                    Slow5sCount = qualityGroup?.Sum(x => x.Slow5sCount) ?? 0,
                    StaticRequestCount = qualityGroup?.Sum(x => x.StaticRequestCount) ?? 0,
                    Auth401Count = qualityGroup?.Sum(x => x.Auth401Count) ?? 0,
                    FileSizeSmallCount = qualityGroup?.Sum(x => x.FileSizeSmallCount) ?? 0,
                    FileSize1To10MbCount = qualityGroup?.Sum(x => x.FileSize1To10MbCount) ?? 0,
                    FileSize10To100MbCount = qualityGroup?.Sum(x => x.FileSize10To100MbCount) ?? 0,
                    FileSizeOver100MbCount = qualityGroup?.Sum(x => x.FileSizeOver100MbCount) ?? 0,
                    Error4xxCount = requestGroup?.Sum(x => x.Error4xxCount) ?? 0,
                    Error5xxCount = requestGroup?.Sum(x => x.Error5xxCount) ?? 0,
                    Status503Count = requestGroup?.Sum(x => x.Status503Count) ?? 0,
                    BytesSent = requestGroup?.Sum(x => x.BytesSent) ?? 0,
                    BytesReceived = userGroup?.Sum(x => x.BytesReceived) ?? 0,
                    WebDavOperationCount = userGroup?.Sum(x => x.WebDavCount) ?? 0,
                    AutomationRequestCount = userGroup?.Sum(x => x.AutomationCount) ?? 0
                });
            }
        }

        var existingQuery = db.CapacityHourlies.Where(x => x.BucketStart >= since);
        if (until.HasValue) existingQuery = existingQuery.Where(x => x.BucketStart < until.Value);
        var existing = existingQuery;
        db.CapacityHourlies.RemoveRange(existing);
        await db.SaveChangesAsync(ct);
        db.CapacityHourlies.AddRange(aggregated);
        await db.SaveChangesAsync(ct);
        return aggregated.Count;
    }

    private static DateTime FloorHour(DateTime value)
        => new(value.Ticks - value.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);
}
