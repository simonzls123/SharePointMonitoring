using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>SQL 实例 1 分钟指标卷成小时桶；保留 P95/最大值供容量限制层判断。</summary>
public sealed class SqlPerfHourlyJob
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
        var query = db.SqlPerfs.AsNoTracking().Where(x => x.CollectTime >= since);
        if (until.HasValue) query = query.Where(x => x.CollectTime < until.Value);
        var rows = await query.ToListAsync(ct);
        if (rows.Count == 0) return 0;

        var aggregated = rows
            .GroupBy(x => new { x.SqlServerId, Bucket = FloorHour(x.CollectTime) })
            .Select(g =>
            {
                var cpu = g.Where(x => x.CpuPercent.HasValue).Select(x => (double)x.CpuPercent!.Value).ToList();
                var batch = g.Where(x => x.BatchRequestsPerSec.HasValue).Select(x => (double)x.BatchRequestsPerSec!.Value).ToList();
                return new SqlPerfHourly
                {
                    BucketStart = g.Key.Bucket,
                    SqlServerId = g.Key.SqlServerId,
                    SampleCount = g.Count(),
                    CpuAvg = Average(g.Select(x => x.CpuPercent)),
                    CpuP95 = Percentile(g.Select(x => x.CpuPercent), 0.95),
                    CpuMax = g.Where(x => x.CpuPercent.HasValue).Select(x => x.CpuPercent).Max(),
                    MemoryUsedAvgMb = g.Any(x => x.MemoryUsedMb.HasValue)
                        ? (long)g.Where(x => x.MemoryUsedMb.HasValue).Average(x => x.MemoryUsedMb!.Value)
                        : null,
                    BatchRequestsAvg = Average(g.Select(x => x.BatchRequestsPerSec)),
                    BatchRequestsP95 = Percentile(g.Select(x => x.BatchRequestsPerSec), 0.95),
                    TransactionsAvg = Average(g.Select(x => x.TransactionsPerSec)),
                    CompilationsAvg = Average(g.Select(x => x.CompilationsPerSec)),
                    RecompilationsAvg = Average(g.Select(x => x.RecompilationsPerSec)),
                    BufferCacheHitRatioAvg = Average(g.Select(x => x.BufferCacheHitRatio)),
                    PageLifeExpectancyMinSec = g.Any(x => x.PageLifeExpectancySec.HasValue)
                        ? g.Where(x => x.PageLifeExpectancySec.HasValue).Min(x => x.PageLifeExpectancySec)
                        : null,
                    PageLifeExpectancyAvgSec = g.Any(x => x.PageLifeExpectancySec.HasValue)
                        ? (long)g.Where(x => x.PageLifeExpectancySec.HasValue).Average(x => x.PageLifeExpectancySec!.Value)
                        : null,
                    UserConnectionsAvg = g.Any(x => x.UserConnections.HasValue)
                        ? (int)g.Where(x => x.UserConnections.HasValue).Average(x => x.UserConnections!.Value)
                        : null,
                    UserConnectionsPeak = g.Any(x => x.UserConnections.HasValue)
                        ? g.Where(x => x.UserConnections.HasValue).Max(x => x.UserConnections)
                        : null,
                    LockWaitsP95 = Percentile(g.Select(x => x.LockWaitsPerSec), 0.95),
                    LatchWaitsP95 = Percentile(g.Select(x => x.LatchWaitsPerSec), 0.95),
                    HostCpuAvg = Average(g.Select(x => x.HostCpuPercent)),
                    HostCpuP95 = Percentile(g.Select(x => x.HostCpuPercent), 0.95),
                    PhysicalMemoryMb = g.Where(x => x.PhysicalMemoryMb.HasValue)
                        .Select(x => x.PhysicalMemoryMb).Max(),
                    AvailablePhysicalMemoryMinMb = g.Where(x => x.AvailablePhysicalMemoryMb.HasValue)
                        .Select(x => x.AvailablePhysicalMemoryMb).Min(),
                    AvailablePhysicalMemoryAvgPercent = Average(g.Select(x =>
                        x.AvailablePhysicalMemoryMb.HasValue && x.PhysicalMemoryMb is > 0
                            ? (decimal?)Math.Round(x.AvailablePhysicalMemoryMb.Value * 100m / x.PhysicalMemoryMb.Value, 2)
                            : null))
                };
            })
            .ToList();

        var existingQuery = db.SqlPerfHourlies.Where(x => x.BucketStart >= since);
        if (until.HasValue) existingQuery = existingQuery.Where(x => x.BucketStart < until.Value);
        db.SqlPerfHourlies.RemoveRange(existingQuery);
        await db.SaveChangesAsync(ct);
        db.SqlPerfHourlies.AddRange(aggregated);
        await db.SaveChangesAsync(ct);
        return aggregated.Count;
    }

    private static decimal? Average(IEnumerable<decimal?> values)
    {
        var present = values.Where(x => x.HasValue).Select(x => x!.Value).ToList();
        return present.Count == 0 ? null : Math.Round(present.Average(), 2);
    }

    private static decimal? Percentile(IEnumerable<decimal?> values, double percentile)
    {
        var present = values.Where(x => x.HasValue).Select(x => (double)x!.Value).ToList();
        if (present.Count == 0) return null;
        present.Sort();
        var rank = (int)Math.Ceiling(present.Count * percentile);
        return (decimal?)Math.Round(present[Math.Clamp(rank - 1, 0, present.Count - 1)], 2);
    }

    private static DateTime FloorHour(DateTime value)
        => new(value.Ticks - value.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);
}
