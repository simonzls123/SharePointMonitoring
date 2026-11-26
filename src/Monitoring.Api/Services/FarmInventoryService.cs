using Microsoft.EntityFrameworkCore;
using Archive.Core.Abstractions;
using Monitoring.Api.Contracts;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;
// 与 Microsoft.AspNetCore.Builder.WebApplication 同名（隐式 using），这里显式取别名避免歧义
using WebAppEntity = Monitoring.Infrastructure.Entities.WebApplication;

namespace Monitoring.Api.Services;

/// <summary>
/// 农场盘点入库（容量风险数据生产者，2026-09-22 补齐）。
///
/// 之前 `web_application` / `content_database` / `site_collection` / `site_daily_snapshot`
/// 只有 DbSeeder 写过种子（sp.contoso.local + 5-31 的假用量），运行期没有任何真实生产者：
/// 容量风险页、容量预警（rule 51/52）、站点风险评分的"容量维度"全部基于假数据。
///
/// 本服务接收农场侧 SOM 盘点结果并**幂等 upsert**：
///   1) web_application ← 网站集所属 Web 应用（按 Url 唯一）
///   2) content_database ← 内容库（按 库名 + SQL 实例）
///   3) site_collection  ← 网站集（按 Url 唯一），并挂到内容库/Web 应用
///   4) site_daily_snapshot ← 当天站点用量快照（storage_bytes / document_count / list_count /
///      library_count），并计算 growth1d / growth30d（与历史快照做差）
///
/// 注意：只写"上报里有的"对象；不在本次上报里的历史对象**不删**（避免误删手工登记的条目），
/// 由运维在清理种子数据时显式处理。
/// </summary>
public sealed class FarmInventoryService
{
    /// <summary>慢请求阈值（毫秒）：与 RequestClassifier 默认值保持一致（≥2000ms 记为慢请求）。</summary>
    private const int SlowRequestMs = 2000;

    private readonly MonitoringDbContext _db;
    private readonly IClock _clock;

    public FarmInventoryService(MonitoringDbContext db, IClock clock)
    {
        _db = db;
        _clock = clock;
    }

    public async Task<object> ApplyAsync(FarmInventoryRequest req, long environmentId, CancellationToken ct = default)
    {
        var now = _clock.UtcNow;
        var collectedAt = req.CollectedAtUtc ?? now;
        var today = collectedAt.Date;

        var webApps = req.WebApplications ?? new List<InventoryWebApplication>();
        var sites = req.SiteCollections ?? new List<InventorySiteCollection>();

        // ---------- 1) Web 应用 ----------
        var waById = new Dictionary<string, WebAppEntity>(StringComparer.OrdinalIgnoreCase);
        foreach (var wa in webApps.Where(w => !string.IsNullOrWhiteSpace(w.Url)))
        {
            var url = wa.Url.Trim().TrimEnd('/');
            var row = await _db.WebApplications.FirstOrDefaultAsync(
                w => w.EnvironmentId == environmentId && w.Url == url, ct);
            if (row == null)
            {
                row = new WebAppEntity { EnvironmentId = environmentId, Url = url };
                _db.WebApplications.Add(row);
            }
            row.Name = string.IsNullOrWhiteSpace(wa.Name) ? url : wa.Name!.Trim();
            row.Host = HostOf(url);
            row.AppPool = Truncate(wa.AppPool, 200);
            row.IsActive = true;
            waById[url] = row;
        }
        await _db.SaveChangesAsync(ct);   // 先落库拿到 Id，后面站点/内容库要挂外键

        // ---------- 2) 内容库 ----------
        var cdByKey = new Dictionary<string, ContentDatabase>(StringComparer.OrdinalIgnoreCase);
        foreach (var wa in webApps)
        {
            if (string.IsNullOrWhiteSpace(wa.Url)) continue;
            var waUrl = wa.Url.Trim().TrimEnd('/');
            waById.TryGetValue(waUrl, out var waRow);
            foreach (var cd in wa.ContentDatabases ?? new List<InventoryContentDatabase>())
            {
                if (string.IsNullOrWhiteSpace(cd.Name)) continue;
                var name = cd.Name.Trim();
                var server = cd.SqlServer?.Trim();
                var row = await _db.ContentDatabases.FirstOrDefaultAsync(
                    d => d.EnvironmentId == environmentId && d.DbName == name, ct);
                if (row == null)
                {
                    row = new ContentDatabase { EnvironmentId = environmentId, DbName = name };
                    _db.ContentDatabases.Add(row);
                }
                if (!string.IsNullOrWhiteSpace(server)) row.SqlServer = Truncate(server, 200);
                row.WebApplicationId = waRow?.Id;
                row.Status = string.IsNullOrWhiteSpace(cd.Status) ? "Online" : Truncate(cd.Status, 50);
                cdByKey[name] = row;
            }
        }
        await _db.SaveChangesAsync(ct);

        // ---------- 3) 网站集 ----------
        var siteRows = new List<(SiteCollection Row, InventorySiteCollection Src)>();
        foreach (var s in sites.Where(x => !string.IsNullOrWhiteSpace(x.Url)))
        {
            var url = s.Url.Trim().TrimEnd('/');
            var row = await _db.SiteCollections.FirstOrDefaultAsync(
                c => c.EnvironmentId == environmentId && c.Url == url, ct);
            if (row == null)
            {
                row = new SiteCollection { EnvironmentId = environmentId, Url = url };
                _db.SiteCollections.Add(row);
            }
            row.Host = HostOf(url);
            row.Path = PathOf(url);
            row.Owner = Truncate(s.Owner, 200);
            row.SecondaryOwner = Truncate(s.SecondaryOwner, 200);
            row.LockState = Truncate(s.LockState, 50);
            if (s.SiteId is Guid sid && sid != Guid.Empty) row.SpId = sid;
            row.IsActive = true;
            if (!string.IsNullOrWhiteSpace(s.ContentDatabaseName) &&
                cdByKey.TryGetValue(s.ContentDatabaseName.Trim(), out var cdRow))
            {
                row.ContentDatabaseId = cdRow.Id;
            }
            var waKey = (s.WebApplicationUrl ?? string.Empty).Trim().TrimEnd('/');
            if (waKey.Length > 0 && waById.TryGetValue(waKey, out var waRow)) row.WebApplicationId = waRow.Id;
            siteRows.Add((row, s));
        }
        await _db.SaveChangesAsync(ct);

        // ---------- 4) 当天站点用量快照 ----------
        var siteIds = siteRows.Select(x => x.Row.Id).ToList();
        var history = await _db.SiteDailySnapshots.AsNoTracking()
            .Where(x => siteIds.Contains(x.SiteCollectionId) && x.SnapshotDate < today)
            .Select(x => new { x.SiteCollectionId, x.SnapshotDate, x.StorageBytes })
            .ToListAsync(ct);

        var snapshots = 0;
        foreach (var (row, src) in siteRows)
        {
            var storage = src.StorageBytes ?? 0;
            var docCount = src.DocumentCount ?? 0;
            var libCount = src.LibraryCount ?? 0;
            var listCount = src.ListCount ?? 0;

            var snap = await _db.SiteDailySnapshots.FirstOrDefaultAsync(
                x => x.SnapshotDate == today && x.SiteCollectionId == row.Id, ct);
            if (snap == null)
            {
                snap = new SiteDailySnapshot { SnapshotDate = today, SiteCollectionId = row.Id };
                _db.SiteDailySnapshots.Add(snap);
            }
            snap.ContentDatabaseId = row.ContentDatabaseId;
            snap.StorageBytes = storage;
            snap.DocumentCount = docCount;
            snap.LibraryCount = libCount;
            snap.ListCount = listCount;

            // —— 30 天访问/活跃/慢请求/冷数据：从中心**自己的**采集数据算出来 ——
            // 现场缺口（2026-09-22）：SiteRiskScoreJob 的访问/慢请求/冷数据维度只读 site_daily_snapshot 的
            // 这几个字段，而 SOM 盘点只给了存储量 → 这三个维度**永远是 0**（评分页/建议永远"保持现状"）。
            // 中心本来就有 IIS 请求汇总与访问热度，这里直接汇总，属真实数据。
            //   请求数：request_5min_summary 近 30 天求和（按站点归属，归属修复见 SiteResolver 路径兜底）
            //   慢请求：iis_request_raw 里 time_taken_ms ≥ 2000ms 的条数（与 RequestClassifier 的慢请求阈值一致）
            //   活跃用户：iis_user_activity_5min 近 30 天去重用户名
            //   最后内容修改：doc_access_summary 的最后写入时间（没有写入记录就保留原值）
            var since30 = today.AddDays(-30);
            var reqCount = await _db.Request5minSummaries.AsNoTracking()
                .Where(r => r.SiteCollectionId == row.Id && r.BucketStart >= since30)
                .SumAsync(r => (long?)r.RequestCount, ct) ?? 0;
            var slowCount = await _db.IisRequestRaws.AsNoTracking()
                .Where(r => r.SiteCollectionId == row.Id && r.RequestTime >= since30 && r.TimeTakenMs >= SlowRequestMs)
                .LongCountAsync(ct);
            var activeUsers = await _db.IisUserActivities.AsNoTracking()
                .Where(a => a.SiteCollectionId == row.Id && a.BucketStart >= since30 && a.Username != null)
                .Select(a => a.Username)
                .Distinct()
                .CountAsync(ct);
            var lastWrite = await _db.DocAccessSummaries.AsNoTracking()
                .Where(d => d.SiteUrl == row.Url && d.LastWriteUtc != null)
                .MaxAsync(d => d.LastWriteUtc, ct);

            snap.RequestCount30d = reqCount;
            snap.SlowRequestCount30d = slowCount;
            snap.ActiveUser30d = activeUsers;
            if (lastWrite.HasValue && (snap.LastContentModified == null || lastWrite > snap.LastContentModified))
                snap.LastContentModified = lastWrite;

            var past = history.Where(h => h.SiteCollectionId == row.Id).ToList();
            var yesterday = past.Where(h => h.SnapshotDate <= today.AddDays(-1))
                .OrderByDescending(h => h.SnapshotDate).FirstOrDefault();
            var monthAgo = past.Where(h => h.SnapshotDate <= today.AddDays(-30))
                .OrderByDescending(h => h.SnapshotDate).FirstOrDefault();
            snap.Growth1dBytes = yesterday == null ? 0 : storage - yesterday.StorageBytes;
            snap.Growth30dBytes = monthAgo == null ? 0 : storage - monthAgo.StorageBytes;
            snapshots++;
        }
        await _db.SaveChangesAsync(ct);

        return new
        {
            environmentId,
            agentId = req.AgentId,
            machineName = req.MachineName,
            farmId = req.FarmId,
            collectedAtUtc = collectedAt,
            webApplications = waById.Count,
            contentDatabases = cdByKey.Count,
            siteCollections = siteRows.Count,
            siteSnapshots = snapshots,
            totalStorageBytes = siteRows.Sum(x => x.Src.StorageBytes ?? 0)
        };
    }

    private static string HostOf(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : string.Empty;

    private static string PathOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return "/";
        var p = u.AbsolutePath;
        return string.IsNullOrWhiteSpace(p) ? "/" : p;
    }

    private static string? Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        return v.Length <= max ? v : v[..max];
    }
}
