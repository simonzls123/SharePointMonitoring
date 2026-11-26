using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 多级 rollup 降采样（设计文档 9.4 扩展）。
/// 5 分钟聚合 → 小时级 → 天级。长跨度看板/报表查 rollup 表，避免全扫 5 分钟明细；
/// 5 分钟数据到期清理后，小时/天级仍保留长期趋势。
/// 分位采用「窗口内子桶 P95/P99 最大值」（保守上界），AvgMs 按请求数加权平均（标记 Rollup 近似）。
/// 重算幂等：先删目标区间已有 rollup 再重建。
/// </summary>
public sealed class RollupJob
{
    public async Task<(int hourly, int daily)> RunAsync(MonitoringDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        var hourly = await RollupHourlyAsync(db, nowUtc, ct);
        var daily = await RollupDailyAsync(db, nowUtc, ct);
        return (hourly, daily);
    }

    /// <summary>把最近 N 小时的 5 分钟桶卷成小时桶。</summary>
    private static async Task<int> RollupHourlyAsync(MonitoringDbContext db, DateTime nowUtc, CancellationToken ct, int lookbackHours = 26)
    {
        var since = Floor(nowUtc.AddHours(-lookbackHours), TimeSpan.FromHours(1));
        var rows = await db.Request5minSummaries.Where(s => s.BucketStart >= since)
            .Select(s => new Src(Floor(s.BucketStart, TimeSpan.FromHours(1)), s.EnvironmentId, s.ServerId, s.WebApplicationId,
                s.SiteCollectionId, s.RequestType, s.RequestCount, s.Error4xxCount, s.Error5xxCount, s.Status503Count,
                s.AvgMs, s.P95Ms, s.P99Ms, s.MaxMs, s.BytesSent, s.UniqueUserCount))
            .ToListAsync(ct);
        if (rows.Count == 0) return 0;

        var existing = db.RequestHourlySummaries.Where(h => h.BucketStart >= since);
        db.RequestHourlySummaries.RemoveRange(existing);
        await db.SaveChangesAsync(ct);

        var built = 0;
        foreach (var agg in Reduce(rows))
        {
            db.RequestHourlySummaries.Add(new RequestHourlySummary
            {
                BucketStart = agg.Bucket, EnvironmentId = agg.EnvironmentId, ServerId = agg.ServerId,
                WebApplicationId = agg.WebApplicationId, SiteCollectionId = agg.SiteCollectionId, RequestType = agg.RequestType,
                RequestCount = agg.RequestCount, Error4xxCount = agg.Error4xx, Error5xxCount = agg.Error5xx, Status503Count = agg.Status503,
                AvgMs = agg.AvgMs, P95Ms = agg.P95, P99Ms = agg.P99, MaxMs = agg.Max, BytesSent = agg.Bytes, UniqueUserCount = agg.Unique
            });
            built++;
        }
        await db.SaveChangesAsync(ct);
        return built;
    }

    /// <summary>把最近 N 天的小时桶卷成天桶。</summary>
    private static async Task<int> RollupDailyAsync(MonitoringDbContext db, DateTime nowUtc, CancellationToken ct, int lookbackDays = 3)
    {
        var since = nowUtc.Date.AddDays(-lookbackDays);
        var rows = await db.RequestHourlySummaries.Where(s => s.BucketStart >= since)
            .Select(s => new Src(s.BucketStart.Date, s.EnvironmentId, s.ServerId, s.WebApplicationId,
                s.SiteCollectionId, s.RequestType, s.RequestCount, s.Error4xxCount, s.Error5xxCount, s.Status503Count,
                s.AvgMs, s.P95Ms, s.P99Ms, s.MaxMs, s.BytesSent, s.UniqueUserCount))
            .ToListAsync(ct);
        if (rows.Count == 0) return 0;

        var existing = db.RequestDailySummaries.Where(d => d.BucketStart >= since);
        db.RequestDailySummaries.RemoveRange(existing);
        await db.SaveChangesAsync(ct);

        var built = 0;
        foreach (var agg in Reduce(rows))
        {
            db.RequestDailySummaries.Add(new RequestDailySummary
            {
                BucketStart = agg.Bucket, EnvironmentId = agg.EnvironmentId, ServerId = agg.ServerId,
                WebApplicationId = agg.WebApplicationId, SiteCollectionId = agg.SiteCollectionId, RequestType = agg.RequestType,
                RequestCount = agg.RequestCount, Error4xxCount = agg.Error4xx, Error5xxCount = agg.Error5xx, Status503Count = agg.Status503,
                AvgMs = agg.AvgMs, P95Ms = agg.P95, P99Ms = agg.P99, MaxMs = agg.Max, BytesSent = agg.Bytes, UniqueUserCount = agg.Unique
            });
            built++;
        }
        await db.SaveChangesAsync(ct);
        return built;
    }

    private static IEnumerable<Agg> Reduce(List<Src> rows)
        => rows.GroupBy(r => new { r.Bucket, r.ServerId, r.SiteCollectionId, r.RequestType })
            .Select(g =>
            {
                var count = g.Sum(x => x.RequestCount);
                // AvgMs 按请求数加权；分位取窗口内最大（保守上界）
                var weighted = count > 0 ? g.Sum(x => (double)x.AvgMs * x.RequestCount) / count : 0;
                return new Agg
                {
                    Bucket = g.Key.Bucket, ServerId = g.Key.ServerId, SiteCollectionId = g.Key.SiteCollectionId, RequestType = g.Key.RequestType,
                    EnvironmentId = g.First().EnvironmentId, WebApplicationId = g.First().WebApplicationId,
                    RequestCount = count, Error4xx = g.Sum(x => x.Error4xx), Error5xx = g.Sum(x => x.Error5xx), Status503 = g.Sum(x => x.Status503),
                    AvgMs = (decimal)weighted, P95 = g.Max(x => x.P95), P99 = g.Max(x => x.P99), Max = g.Max(x => x.Max),
                    Bytes = g.Sum(x => x.Bytes), Unique = g.Max(x => x.Unique) // 唯一用户跨桶不可加，取窗口内最大作下界估计
                };
            });

    private static DateTime Floor(DateTime t, TimeSpan unit)
        => new(t.Ticks - t.Ticks % unit.Ticks, DateTimeKind.Utc);

    private readonly record struct Src(DateTime Bucket, long? EnvironmentId, long ServerId, long? WebApplicationId, long? SiteCollectionId,
        string RequestType, long RequestCount, long Error4xx, long Error5xx, long Status503, decimal AvgMs, int P95, int P99, int Max, long Bytes, int Unique);

    private sealed class Agg
    {
        public DateTime Bucket; public long? EnvironmentId; public long ServerId; public long? WebApplicationId; public long? SiteCollectionId;
        public string RequestType = ""; public long RequestCount, Error4xx, Error5xx, Status503, Bytes; public decimal AvgMs; public int P95, P99, Max, Unique;
    }
}
