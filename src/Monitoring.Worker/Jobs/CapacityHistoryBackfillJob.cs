using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Worker.Jobs;

public sealed record CapacityBackfillReport(int CapacityHours, int ServerPerfHours, int SqlPerfHours, int FilledDays);

/// <summary>
/// 首次上线或小时表出现整天缺口时，从仍保留的 1 分钟/5 分钟明细回填小时表。
/// 每 24 小时一个事务窗口，避免一次扫描 28 天明细造成长事务和内存峰值。
/// 最近 26 小时由常规增量任务维护，不在这里重复回填。
/// </summary>
public sealed class CapacityHistoryBackfillJob
{
    public ILogger? Logger { get; set; }

    public async Task<CapacityBackfillReport> RunAsync(
        MonitoringDbContext db,
        DateTime nowUtc,
        int days = 28,
        int chunkHours = 24,
        CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 60);
        chunkHours = Math.Clamp(chunkHours, 1, 24);
        var from = new DateTime(nowUtc.Year, nowUtc.Month, nowUtc.Day, 0, 0, 0, DateTimeKind.Utc)
            .AddDays(-days);
        var to = FloorHour(nowUtc).AddHours(-26);
        if (to <= from)
            return new CapacityBackfillReport(0, 0, 0, 0);

        var capacityDays = await db.CapacityHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= from && x.BucketStart < to)
            .Select(x => x.BucketStart.Date)
            .Distinct()
            .ToListAsync(ct);
        var perfDays = await db.ServerPerfHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= from && x.BucketStart < to)
            .Select(x => x.BucketStart.Date)
            .Distinct()
            .ToListAsync(ct);
        var sqlPerfDays = await db.SqlPerfHourlies.AsNoTracking()
            .Where(x => x.BucketStart >= from && x.BucketStart < to)
            .Select(x => x.BucketStart.Date)
            .Distinct()
            .ToListAsync(ct);
        var capacitySet = capacityDays.ToHashSet();
        var perfSet = perfDays.ToHashSet();
        var sqlPerfSet = sqlPerfDays.ToHashSet();

        var capacityHours = 0;
        var perfHours = 0;
        var sqlPerfHours = 0;
        var filledDays = 0;
        for (var cursor = from; cursor < to; cursor = cursor.AddHours(chunkHours))
        {
            ct.ThrowIfCancellationRequested();
            var chunkEnd = cursor.AddHours(chunkHours);
            if (chunkEnd > to) chunkEnd = to;
            var day = cursor.Date;
            var needCapacity = !capacitySet.Contains(day);
            var needPerf = !perfSet.Contains(day);
            var needSqlPerf = !sqlPerfSet.Contains(day);
            if (!needCapacity && !needPerf && !needSqlPerf) continue;

            if (needCapacity)
                capacityHours += await new CapacityHourlyJob().RunRangeAsync(db, cursor, chunkEnd, ct);
            if (needPerf)
                perfHours += await new ServerPerfHourlyJob().RunRangeAsync(db, cursor, chunkEnd, ct);
            if (needSqlPerf)
                sqlPerfHours += await new SqlPerfHourlyJob().RunRangeAsync(db, cursor, chunkEnd, ct);
            filledDays++;
            Logger?.LogInformation("容量历史回填 {From:o} - {To:o}：容量 {CapacityHours} 小时，WFE {PerfHours} 小时，SQL {SqlPerfHours} 小时",
                cursor, chunkEnd, capacityHours, perfHours, sqlPerfHours);
        }

        return new CapacityBackfillReport(capacityHours, perfHours, sqlPerfHours, filledDays);
    }

    private static DateTime FloorHour(DateTime value)
        => new(value.Ticks - value.Ticks % TimeSpan.TicksPerHour, DateTimeKind.Utc);
}
