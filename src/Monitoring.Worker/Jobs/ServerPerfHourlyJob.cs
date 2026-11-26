using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 把服务器 1 分钟性能数据卷成小时桶。保留均值、P95 和最大值，给容量趋势使用，
/// 避免页面直接扫描 90 天的 server_perf_1min。
/// </summary>
public sealed class ServerPerfHourlyJob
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
        var query = db.ServerPerfs.AsNoTracking().Where(x => x.CollectTime >= since);
        if (until.HasValue) query = query.Where(x => x.CollectTime < until.Value);
        var rows = await query
            .Select(x => new
            {
                x.ServerId,
                x.CollectTime,
                x.CpuPercent,
                x.ProcessorQueueLength,
                x.MemoryAvailableMb,
                x.MemoryAvailablePercent,
                x.DiskFreePercentMin,
                x.IisCurrentConnections,
                x.AspnetRequestsQueued,
                x.AspnetRequestWaitTimeMs
            })
            .ToListAsync(ct);
        if (rows.Count == 0) return 0;

        var detailQuery = db.ServerPerfDetails.AsNoTracking().Where(x => x.CollectTime >= since);
        if (until.HasValue) detailQuery = detailQuery.Where(x => x.CollectTime < until.Value);
        var details = await detailQuery.ToListAsync(ct);

        var processQuery = db.W3wpProcesses.AsNoTracking().Where(x => x.CollectTime >= since);
        if (until.HasValue) processQuery = processQuery.Where(x => x.CollectTime < until.Value);
        var processes = await processQuery.ToListAsync(ct);
        var detailsByHour = details
            .GroupBy(x => new { x.ServerId, Bucket = FloorHour(x.CollectTime) })
            .ToDictionary(g => (g.Key.ServerId, g.Key.Bucket), g => g.ToList());
        var processesByHour = processes
            .GroupBy(x => new { x.ServerId, Bucket = FloorHour(x.CollectTime) })
            .ToDictionary(g => (g.Key.ServerId, g.Key.Bucket), g => g.ToList());

        var aggregated = rows
            .GroupBy(x => new { x.ServerId, Bucket = FloorHour(x.CollectTime) })
            .Select(g =>
            {
                var cpu = g.Select(x => (double)x.CpuPercent).ToList();
                var queue = g.Select(x => (double)x.ProcessorQueueLength).ToList();
                detailsByHour.TryGetValue((g.Key.ServerId, g.Key.Bucket), out var detailGroup);
                processesByHour.TryGetValue((g.Key.ServerId, g.Key.Bucket), out var processGroup);
                detailGroup ??= new List<ServerPerfDetail1min>();
                processGroup ??= new List<W3wpProcess1min>();
                return new ServerPerfHourly
                {
                    BucketStart = g.Key.Bucket,
                    ServerId = g.Key.ServerId,
                    SampleCount = g.Count(),
                    CpuAvg = (decimal)Math.Round(g.Average(x => (double)x.CpuPercent), 2),
                    CpuP95 = (decimal)Math.Round(Percentile(cpu, 0.95), 2),
                    CpuMax = g.Max(x => x.CpuPercent),
                    ProcessorQueueAvg = (decimal)Math.Round(g.Average(x => (double)x.ProcessorQueueLength), 2),
                    ProcessorQueueP95 = (decimal)Math.Round(Percentile(queue, 0.95), 2),
                    MemoryAvailableMinMb = g.Min(x => x.MemoryAvailableMb),
                    MemoryAvailableAvgPercent = (decimal)Math.Round(g.Average(x => (double)x.MemoryAvailablePercent), 2),
                    DiskFreeMinPercent = g.Min(x => x.DiskFreePercentMin),
                    IisConnectionsAvg = (int)Math.Round(g.Average(x => (double)x.IisCurrentConnections)),
                    IisConnectionsPeak = g.Max(x => x.IisCurrentConnections),
                    AspnetRequestsQueuedP95 = (int)Math.Round(Percentile(g.Select(x => (double)x.AspnetRequestsQueued).ToList(), 0.95)),
                    AspnetRequestWaitMsP95 = (int)Math.Round(Percentile(g.Select(x => (double)x.AspnetRequestWaitTimeMs).ToList(), 0.95)),
                    DiskReadLatencyMsP95 = PercentileNullable(detailGroup.Select(x => x.DiskReadLatencyMs), 0.95),
                    DiskWriteLatencyMsP95 = PercentileNullable(detailGroup.Select(x => x.DiskWriteLatencyMs), 0.95),
                    DiskReadIopsAvg = AverageNullable(detailGroup.Select(x => x.DiskReadIops)),
                    DiskWriteIopsAvg = AverageNullable(detailGroup.Select(x => x.DiskWriteIops)),
                    NicUtilizationPercentP95 = PercentileNullable(detailGroup.Select(x => x.NicUtilizationPercent), 0.95),
                    AspnetRequestsPerSecAvg = AverageNullable(detailGroup.Select(x => x.AspnetRequestsPerSec)),
                    AspnetRequestsExecutingP95 = PercentileNullable(detailGroup.Select(x => x.AspnetRequestsExecuting), 0.95),
                    AspnetRequestsRejectedTotal = detailGroup.Count == 0
                        ? null
                        : detailGroup.Sum(x => x.AspnetRequestsRejectedDelta ?? 0),
                    GcTimePercentP95 = PercentileNullable(detailGroup.Select(x => x.GcTimePercent), 0.95),
                    PagesPerSecAvg = AverageNullable(detailGroup.Select(x => x.PagesPerSec)),
                    W3wpCpuPercentP95 = PercentileNullable(processGroup.Select(x => x.CpuPercent), 0.95),
                    W3wpPrivateBytesMax = processGroup.Count == 0 ? null : processGroup.Max(x => x.PrivateBytes),
                    W3wpThreadsMax = processGroup.Count == 0 ? null : processGroup.Max(x => x.ThreadCount)
                };
            }).ToList();

        var existingQuery = db.ServerPerfHourlies.Where(x => x.BucketStart >= since);
        if (until.HasValue) existingQuery = existingQuery.Where(x => x.BucketStart < until.Value);
        var existing = existingQuery;
        db.ServerPerfHourlies.RemoveRange(existing);
        await db.SaveChangesAsync(ct);
        db.ServerPerfHourlies.AddRange(aggregated);
        await db.SaveChangesAsync(ct);
        return aggregated.Count;
    }

    private static double Percentile(List<double> values, double percentile)
    {
        if (values.Count == 0) return 0;
        values.Sort();
        var rank = (int)Math.Ceiling(values.Count * percentile);
        return values[Math.Clamp(rank - 1, 0, values.Count - 1)];
    }

    private static decimal? PercentileNullable(IEnumerable<decimal?> values, double percentile)
    {
        var present = values.Where(x => x.HasValue).Select(x => (double)x!.Value).ToList();
        return present.Count == 0 ? null : (decimal?)Math.Round(Percentile(present, percentile), 2);
    }

    private static decimal? AverageNullable(IEnumerable<decimal?> values)
    {
        var present = values.Where(x => x.HasValue).Select(x => x!.Value).ToList();
        return present.Count == 0 ? null : Math.Round(present.Average(), 2);
    }

    private static DateTime FloorHour(DateTime value)
        => new(value.Ticks - value.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);
}

