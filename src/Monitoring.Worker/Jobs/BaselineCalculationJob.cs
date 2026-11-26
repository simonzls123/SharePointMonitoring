using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Aggregation;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 基线计算任务（设计文档 21.1）。
/// 每天计算各指标的「同时段基线」(周几 + 小时)，用于阈值规则中的「高于基线 N 倍」判定。
/// 取最近 30 天数据。当前支持：iis_current_connections（按 server）、aspnet_requests_queued（按 server）、
/// page_request_count（按 site）、sql_active_requests（按 db_name）。
/// </summary>
public sealed class BaselineCalculationJob
{
    private readonly BaselineCalculator _calc = new();

    public async Task<int> RunAsync(MonitoringDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        var since = nowUtc.AddDays(-30);
        var totalWritten = 0;

        // —— IIS Current Connections 每台服务器 ——
        var connBySrv = await db.ServerPerfs
            .Where(p => p.CollectTime >= since && p.IisCurrentConnections > 0)
            .Select(p => new { p.ServerId, p.CollectTime, p.IisCurrentConnections })
            .ToListAsync(ct);
        foreach (var g in connBySrv.GroupBy(x => x.ServerId))
        {
            var samples = g.Select(x => new MetricSample(x.CollectTime, x.IisCurrentConnections));
            await UpsertAsync(db, "iis_current_connections", $"Server:{g.Key}", samples, nowUtc, ct);
            totalWritten++;
        }

        // —— ASP.NET Requests Queued ——
        var queuedBySrv = await db.ServerPerfs
            .Where(p => p.CollectTime >= since && p.AspnetRequestsQueued > 0)
            .Select(p => new { p.ServerId, p.CollectTime, p.AspnetRequestsQueued })
            .ToListAsync(ct);
        foreach (var g in queuedBySrv.GroupBy(x => x.ServerId))
        {
            var samples = g.Select(x => new MetricSample(x.CollectTime, x.AspnetRequestsQueued));
            await UpsertAsync(db, "aspnet_requests_queued", $"Server:{g.Key}", samples, nowUtc, ct);
            totalWritten++;
        }

        // —— Page Request Count by Site ——
        var pageReqs = await db.Request5minSummaries
            .Where(r => r.BucketStart >= since && r.RequestType == "Page" && r.SiteCollectionId != null)
            .Select(r => new { r.SiteCollectionId, r.BucketStart, r.RequestCount })
            .ToListAsync(ct);
        foreach (var g in pageReqs.GroupBy(x => x.SiteCollectionId!.Value))
        {
            var samples = g.Select(x => new MetricSample(x.BucketStart, x.RequestCount));
            await UpsertAsync(db, "page_request_count", $"Site:{g.Key}", samples, nowUtc, ct);
            totalWritten++;
        }

        // —— SQL 活跃请求每库 ——
        var sqlActiveByDb = await db.SqlRequests
            .Where(r => r.CollectTime >= since && r.DatabaseName != null)
            .Select(r => new { r.DatabaseName, r.CollectTime, r.ActiveRequests })
            .ToListAsync(ct);
        foreach (var g in sqlActiveByDb.GroupBy(x => x.DatabaseName))
        {
            var samples = g.Select(x => new MetricSample(x.CollectTime, x.ActiveRequests));
            await UpsertAsync(db, "sql_active_requests", $"DB:{g.Key}", samples, nowUtc, ct);
            totalWritten++;
        }

        // 批量持久化：全部 scope 的新基线一次性写入（此前每 scope 一次 SaveChanges，上量后达数百次往返）
        await db.SaveChangesAsync(ct);
        return totalWritten;
    }

    private readonly HashSet<string> _clearedMetrics = new();

    private async Task UpsertAsync(MonitoringDbContext db, string metric, string scope,
        IEnumerable<MetricSample> samples, DateTime now, CancellationToken ct)
    {
        // 每个指标首次写入前整体清旧（一条 ExecuteDelete 代替逐 scope SELECT+RemoveRange），全量重算
        if (_clearedMetrics.Add(metric))
            await db.MetricBaselines.Where(b => b.MetricName == metric).ExecuteDeleteAsync(ct);

        foreach (var b in _calc.Compute(samples))
        {
            db.MetricBaselines.Add(new MetricBaseline
            {
                CalculatedAt = now,
                MetricName = metric,
                Scope = scope,
                DayOfWeek = b.DayOfWeek,
                Hour = b.Hour,
                Median = (decimal)b.Median,
                P95 = (decimal)b.P95,
                SampleCount = b.SampleCount
            });
        }
    }
}
