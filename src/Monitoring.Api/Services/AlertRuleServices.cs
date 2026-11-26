using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Contracts;
using Monitoring.Infrastructure;

namespace Monitoring.Api.Services;

/// <summary>预警处理服务（设计文档 13.4）。</summary>
public sealed class AlertService
{
    private readonly MonitoringDbContext _db;
    private readonly AuditService _audit;

    public AlertService(MonitoringDbContext db, AuditService audit)
    {
        _db = db;
        _audit = audit;
    }

    public async Task<object> GetAlertsAsync(string? level, string? status, string? objectType, string? keyword,
        int page = 1, int pageSize = 50)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 500);

        var query =
            from a in _db.AlertEvents
            join r in _db.AlertRules on a.RuleId equals r.Id into rj
            from r in rj.DefaultIfEmpty()
            select new { a, RuleName = r != null ? r.RuleName : null, RuleCode = r != null ? r.RuleCode : null };

        if (!string.IsNullOrWhiteSpace(level)) query = query.Where(x => x.a.AlertLevel == level);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(x => x.a.Status == status);
        if (!string.IsNullOrWhiteSpace(objectType)) query = query.Where(x => x.a.ObjectType == objectType);
        if (!string.IsNullOrWhiteSpace(keyword)) query = query.Where(x => x.a.ObjectName != null && x.a.ObjectName.Contains(keyword));

        var total = await query.CountAsync();
        var items = await query.OrderByDescending(x => x.a.LastTriggeredAt)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new
            {
                x.a.Id, x.RuleName, x.RuleCode, x.a.AlertLevel, x.a.ObjectType, x.a.ObjectId, x.a.ObjectName,
                x.a.CurrentValue, x.a.ThresholdValue, x.a.FirstTriggeredAt, x.a.LastTriggeredAt, x.a.Status, x.a.Summary
            }).ToListAsync();

        return new { total, page, pageSize, items };
    }

    public async Task<bool> AckAsync(long id, string? comment, string actor)
    {
        var alert = await _db.AlertEvents.FirstOrDefaultAsync(a => a.Id == id);
        if (alert == null) return false;
        alert.Status = "Acknowledged";
        alert.AckComment = comment;
        alert.AckedAt ??= DateTime.UtcNow; // 仅记首次确认时间（MTTA）
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "AckAlert", "AlertEvent", id.ToString(), comment);
        return true;
    }

    public async Task<bool> CloseAsync(long id, string? reason, string actor)
    {
        var alert = await _db.AlertEvents.FirstOrDefaultAsync(a => a.Id == id);
        if (alert == null) return false;
        alert.Status = "Closed";
        alert.CloseReason = reason;
        alert.ClosedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "CloseAlert", "AlertEvent", id.ToString(), reason);
        return true;
    }
}

/// <summary>规则配置服务（设计文档 13.5）。修改需审计。</summary>
public sealed class RuleService
{
    private readonly MonitoringDbContext _db;
    private readonly AuditService _audit;

    public RuleService(MonitoringDbContext db, AuditService audit)
    {
        _db = db;
        _audit = audit;
    }

    public async Task<object> GetRulesAsync()
    {
        var rules = await _db.AlertRules.OrderBy(r => r.RuleCode)
            .Select(r => new
            {
                r.Id, r.RuleCode, r.RuleName, r.ScopeType, r.MetricName, r.Comparison,
                r.YellowThreshold, r.RedThreshold, r.DurationMinutes, r.SilenceMinutes, r.RecoveryPeriods, r.Unit, r.Enabled
            }).ToListAsync();
        return new { total = rules.Count, items = rules };
    }

    public async Task<bool> UpdateRuleAsync(long id, RuleUpdateRequest req, string actor)
    {
        var rule = await _db.AlertRules.FirstOrDefaultAsync(r => r.Id == id);
        if (rule == null) return false;

        if (req.YellowThreshold.HasValue) rule.YellowThreshold = req.YellowThreshold;
        if (req.RedThreshold.HasValue) rule.RedThreshold = req.RedThreshold;
        if (req.DurationMinutes.HasValue) rule.DurationMinutes = req.DurationMinutes.Value;
        if (req.SilenceMinutes.HasValue) rule.SilenceMinutes = req.SilenceMinutes.Value;
        if (req.Enabled.HasValue) rule.Enabled = req.Enabled.Value;

        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "UpdateRule", "AlertRule", id.ToString(),
            $"yellow={rule.YellowThreshold},red={rule.RedThreshold},duration={rule.DurationMinutes},enabled={rule.Enabled}");
        return true;
    }
}
