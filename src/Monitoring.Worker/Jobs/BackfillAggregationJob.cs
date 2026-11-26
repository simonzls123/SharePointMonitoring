using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 晚到/乱序数据回补与聚合缺口补算（设计文档 8 扩展）。
/// 1) 处理 dirty_aggregation_window：采集明细晚到时其所属 5 分钟窗口被标脏，这里重算这些窗口。
/// 2) 缺口补算：用 aggregation_checkpoint 记录的水位，回补 Worker 宕机期间漏算的窗口。
/// 重算复用 MetricAggregationJob（窗口内幂等）。
/// </summary>
public sealed class BackfillAggregationJob
{
    private static readonly TimeSpan Bucket = TimeSpan.FromMinutes(5);
    public ILogger? Logger { get; set; }

    public async Task<int> RunAsync(MonitoringDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        var agg = new MetricAggregationJob();
        var reprocessed = 0;

        // —— 1. 脏窗口回补 ——
        var dirty = await db.DirtyAggregationWindows.Where(d => !d.Processed)
            .OrderBy(d => d.BucketStart).Take(500).ToListAsync(ct);
        foreach (var w in dirty)
        {
            var start = Floor(w.BucketStart);
            await agg.RunAsync(db, start, start + Bucket, ct);
            w.Processed = true;
            reprocessed++;
        }
        if (dirty.Count > 0) await db.SaveChangesAsync(ct);

        // —— 2. 缺口补算（基于水位）——
        var currentClosed = Floor(nowUtc) - Bucket; // 最近一个已关闭的 5 分钟窗口起点
        var checkpoint = await db.AggregationCheckpoints.FirstOrDefaultAsync(ct);
        if (checkpoint == null)
        {
            checkpoint = new AggregationCheckpoint { LastAggregatedBucket = currentClosed, UpdatedAt = nowUtc };
            db.AggregationCheckpoints.Add(checkpoint);
        }
        else
        {
            // 补算 (checkpoint, currentClosed] 之间漏掉的窗口，最多回溯 6 小时防止首次启动巨量补算
            var from = checkpoint.LastAggregatedBucket;
            var floor = currentClosed.AddHours(-6);
            if (from < floor) from = floor;
            for (var b = from + Bucket; b <= currentClosed; b += Bucket)
            {
                await agg.RunAsync(db, b, b + Bucket, ct);
                reprocessed++;
            }
            checkpoint.LastAggregatedBucket = currentClosed;
            checkpoint.UpdatedAt = nowUtc;
        }
        await db.SaveChangesAsync(ct);

        // 清理已处理的脏窗口（保留 1 天便于审计）
        var stale = db.DirtyAggregationWindows.Where(d => d.Processed && d.MarkedAt < nowUtc.AddDays(-1));
        db.DirtyAggregationWindows.RemoveRange(stale);
        await db.SaveChangesAsync(ct);

        if (reprocessed > 0) Logger?.LogInformation("聚合回补/补算 {Count} 个窗口", reprocessed);
        return reprocessed;
    }

    private static DateTime Floor(DateTime t)
        => new(t.Ticks - t.Ticks % Bucket.Ticks, DateTimeKind.Utc);
}
