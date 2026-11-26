using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Models;
using Monitoring.Domain.Scoring;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// Site 风险评分任务（设计文档 12 / 16，每天 1 次）。
/// 从快照与聚合指标构造评分输入，调用 Domain 的 SiteRiskScorer 产出评分与建议，
/// 写入 site_risk_score_daily 并回填 site_daily_snapshot。
/// </summary>
public sealed class SiteRiskScoreJob
{
    private readonly int _rtoMinutes;
    private readonly SiteRiskScorer _scorer = new();

    public SiteRiskScoreJob(int rtoMinutes = 120) => _rtoMinutes = rtoMinutes;

    public async Task<int> RunAsync(MonitoringDbContext db, DateTime asOfUtc, CancellationToken ct = default)
    {
        var today = asOfUtc.Date;
        var sites = await db.SiteCollections.Where(s => s.IsActive).ToListAsync(ct);
        if (sites.Count == 0) return 0;

        var latestSnapDate = await db.SiteDailySnapshots.MaxAsync(x => (DateTime?)x.SnapshotDate, ct) ?? today;
        var snaps = await db.SiteDailySnapshots.Where(x => x.SnapshotDate == latestSnapDate).ToListAsync(ct);
        var snapBySite = snaps.ToDictionary(s => s.SiteCollectionId);

        var latestDbDate = await db.ContentDbDailySnapshots.MaxAsync(x => (DateTime?)x.SnapshotDate, ct) ?? today;
        var dbSnaps = await db.ContentDbDailySnapshots.Where(x => x.SnapshotDate == latestDbDate).ToListAsync(ct);
        var dbBySite = dbSnaps.ToDictionary(d => d.ContentDatabaseId);

        // 全场聚合
        double totalReq = snaps.Sum(s => (double)s.RequestCount30d);
        double totalSlow = snaps.Sum(s => (double)s.SlowRequestCount30d);
        var top10Count = Math.Max(1, (int)Math.Ceiling(sites.Count * 0.1));
        var top10SiteIds = snaps.OrderByDescending(s => s.RequestCount30d).Take(top10Count).Select(s => s.SiteCollectionId).ToHashSet();

        var blockingDbs = (await db.AlertEvents
            .Where(a => a.ObjectType == "DB" && a.AlertLevel == "Red" && a.Status != "Closed" && a.ObjectId != null)
            .Select(a => a.ObjectId!.Value).Distinct().ToListAsync(ct)).ToHashSet();

        var count = 0;
        foreach (var site in sites)
        {
            if (!snapBySite.TryGetValue(site.Id, out var snap)) continue;
            ContentDbDailySnapshot? dbSnap = site.ContentDatabaseId is long cid && dbBySite.TryGetValue(cid, out var d) ? d : null;
            var cold = snap.LastContentModified.HasValue && (asOfUtc - snap.LastContentModified.Value).TotalDays > 180 ? 0.7 : 0.1;

            var input = new SiteScoreInput
            {
                SiteCollectionId = site.Id,
                SiteUrl = site.Url,
                SiteStorageBytes = snap.StorageBytes,
                SiteGrowth30dBytes = snap.Growth30dBytes,
                SiteShareOfContentDb = dbSnap != null && dbSnap.DataSizeBytes > 0 ? (double)snap.StorageBytes / dbSnap.DataSizeBytes : 0,
                ContentDbSizeBytes = dbSnap?.DataSizeBytes ?? 0,
                RequestShareOfFarm = totalReq > 0 ? snap.RequestCount30d / totalReq : 0,
                SlowRequestShareOfFarm = totalSlow > 0 ? snap.SlowRequestCount30d / totalSlow : 0,
                TrafficInTop10Percent = top10SiteIds.Contains(site.Id) && snap.RequestCount30d > 0,
                ContentDbBlockingPersistent = site.ContentDatabaseId is long c2 && blockingDbs.Contains(c2),
                VersionRatio = snap.StorageBytes > 0 ? (double)snap.VersionBytes / snap.StorageBytes : 0,
                ColdData180dRatio = cold,
                BackupExceedsRto = (dbSnap?.BackupDurationMin ?? 0) > _rtoMinutes
            };

            var score = _scorer.Score(input);

            var existing = await db.SiteRiskScores.FirstOrDefaultAsync(x => x.ScoreDate == today && x.SiteCollectionId == site.Id, ct);
            if (existing == null)
            {
                existing = new SiteRiskScoreDaily { ScoreDate = today, SiteCollectionId = site.Id };
                db.SiteRiskScores.Add(existing);
            }
            existing.CapacityScore = (decimal)score.CapacityScore;
            existing.GrowthScore = (decimal)score.GrowthScore;
            existing.TrafficScore = (decimal)score.TrafficScore;
            existing.SlowRequestScore = (decimal)score.SlowRequestScore;
            existing.SqlPressureScore = (decimal)score.SqlPressureScore;
            existing.OperationScore = (decimal)score.OperationScore;
            existing.GovernanceScore = (decimal)score.GovernanceScore;
            existing.TotalScore = (decimal)score.TotalScore;
            existing.Recommendation = score.RecommendationLabel;
            existing.ReasonJson = score.ReasonJson;

            snap.RiskScore = (decimal)score.TotalScore;
            snap.Recommendation = score.RecommendationLabel;
            snap.RecommendationReason = score.RecommendationReason;
            count++;
        }

        await db.SaveChangesAsync(ct);
        return count;
    }
}
