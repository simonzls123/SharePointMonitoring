using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Enums;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Worker.Jobs;

/// <summary>
/// 内容库每日快照（PRD 容量风险/增长预测的数据生产者）。
///
/// 现场缺口（2026-09-22）：`content_db_daily_snapshot` / `site_daily_snapshot` **只有 DbSeeder 写**，
/// 运行期没有任何生产者 → 容量风险页永远空、容量预警（rule 51/52）用的是 5-31 的种子值、
/// 站点风险评分的容量维度也是种子数据。
///
/// 本作业只做**内容库侧**（有可靠的实时源）：从 SQL 采集器的 `sql_file_io_1min` 取**最近一次**快照，
/// 按 database_name 汇总 ROWS（数据）与 LOG（日志）文件大小，配合 `site_collection` 的站点数，
/// 写入当天的 `content_db_daily_snapshot`（按 snapshot_date + content_database_id 幂等 upsert）。
/// 增长/90 天预测用近 30 天的首尾快照差值推算；风险等级按既有阈值（60/160/200GB 量级的黄/红）标注。
///
/// 说明：站点级 `site_daily_snapshot.storage_bytes` 目前**没有采集源**（现有采集器都不上报站点用量），
/// 需要 Agent 增加 SOM `SPSite.Usage.Storage` 采集后才能补齐 —— 见 docs/agent-修复与生产核查-2026-09-22.md 第 30 节。
/// </summary>
public sealed class ContentDbSnapshotJob
{
    private const double GB = 1024d * 1024 * 1024;
    private const double YellowGb = 160;
    private const double RedGb = 200;

    public ILogger? Logger { get; set; }

    public async Task<int> RunAsync(MonitoringDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        var today = nowUtc.Date;
        var dbs = await db.ContentDatabases.AsNoTracking().Select(d => new { d.Id, d.DbName }).ToListAsync(ct);
        if (dbs.Count == 0) return 0;

        // 每个 SQL 服务器的最新一次文件快照（避免把历史轮次累加进去 —— 现场踩过：直接 GROUP BY 会得到 787 行/库 的假值）
        var latestTimes = await db.SqlFileIos
            .GroupBy(f => f.SqlServerId)
            .Select(g => new { ServerId = g.Key, Latest = g.Max(x => x.CollectTime) })
            .ToListAsync(ct);
        if (latestTimes.Count == 0) { Logger?.LogWarning("内容库快照：没有 sql_file_io_1min 数据（SQL 采集器未上报）"); return 0; }

        // 只读取每台 SQL Server 的最新文件快照。此前的实现会先把整个保留期的
        // sql_file_io_1min（现场约 117 万行）加载到内存再筛选，启动日任务会明显变慢并占用大量内存。
        var fileRows = new List<(long SqlServerId, string DatabaseName, string FileType, long SizeOnDiskBytes)>();
        foreach (var latest in latestTimes)
        {
            var rows = await db.SqlFileIos.AsNoTracking()
                .Where(f => f.SqlServerId == latest.ServerId &&
                            f.CollectTime == latest.Latest &&
                            f.DatabaseName != null)
                .Select(f => new { f.SqlServerId, f.DatabaseName, f.FileType, f.SizeOnDiskBytes })
                .ToListAsync(ct);
            fileRows.AddRange(rows.Select(f => (
                f.SqlServerId,
                f.DatabaseName!,
                f.FileType,
                f.SizeOnDiskBytes)));
        }
        var perDb = fileRows
            .GroupBy(f => f.DatabaseName!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (Data: g.Where(x => string.Equals(x.FileType, "ROWS", StringComparison.OrdinalIgnoreCase)).Sum(x => x.SizeOnDiskBytes),
                      Log: g.Where(x => string.Equals(x.FileType, "LOG", StringComparison.OrdinalIgnoreCase)).Sum(x => x.SizeOnDiskBytes)),
                StringComparer.OrdinalIgnoreCase);

        var siteCounts = (await db.SiteCollections.AsNoTracking()
                .Where(s => s.ContentDatabaseId != null)
                .GroupBy(s => s.ContentDatabaseId!.Value)
                .Select(g => new { DbId = g.Key, Count = g.Count() })
                .ToListAsync(ct))
            .ToDictionary(x => x.DbId, x => x.Count);

        var history = await db.ContentDbDailySnapshots.AsNoTracking()
            .Where(s => s.SnapshotDate >= today.AddDays(-30))
            .Select(s => new { s.ContentDatabaseId, s.SnapshotDate, s.DataSizeBytes })
            .ToListAsync(ct);

        var written = 0;
        foreach (var d in dbs)
        {
            if (!perDb.TryGetValue(d.DbName.Trim(), out var sizes) || sizes.Data <= 0) continue;

            var past = history.Where(h => h.ContentDatabaseId == d.Id && h.SnapshotDate < today)
                .OrderBy(h => h.SnapshotDate).ToList();
            var growth30 = past.Count > 0 ? sizes.Data - past[0].DataSizeBytes : 0L;
            var projected90 = sizes.Data + (growth30 > 0 ? growth30 * 3 : 0);
            var gb = sizes.Data / GB;
            var risk = gb >= RedGb ? "Red" : gb >= YellowGb ? "Yellow" : "Normal";
            int? daysToRed = null;
            if (gb < RedGb && growth30 > 0)
            {
                var perDay = growth30 / 30d;
                if (perDay > 0) daysToRed = (int)Math.Min(int.MaxValue, (RedGb - gb) * GB / perDay);
            }

            var row = await db.ContentDbDailySnapshots
                .FirstOrDefaultAsync(s => s.SnapshotDate == today && s.ContentDatabaseId == d.Id, ct);
            if (row == null)
            {
                row = new ContentDbDailySnapshot { SnapshotDate = today, ContentDatabaseId = d.Id };
                db.ContentDbDailySnapshots.Add(row);
            }
            row.DataSizeBytes = sizes.Data;
            row.LogSizeBytes = sizes.Log;
            row.SiteCount = siteCounts.TryGetValue(d.Id, out var c) ? c : 0;
            row.Growth30dBytes = growth30;
            row.Projected90dBytes = projected90;
            row.RiskLevel = risk;
            row.DaysToRedThreshold = daysToRed;
            written++;
        }

        if (written > 0) await db.SaveChangesAsync(ct);
        Logger?.LogInformation("内容库每日快照：写入 {Written} 个库（数据源 sql_file_io_1min 最近一次快照）", written);
        return written;
    }
}
