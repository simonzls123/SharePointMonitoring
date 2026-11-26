using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Services;

/// <summary>
/// SharePoint 用户操作审计查询/聚合（对象级"谁对哪个文件做了什么"）。
/// 数据来自 sp_audit_event（Archive.Agent 经 SPAuditQuery 采集上报）。
/// </summary>
public sealed class SpAuditService
{
    private readonly MonitoringDbContext _db;
    public SpAuditService(MonitoringDbContext db) => _db = db;

    /// <summary>明细查询：按用户/动作类别/事件类型/文档/时间窗过滤，分页。</summary>
    public async Task<object> QueryAsync(string? user, string? category, string? eventType, string? doc,
        int withinMinutes, int page, int pageSize)
    {
        withinMinutes = Math.Clamp(withinMinutes, 1, 525600);
        pageSize = Math.Clamp(pageSize, 1, 500);
        page = Math.Max(1, page);
        var since = DateTime.UtcNow.AddMinutes(-withinMinutes);

        var q = _db.SpAuditEvents.Where(e => e.OccurredUtc >= since);
        if (!string.IsNullOrWhiteSpace(user)) q = q.Where(e => e.UserLogin != null && e.UserLogin.Contains(user));
        if (!string.IsNullOrWhiteSpace(category)) q = q.Where(e => e.ActionCategory == category);
        if (!string.IsNullOrWhiteSpace(eventType)) q = q.Where(e => e.EventType == eventType);
        if (!string.IsNullOrWhiteSpace(doc)) q = q.Where(e => e.DocLocation != null && e.DocLocation.Contains(doc));

        var total = await q.CountAsync();
        var items = await q.OrderByDescending(e => e.OccurredUtc)
            .Select(e => new { e.OccurredUtc, e.UserLogin, e.EventType, e.ActionCategory, e.ItemType, e.DocLocation, e.SiteId, e.ItemId })
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        return new { total, page, pageSize, items };
    }

    /// <summary>概览聚合：动作分布、Top 操作用户、Top 被操作文档、敏感事件（删除/权限）计数。</summary>
    public async Task<object> OverviewAsync(int withinMinutes)
    {
        withinMinutes = Math.Clamp(withinMinutes, 1, 525600);
        var since = DateTime.UtcNow.AddMinutes(-withinMinutes);
        var q = _db.SpAuditEvents.Where(e => e.OccurredUtc >= since);

        var total = await q.CountAsync();
        var byCategory = await q.GroupBy(e => e.ActionCategory)
            .Select(g => new { category = g.Key ?? "其它", count = g.Count() })
            .OrderByDescending(x => x.count).ToListAsync();
        var topUsers = await q.Where(e => e.UserLogin != null).GroupBy(e => e.UserLogin)
            .Select(g => new { user = g.Key, count = g.Count() })
            .OrderByDescending(x => x.count).Take(20).ToListAsync();
        var topDocs = await q.Where(e => e.DocLocation != null).GroupBy(e => e.DocLocation)
            .Select(g => new { doc = g.Key, count = g.Count() })
            .OrderByDescending(x => x.count).Take(20).ToListAsync();
        // 敏感事件：删除 + 权限变更（合规重点）
        var sensitive = await q.Where(e => e.ActionCategory == "删除" || e.ActionCategory == "权限/共享变更")
            .OrderByDescending(e => e.OccurredUtc)
            .Select(e => new { e.OccurredUtc, e.UserLogin, e.ActionCategory, e.EventType, e.DocLocation })
            .Take(50).ToListAsync();

        return new { windowMinutes = withinMinutes, total, byCategory, topUsers, topDocs, sensitive };
    }

    /// <summary>
    /// View 访问热度（基于 (用户,文档,天) 聚合表）。窗口内总访问、Top10 热门文档、Top10 活跃用户。
    /// 全量聚合可追溯：Top10 仅为展示，不影响"某文档访问者/某用户访问历史"的完整查询。
    /// </summary>
    public async Task<object> ViewHeatAsync(int withinMinutes)
    {
        var sinceDate = DateTime.UtcNow.AddMinutes(-Math.Clamp(withinMinutes, 1, 525600)).Date;
        var q = _db.SpViewAccesses.Where(v => v.AccessDate >= sinceDate);

        var auditViews = await q.SumAsync(v => (long?)v.AccessCount) ?? 0;
        var distinctUsers = await q.Select(v => v.UserLogin).Distinct().CountAsync();
        var distinctDocs = await q.Select(v => v.DocLocation).Distinct().CountAsync();

        var auditTopDocs = await q.Where(v => v.DocLocation != null)
            .GroupBy(v => v.DocLocation)
            .Select(g => new { doc = g.Key, views = g.Sum(x => x.AccessCount), users = g.Select(x => x.UserLogin).Distinct().Count() })
            .OrderByDescending(x => x.views).Take(10).ToListAsync();
        var auditTopUsers = await q.Where(v => v.UserLogin != null)
            .GroupBy(v => v.UserLogin)
            .Select(g => new { user = g.Key, views = g.Sum(x => x.AccessCount), docs = g.Select(x => x.DocLocation).Distinct().Count() })
            .OrderByDescending(x => x.views).Take(10).ToListAsync();

        if (auditViews > 0 || distinctDocs > 0)
        {
            return new
            {
                windowMinutes = withinMinutes,
                totalViews = auditViews,
                distinctUsers,
                distinctDocs,
                topDocs = auditTopDocs,
                topUsers = auditTopUsers,
                // sp_view_access 现在同时接受"SharePoint 审计 View"和"IIS 日志访问热度（含用户名）"两个来源
                // （组键一致，见 ViewAccessKeys），因此这里标注为合并口径。
                source = "ViewAccess(SPAudit+IIS)"
            };
        }

        // —— 现场缺口补充（2026-09-22）——
        // sp_view_access 依赖 SharePoint 审计的 View 事件，而现场实测：**直接下载/预览归档文件不产生 View 审计**
        // （近 30 分钟审计条目 = 0），于是"访问热度"页签长期空态——模块看着有、其实没数据。
        // 系统里已经有另一条**可靠**的文档访问数据源：IIS 日志采集（doc_access_summary，逐文档访问次数/最后访问），
        // 归档的"近 N 天未访问"判定用的就是它。这里做**回退**：审计无数据时用 IIS 口径，并显式标注 source，
        // 绝不把两个口径的计数相加（会重复计数）。IIS 口径没有用户维度（cs-username 未落库），users 置空。
        var iisRows = await _db.DocAccessSummaries.AsNoTracking()
            .Where(d => d.LastAccessUtc != null || d.LastViewUtc != null || d.AccessCount30d > 0)
            .Select(d => new { d.DocUrlNorm, d.AccessCount30d, Last = d.LastAccessUtc ?? d.LastViewUtc })
            .ToListAsync();

        if (iisRows.Count == 0)
        {
            return new
            {
                windowMinutes = withinMinutes,
                totalViews = 0L,
                distinctUsers = 0,
                distinctDocs = 0,
                topDocs = auditTopDocs,
                topUsers = auditTopUsers,
                source = "none"
            };
        }

        var topIisDocs = iisRows.Where(x => !string.IsNullOrWhiteSpace(x.DocUrlNorm))
            .OrderByDescending(x => x.AccessCount30d).ThenByDescending(x => x.Last)
            .Take(10)
            .Select(x => new { doc = x.DocUrlNorm, views = (long)Math.Max(1, x.AccessCount30d), users = 0 })
            .ToList();

        return new
        {
            windowMinutes = withinMinutes,
            totalViews = iisRows.Sum(x => (long)Math.Max(1, x.AccessCount30d)),
            distinctUsers = 0,
            distinctDocs = iisRows.Select(x => x.DocUrlNorm).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().Count(),
            topDocs = topIisDocs,
            topUsers = new List<object>(),
            source = "IIS"
        };
    }

    /// <summary>某文档的访问者明细（谁看了多少次）；或某用户的访问文档明细。二者按 doc/user 过滤。</summary>
    public async Task<object> ViewDetailAsync(string? doc, string? user, int withinMinutes, int page, int pageSize)
    {
        var sinceDate = DateTime.UtcNow.AddMinutes(-Math.Clamp(withinMinutes, 1, 525600)).Date;
        pageSize = Math.Clamp(pageSize, 1, 500);
        page = Math.Max(1, page);
        var q = _db.SpViewAccesses.Where(v => v.AccessDate >= sinceDate);
        if (!string.IsNullOrWhiteSpace(doc)) q = q.Where(v => v.DocLocation != null && v.DocLocation.Contains(doc));
        if (!string.IsNullOrWhiteSpace(user)) q = q.Where(v => v.UserLogin != null && v.UserLogin.Contains(user));

        var total = await q.CountAsync();
        var items = await q.OrderByDescending(v => v.LastAtUtc)
            .Select(v => new { v.UserLogin, v.DocLocation, v.AccessDate, v.AccessCount, v.FirstAtUtc, v.LastAtUtc })
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
        return new { total, page, pageSize, items };
    }
}
