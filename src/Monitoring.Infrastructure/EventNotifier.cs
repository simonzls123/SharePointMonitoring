using Microsoft.Extensions.Logging;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;
using Monitoring.Domain.Notifications;

namespace Monitoring.Infrastructure;

/// <summary>
/// 事件邮件发送器：用于"非预警状态机"的临时事件（归档/还原失败、保留到期、后台任务失败、每日摘要）。
/// 复用通知管道——解析 DB 有效配置（覆盖 appsettings）；Enabled=false / 无 SMTP / 无收件人时静默跳过；
/// 按收件人「最低等级 / 对象过滤」路由（事件无升级，FirstTriggered=LastTriggered → 仅 EscalateAfterMinutes=0 的收件人收到）。
/// 失败只记日志，绝不影响主流程。API 与 Worker 共用。
/// </summary>
public static class EventNotifier
{
    /// <summary>构造一条事件通知（FirstTriggered=LastTriggered=now，即时送达，不参与升级）。</summary>
    public static AlertNotification Event(string ruleCode, string ruleName, AlertLevel level,
        string objectType, string? objectName, string summary, DateTime nowUtc, string? detail = null)
        => new()
        {
            RuleCode = ruleCode, RuleName = ruleName, Level = level,
            ObjectType = objectType, ObjectName = objectName, Summary = summary, Detail = detail,
            FirstTriggeredUtc = nowUtc, LastTriggeredUtc = nowUtc, IsRecovery = false,
        };

    /// <summary>解析有效配置并发送事件邮件；未启用/未配置时静默返回。</summary>
    public static async Task SendEventAsync(MonitoringDbContext db, NotificationOptions defaults,
        AlertNotification note, ILogger? logger = null, CancellationToken ct = default)
    {
        try
        {
            var opts = await NotificationSettingsStore.ResolveAsync(db, defaults, ct);
            if (!opts.Enabled || string.IsNullOrWhiteSpace(opts.SmtpHost) || opts.Recipients.Count == 0) return;
            var svc = new NotificationService(opts, new SmtpEmailSender(opts));
            var results = await svc.NotifyAsync(note, ct);
            var category = string.Equals(note.RuleCode, "DAILY_DIGEST", StringComparison.OrdinalIgnoreCase) ? "Digest" : "Event";
            await NotificationLogStore.WriteAsync(db, note, category, results, note.LastTriggeredUtc, ct);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "事件邮件发送失败：{Rule}", note.RuleName);
        }
    }
}
