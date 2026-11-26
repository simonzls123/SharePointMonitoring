using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Services;

/// <summary>看板数据服务（设计文档 13.3 / 14）。仅做查询投影，不做评分/预警计算。</summary>
public sealed class DashboardService
{
    private const double GB = 1024d * 1024 * 1024;
    private readonly MonitoringDbContext _db;

    public DashboardService(MonitoringDbContext db) => _db = db;

    public async Task<object> GetOverviewAsync()
    {
        var redCount = await _db.AlertEvents.CountAsync(a => a.AlertLevel == "Red" && (a.Status == "Open" || a.Status == "Acknowledged"));
        var yellowCount = await _db.AlertEvents.CountAsync(a => a.AlertLevel == "Yellow" && (a.Status == "Open" || a.Status == "Acknowledged"));

        var servers = await _db.ServerNodes
            .Select(s => new { s.ServerName, s.ServerRole, s.Status, s.LastHeartbeat })
            .ToListAsync();

        var latestDbDate = await _db.ContentDbDailySnapshots.MaxAsync(x => (DateTime?)x.SnapshotDate) ?? default;
        var topDbs = await (
            from snap in _db.ContentDbDailySnapshots.Where(x => x.SnapshotDate == latestDbDate)
            join db in _db.ContentDatabases on snap.ContentDatabaseId equals db.Id
            orderby snap.DataSizeBytes descending
            select new
            {
                db.DbName,
                SizeGb = Math.Round(snap.DataSizeBytes / GB, 1),
                snap.RiskLevel,
                snap.SiteCount,
                ProjectedGb = Math.Round(snap.Projected90dBytes / GB, 1),
                snap.DaysToRedThreshold
            }).Take(10).ToListAsync();

        var latestScoreDate = await _db.SiteRiskScores.MaxAsync(x => (DateTime?)x.ScoreDate) ?? default;
        // 评分为 decimal，SQLite 中按文本排序，故在内存中排序以保证数值序（生产 SQL Server 可下推到 DB）
        var topSitesRaw = await (
            from sc in _db.SiteRiskScores.Where(x => x.ScoreDate == latestScoreDate)
            join site in _db.SiteCollections on sc.SiteCollectionId equals site.Id
            select new { site.Url, Score = sc.TotalScore, sc.Recommendation }).ToListAsync();
        var topSites = topSitesRaw.OrderByDescending(x => x.Score).Take(10).ToList();

        // 总览只展示最近 24h 的慢请求，避免每次刷新扫描整个 180 天 5 分钟表。
        var slowSince = DateTime.UtcNow.AddHours(-24);
        var topSlow = await (
            from r in _db.Request5minSummaries.Where(x => x.BucketStart >= slowSince)
            join site in _db.SiteCollections on r.SiteCollectionId equals site.Id
            orderby r.P95Ms descending
            select new { site.Url, r.RequestType, r.P95Ms, r.P99Ms }).Take(10).ToListAsync();

        return new
        {
            redAlertCount = redCount,
            yellowAlertCount = yellowCount,
            wfe = servers.Where(s => s.ServerRole == "WFE").ToList(),
            sql = servers.Where(s => s.ServerRole == "SQL").ToList(),
            servers,
            topRiskContentDbs = topDbs,
            topRiskSites = topSites,
            topSlowRequests = topSlow
        };
    }

    public async Task<object> GetSitesAsync(string? keyword, string? recommendation, int page, int pageSize)
    {
        var latestScoreDate = await _db.SiteRiskScores.MaxAsync(x => (DateTime?)x.ScoreDate) ?? default;
        var query =
            from site in _db.SiteCollections
            join sc in _db.SiteRiskScores.Where(x => x.ScoreDate == latestScoreDate) on site.Id equals sc.SiteCollectionId into scj
            from sc in scj.DefaultIfEmpty()
            // 现场缺陷（2026-09-23）：这里原来是 `snap.SnapshotDate == MAX(快照日)`——**全局最新**一天。
            // 快照任务是按站点依次写入的：今天只写进去一部分站点时，其余站点的容量/增长全部变 0，
            // 站点列表看起来像"整片站点容量丢失"（生产体检项「站点容量快照」0/5 就是这么来的）。
            // 正确口径：**每个站点集各自的最新快照**（相关子查询，走 (site_collection_id, snapshot_date) 索引）。
            join snap in _db.SiteDailySnapshots.Where(x =>
                    x.SnapshotDate == _db.SiteDailySnapshots
                        .Where(y => y.SiteCollectionId == x.SiteCollectionId)
                        .Max(y => y.SnapshotDate))
                on site.Id equals snap.SiteCollectionId into snapj
            from snap in snapj.DefaultIfEmpty()
            join cdb in _db.ContentDatabases on site.ContentDatabaseId equals cdb.Id into cdbj
            from cdb in cdbj.DefaultIfEmpty()
            select new
            {
                site.Id,
                site.Url,
                ContentDb = cdb != null ? cdb.DbName : null,
                StorageGb = snap != null ? Math.Round(snap.StorageBytes / GB, 1) : 0,
                Growth30Gb = snap != null ? Math.Round(snap.Growth30dBytes / GB, 1) : 0,
                RiskScore = sc != null ? sc.TotalScore : 0,
                Recommendation = sc != null ? sc.Recommendation : null,
                CapacityScore = sc != null ? sc.CapacityScore : 0,
                TrafficScore = sc != null ? sc.TrafficScore : 0,
                SlowRequestScore = sc != null ? sc.SlowRequestScore : 0,
                SqlPressureScore = sc != null ? sc.SqlPressureScore : 0
            };

        if (!string.IsNullOrWhiteSpace(keyword))
            query = query.Where(x => x.Url.Contains(keyword));
        if (!string.IsNullOrWhiteSpace(recommendation))
            query = query.Where(x => x.Recommendation == recommendation);

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 500);
        var total = await query.CountAsync();

        // RiskScore 为 decimal：SQL Server 可把 排序+分页 下推到 DB（避免拉全集）；
        // SQLite 不支持 decimal ORDER BY 下推，仅测试/演示环境回退内存排序。
        List<object> rows;
        var skip = (page - 1) * pageSize;
        if (_db.Database.IsSqlServer())
        {
            rows = (await query.OrderByDescending(x => x.RiskScore).Skip(skip).Take(pageSize).ToListAsync())
                .Cast<object>().ToList();
        }
        else
        {
            rows = (await query.ToListAsync())
                .OrderByDescending(x => x.RiskScore).Skip(skip).Take(pageSize).Cast<object>().ToList();
        }
        return new { total, page, pageSize, items = rows };
    }

    public async Task<object?> GetSiteDecisionAsync(long siteId)
    {
        var site = await _db.SiteCollections.FirstOrDefaultAsync(s => s.Id == siteId);
        if (site == null) return null;

        var contentDb = site.ContentDatabaseId is long cid
            ? await _db.ContentDatabases.FirstOrDefaultAsync(c => c.Id == cid) : null;

        var score = await _db.SiteRiskScores.Where(s => s.SiteCollectionId == siteId)
            .OrderByDescending(s => s.ScoreDate).FirstOrDefaultAsync();

        // 评分历史趋势（最近 30 天）+ 7/30 天变化量，识别"持续恶化"还是"已缓解"
        var scoreHistory = await _db.SiteRiskScores.Where(s => s.SiteCollectionId == siteId)
            .OrderByDescending(s => s.ScoreDate).Take(30)
            .Select(s => new { s.ScoreDate, s.TotalScore })
            .ToListAsync();
        scoreHistory.Reverse();
        decimal? current = scoreHistory.Count > 0 ? scoreHistory[^1].TotalScore : null;
        decimal? Delta(int days)
        {
            if (current is not decimal cur || scoreHistory.Count == 0) return null;
            var cutoff = scoreHistory[^1].ScoreDate.AddDays(-days);
            var past = scoreHistory.LastOrDefault(h => h.ScoreDate <= cutoff);
            return past != null ? cur - past.TotalScore : null;
        }
        var trend = new
        {
            series = scoreHistory.Select(h => new { date = h.ScoreDate, score = h.TotalScore }),
            change7d = Delta(7),
            change30d = Delta(30)
        };

        var snapshots = await _db.SiteDailySnapshots.Where(s => s.SiteCollectionId == siteId)
            .OrderByDescending(s => s.SnapshotDate).Take(30).ToListAsync();

        var dbSnap = contentDb != null
            ? await _db.ContentDbDailySnapshots.Where(s => s.ContentDatabaseId == contentDb.Id)
                .OrderByDescending(s => s.SnapshotDate).FirstOrDefaultAsync()
            : null;

        var alerts = await _db.AlertEvents
            .Where(a => (a.ObjectType == "Site" && a.ObjectId == siteId)
                     || (a.ObjectType == "DB" && contentDb != null && a.ObjectId == contentDb.Id))
            .OrderByDescending(a => a.LastTriggeredAt).Take(20).ToListAsync();

        object[] reasons = Array.Empty<object>();
        if (score?.ReasonJson is string rj && rj.Length > 2)
        {
            try { reasons = JsonSerializer.Deserialize<object[]>(rj) ?? Array.Empty<object>(); }
            catch { /* ignore */ }
        }

        return new
        {
            site = new { site.Id, site.Url, site.Owner, contentDb = contentDb?.DbName, site.WebApplicationId },
            score = score == null ? null : new
            {
                score.TotalScore, score.CapacityScore, score.GrowthScore, score.TrafficScore,
                score.SlowRequestScore, score.SqlPressureScore, score.OperationScore, score.GovernanceScore,
                score.Recommendation
            },
            reasons,
            scoreTrend = trend,
            recommendationReason = snapshots.FirstOrDefault()?.RecommendationReason,
            capacityTrend = snapshots.Select(s => new { s.SnapshotDate, StorageGb = Math.Round(s.StorageBytes / GB, 1) }).Reverse(),
            contentDbPressure = dbSnap == null ? null : new
            {
                SizeGb = Math.Round(dbSnap.DataSizeBytes / GB, 1),
                ProjectedGb = Math.Round(dbSnap.Projected90dBytes / GB, 1),
                dbSnap.RiskLevel,
                dbSnap.BackupDurationMin
            },
            alerts = alerts.Select(a => new { a.AlertLevel, a.Summary, a.CurrentValue, a.ThresholdValue, a.Status, a.LastTriggeredAt })
        };
    }
}
