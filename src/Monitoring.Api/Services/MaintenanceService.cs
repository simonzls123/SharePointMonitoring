using Microsoft.EntityFrameworkCore;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Services;

/// <summary>
/// 维护窗口 / 临时静默服务（设计文档运维）。
/// 维护窗口与临时静默同构：临时静默 = 一个范围限定、短时长的维护窗口。
/// AlertEvaluationJob 评估时跳过窗口内对象的通知。
/// </summary>
public sealed class MaintenanceService
{
    private readonly MonitoringDbContext _db;
    private readonly AuditService _audit;

    public MaintenanceService(MonitoringDbContext db, AuditService audit) { _db = db; _audit = audit; }

    public async Task<object> ListAsync(bool activeOnly)
    {
        var now = DateTime.UtcNow;
        var q = _db.MaintenanceWindows.AsQueryable();
        if (activeOnly) q = q.Where(w => w.EndUtc > now);
        var items = await q.OrderByDescending(w => w.StartUtc).Take(200)
            .Select(w => new
            {
                w.Id, w.Name, w.ScopeObjectType, w.ScopeObjectId, w.StartUtc, w.EndUtc, w.CreatedBy, w.Reason, w.CreatedAt,
                Active = w.StartUtc <= now && w.EndUtc > now
            }).ToListAsync();
        return new { total = items.Count, items };
    }

    public async Task<MaintenanceWindow> CreateAsync(string name, string? scopeObjectType, long? scopeObjectId,
        DateTime startUtc, DateTime endUtc, string? reason, string actor)
    {
        var w = new MaintenanceWindow
        {
            Name = name, ScopeObjectType = scopeObjectType, ScopeObjectId = scopeObjectId,
            StartUtc = startUtc, EndUtc = endUtc, Reason = reason, CreatedBy = actor, CreatedAt = DateTime.UtcNow
        };
        _db.MaintenanceWindows.Add(w);
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "CreateMaintenanceWindow", "MaintenanceWindow", w.Id.ToString(), $"{scopeObjectType}:{scopeObjectId} {startUtc:u}~{endUtc:u}");
        return w;
    }

    /// <summary>临时静默：对单个对象静默 N 小时（等价于创建一个短维护窗口）。</summary>
    public Task<MaintenanceWindow> SilenceAsync(string objectType, long? objectId, int hours, string? reason, string actor)
    {
        var now = DateTime.UtcNow;
        return CreateAsync($"临时静默 {objectType}:{objectId}", objectType, objectId, now, now.AddHours(Math.Clamp(hours, 1, 720)), reason, actor);
    }

    public async Task<bool> DeleteAsync(long id, string actor)
    {
        var w = await _db.MaintenanceWindows.FirstOrDefaultAsync(x => x.Id == id);
        if (w == null) return false;
        _db.MaintenanceWindows.Remove(w);
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "DeleteMaintenanceWindow", "MaintenanceWindow", id.ToString(), null);
        return true;
    }
}

/// <summary>预警 SLA 统计：MTTA（平均确认时长）/ MTTR（平均恢复时长）。</summary>
public sealed class AlertStatsService
{
    private readonly MonitoringDbContext _db;
    public AlertStatsService(MonitoringDbContext db) => _db = db;

    public async Task<object> GetSlaAsync(int days)
    {
        var since = DateTime.UtcNow.AddDays(-Math.Clamp(days, 1, 365));
        var events = await _db.AlertEvents
            .Where(a => a.FirstTriggeredAt >= since)
            .Select(a => new { a.Id, a.AlertLevel, a.FirstTriggeredAt, a.AckedAt, a.ResolvedAt, a.ClosedAt })
            .ToListAsync();

        // MTTA：确认时长（分钟）；MTTR：恢复（自动 Resolved 或人工 Closed）时长（分钟）
        var ackDurations = events.Where(e => e.AckedAt != null)
            .Select(e => (e.AckedAt!.Value - e.FirstTriggeredAt).TotalMinutes).Where(m => m >= 0).ToList();
        var resolveDurations = events
            .Select(e => (end: e.ResolvedAt ?? e.ClosedAt, e.FirstTriggeredAt))
            .Where(x => x.end != null)
            .Select(x => (x.end!.Value - x.FirstTriggeredAt).TotalMinutes).Where(m => m >= 0).ToList();

        double? Avg(List<double> xs) => xs.Count > 0 ? Math.Round(xs.Average(), 1) : null;
        double? Pct(List<double> xs, double p)
        {
            if (xs.Count == 0) return null;
            var sorted = xs.OrderBy(x => x).ToList();
            var idx = (int)Math.Ceiling(sorted.Count * p) - 1;
            return Math.Round(sorted[Math.Clamp(idx, 0, sorted.Count - 1)], 1);
        }

        return new
        {
            windowDays = days,
            totalEvents = events.Count,
            acknowledged = ackDurations.Count,
            resolved = resolveDurations.Count,
            mttaMinutes = Avg(ackDurations),
            mttaP90Minutes = Pct(ackDurations, 0.9),
            mttrMinutes = Avg(resolveDurations),
            mttrP90Minutes = Pct(resolveDurations, 0.9),
            byLevel = events.GroupBy(e => e.AlertLevel).Select(g => new { level = g.Key, count = g.Count() })
        };
    }
}
