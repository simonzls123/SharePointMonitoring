using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Services;

/// <summary>
/// 报表中心服务（设计文档 14 报表中心、16 调度与频率）。
/// 提供 日报 / 周报 / 月报 / Site 拆分建议汇总 / 容量趋势 / 预警统计 等查询。
/// 不存储固化报表（避免重复存储），按需聚合实时数据。
/// </summary>
public sealed class ReportService
{
    private const double GB = 1024d * 1024 * 1024;
    private readonly MonitoringDbContext _db;
    public ReportService(MonitoringDbContext db) => _db = db;

    /// <summary>日报：当日新发预警、当日 Site 评分变化、关键 KPI。</summary>
    public async Task<object> GetDailyAsync(DateTime dayUtc)
    {
        var d0 = dayUtc.Date;
        var d1 = d0.AddDays(1);

        var newAlerts = await _db.AlertEvents
            .Where(a => a.FirstTriggeredAt >= d0 && a.FirstTriggeredAt < d1)
            .GroupBy(a => a.AlertLevel)
            .Select(g => new { level = g.Key, count = g.Count() })
            .ToListAsync();

        var resolvedToday = await _db.AlertEvents
            .Where(a => a.Status == "Resolved" && a.LastTriggeredAt >= d0 && a.LastTriggeredAt < d1)
            .CountAsync();

        var scoreSnaps = await _db.SiteRiskScores
            .Where(s => s.ScoreDate == d0)
            .Join(_db.SiteCollections, s => s.SiteCollectionId, sc => sc.Id, (s, sc) => new { sc.Url, s.TotalScore, s.Recommendation })
            .ToListAsync();

        var dbSnaps = await _db.ContentDbDailySnapshots
            .Where(c => c.SnapshotDate == d0)
            .Join(_db.ContentDatabases, c => c.ContentDatabaseId, d => d.Id, (c, d) => new { d.DbName, c.DataSizeBytes, c.Growth30dBytes, c.RiskLevel })
            .ToListAsync();

        return new
        {
            date = d0,
            newAlerts,
            resolvedToday,
            siteScores = scoreSnaps.OrderByDescending(x => x.TotalScore)
                .Select(x => new { x.Url, score = x.TotalScore, x.Recommendation }),
            contentDbs = dbSnaps.Select(x => new { x.DbName, sizeGb = Math.Round(x.DataSizeBytes / GB, 1), growth30Gb = Math.Round(x.Growth30dBytes / GB, 1), x.RiskLevel })
        };
    }

    /// <summary>周报：最近 7 天预警按天分布 + 周末 Site 评分对比。</summary>
    public async Task<object> GetWeeklyAsync(DateTime endUtc)
    {
        var end = endUtc.Date.AddDays(1);
        var start = end.AddDays(-7);

        var alertsRaw = await _db.AlertEvents
            .Where(a => a.FirstTriggeredAt >= start && a.FirstTriggeredAt < end)
            .Select(a => new { a.FirstTriggeredAt, a.AlertLevel })
            .ToListAsync();

        var alertsByDay = alertsRaw
            .GroupBy(a => new { day = a.FirstTriggeredAt.Date, a.AlertLevel })
            .Select(g => new { g.Key.day, level = g.Key.AlertLevel, count = g.Count() })
            .OrderBy(x => x.day).ThenBy(x => x.level)
            .ToList();

        var sitesByDay = await _db.SiteRiskScores
            .Where(s => s.ScoreDate >= start && s.ScoreDate < end)
            .GroupBy(s => s.ScoreDate)
            .Select(g => new { day = g.Key, avgScore = g.Average(x => (double)x.TotalScore), count = g.Count() })
            .ToListAsync();

        var topGrowingDbs = await _db.ContentDbDailySnapshots
            .Where(c => c.SnapshotDate == end.AddDays(-1))
            .Join(_db.ContentDatabases, c => c.ContentDatabaseId, d => d.Id, (c, d) => new { d.DbName, c.Growth30dBytes })
            .ToListAsync();

        return new
        {
            startDate = start,
            endDate = end.AddDays(-1),
            alertsByDay,
            siteScoreTrend = sitesByDay.OrderBy(x => x.day),
            topGrowingContentDbs = topGrowingDbs.OrderByDescending(x => x.Growth30dBytes).Take(10)
                .Select(x => new { x.DbName, growth30Gb = Math.Round(x.Growth30dBytes / GB, 1) })
        };
    }

    /// <summary>月报：最近 30 天 预警与 Site 决策汇总。</summary>
    public async Task<object> GetMonthlyAsync(DateTime endUtc)
    {
        var end = endUtc.Date.AddDays(1);
        var start = end.AddDays(-30);

        var alertsByRule = await _db.AlertEvents
            .Where(a => a.FirstTriggeredAt >= start && a.FirstTriggeredAt < end)
            .Join(_db.AlertRules, a => a.RuleId, r => r.Id, (a, r) => new { r.RuleName, a.AlertLevel })
            .GroupBy(x => new { x.RuleName, x.AlertLevel })
            .Select(g => new { g.Key.RuleName, level = g.Key.AlertLevel, count = g.Count() })
            .ToListAsync();

        var splitRecommendations = await _db.SiteRiskScores
            .Where(s => s.ScoreDate >= start && s.ScoreDate < end && s.Recommendation != null)
            .GroupBy(s => s.Recommendation)
            .Select(g => new { recommendation = g.Key, distinctSites = g.Select(x => x.SiteCollectionId).Distinct().Count() })
            .ToListAsync();

        return new { startDate = start, endDate = end.AddDays(-1), alertsByRule, splitRecommendations };
    }

    /// <summary>Site 拆分建议汇总报告。</summary>
    public async Task<object> GetSiteSplitReportAsync()
    {
        var latestDate = await _db.SiteRiskScores.MaxAsync(s => (DateTime?)s.ScoreDate) ?? DateTime.UtcNow.Date;
        var scoresRaw = await _db.SiteRiskScores.Where(s => s.ScoreDate == latestDate)
            .Join(_db.SiteCollections, s => s.SiteCollectionId, sc => sc.Id, (s, sc) => new
            {
                sc.Url,
                sc.ContentDatabaseId,
                Score = s.TotalScore,
                s.Recommendation,
                s.CapacityScore,
                s.GrowthScore,
                s.TrafficScore,
                s.SlowRequestScore,
                s.SqlPressureScore,
                s.OperationScore,
                s.GovernanceScore,
                s.ReasonJson
            })
            .ToListAsync();

        var sortedScores = scoresRaw.OrderByDescending(x => x.Score).ToList();

        var byRecommendation = sortedScores.GroupBy(s => s.Recommendation ?? "未生成")
            .Select(g => new { recommendation = g.Key, count = g.Count() })
            .OrderByDescending(x => x.count);

        return new
        {
            asOfDate = latestDate,
            totalSites = sortedScores.Count,
            highPriorityCount = sortedScores.Count(s => s.Score > 85),
            byRecommendation,
            sites = sortedScores
        };
    }
}
