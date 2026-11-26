using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// ULS 诊断日志降采样汇总（回答"能不能算好再插入"）。
/// 把 uls_log_raw 按 (5 分钟桶, server_id, product=Area, category, level) 聚合写 uls_log_summary：
/// 趋势/看板/告警查汇总表（行数 = 桶×维度，极小），原始行只为错误类短期保留供下钻。
/// event_count = sum(occurrence_count)（agent 端已按 Correlation|Category|Message 合并计数）；
/// distinct_correlation_count = 【本桶内】distinct correlation 数（多少个不同请求受影响）——
///   跨桶不可再 distinct，看板按桶展示即可。
/// 重算幂等：先删目标区间已有 summary 再重建（与 RollupJob 同款窗口幂等）。
/// </summary>
public sealed class UlsAggregationJob
{
    private static readonly TimeSpan FiveMin = TimeSpan.FromMinutes(5);

    /// <summary>聚合最近 lookbackHours 小时的 ULS 原始行到 5 分钟汇总桶。</summary>
    public async Task<int> RunAsync(MonitoringDbContext db, DateTime nowUtc, CancellationToken ct = default, int lookbackHours = 2)
    {
        var since = Floor(nowUtc.AddHours(-lookbackHours), FiveMin);

        var rows = await db.UlsLogRaws.Where(r => r.Timestamp >= since)
            .Select(r => new Src(r.Timestamp, r.ServerId, r.ServerName, r.Product, r.Category, r.Level, r.CorrelationId, r.Message, r.OccurrenceCount))
            .ToListAsync(ct);
        if (rows.Count == 0) return 0;

        // 窗口幂等：删旧 summary 再重建（晚到/重复 raw 不产生重复 summary）
        var existing = db.UlsLogSummaries.Where(s => s.BucketStart >= since);
        db.UlsLogSummaries.RemoveRange(existing);
        await db.SaveChangesAsync(ct);

        var built = 0;
        var groups = rows.GroupBy(r => new
        {
            Bucket = Floor(r.Timestamp, FiveMin),
            r.ServerId,
            Product = r.Product ?? "",
            Category = r.Category ?? "",
            Level = r.Level ?? ""
        });
        foreach (var g in groups)
        {
            db.UlsLogSummaries.Add(new UlsLogSummary
            {
                BucketStart = g.Key.Bucket,
                ServerId = g.Key.ServerId,
                ServerName = g.Select(x => x.ServerName).FirstOrDefault(x => !string.IsNullOrEmpty(x)),
                Product = g.Key.Product.Length == 0 ? null : g.Key.Product,
                Category = g.Key.Category.Length == 0 ? null : g.Key.Category,
                Level = g.Key.Level,
                EventCount = g.Sum(x => (long)Math.Max(1, x.OccurrenceCount)),
                DistinctCorrelationCount = g.Where(x => !string.IsNullOrEmpty(x.CorrelationId))
                    .Select(x => x.CorrelationId).Distinct(StringComparer.Ordinal).Count(),
                SampleMessage = g.Select(x => x.Message).FirstOrDefault(x => !string.IsNullOrEmpty(x)),
                SampleCorrelationId = g.Select(x => x.CorrelationId).FirstOrDefault(x => !string.IsNullOrEmpty(x)),
                FirstSeenUtc = g.Min(x => x.Timestamp),
                LastSeenUtc = g.Max(x => x.Timestamp)
            });
            built++;
        }
        await db.SaveChangesAsync(ct);
        return built;
    }

    private static DateTime Floor(DateTime t, TimeSpan unit)
        => new(t.Ticks - t.Ticks % unit.Ticks, DateTimeKind.Utc);

    private readonly record struct Src(DateTime Timestamp, long ServerId, string? ServerName, string? Product,
        string? Category, string? Level, string? CorrelationId, string? Message, int OccurrenceCount);
}
