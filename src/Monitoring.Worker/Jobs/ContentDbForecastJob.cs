using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Aggregation;
using Monitoring.Infrastructure;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// Content DB 增长预测任务（设计文档 10.3 / 16，每天）。
/// 用 GrowthForecaster 计算 90 天预测容量并更新风险等级。
/// </summary>
public sealed class ContentDbForecastJob
{
    private const double GB = 1024d * 1024 * 1024;
    private const long RedThresholdBytes = 200L * 1024 * 1024 * 1024; // 200GB 红线
    private readonly GrowthForecaster _forecaster = new();

    public async Task<int> RunAsync(MonitoringDbContext db, CancellationToken ct = default)
    {
        var latest = await db.ContentDbDailySnapshots.MaxAsync(x => (DateTime?)x.SnapshotDate, ct);
        if (latest == null) return 0;

        var snaps = await db.ContentDbDailySnapshots.Where(x => x.SnapshotDate == latest).ToListAsync(ct);
        foreach (var snap in snaps)
        {
            // 优先用历史快照序列做线性回归（抗噪），历史不足时回退单段法
            var history = await db.ContentDbDailySnapshots
                .Where(s => s.ContentDatabaseId == snap.ContentDatabaseId && s.SnapshotDate <= latest)
                .OrderBy(s => s.SnapshotDate)
                .Select(s => new { s.SnapshotDate, s.DataSizeBytes })
                .ToListAsync(ct);

            GrowthForecastResult f;
            double dailyGrowth;
            if (history.Count >= 3)
            {
                var series = history.Select(h => new SizeSnapshot(h.SnapshotDate, h.DataSizeBytes)).ToList();
                f = _forecaster.ForecastLinear(series, horizonDays: 90);
                dailyGrowth = f.DailySlopeBytes;
            }
            else
            {
                var baseline = snap.DataSizeBytes - snap.Growth30dBytes;
                f = _forecaster.Forecast(snap.DataSizeBytes, baseline, spanDays: 30, horizonDays: 90);
                dailyGrowth = f.DailyAvgGrowthBytes;
            }

            snap.Projected90dBytes = f.ProjectedBytes;
            snap.DaysToRedThreshold = GrowthForecaster.DaysToReach(snap.DataSizeBytes, dailyGrowth, RedThresholdBytes);

            var gb = snap.DataSizeBytes / GB;
            var projectedGb = f.ProjectedBytes / GB;
            // 红线判定纳入"近期触顶"信号：60 天内将触红线也升黄
            var soonToRed = snap.DaysToRedThreshold is int d && d <= 60;
            snap.RiskLevel = gb > 200 ? "Red" : (gb > 160 || projectedGb > 200 || soonToRed) ? "Yellow" : "Normal";
        }

        await db.SaveChangesAsync(ct);
        return snaps.Count;
    }
}
