using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Models;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Infrastructure;

/// <summary>
/// 邮件发送记录写入器：把一次发送的逐收件人结果落 notification_log。
/// 失败只吞、不影响主流程；调用方在自己的 DbContext 作用域内调用（通常已无其它待保存变更）。
/// </summary>
public static class NotificationLogStore
{
    public static async Task WriteAsync(MonitoringDbContext db, AlertNotification note, string category,
        IReadOnlyList<NotificationSendResult> results, DateTime nowUtc, CancellationToken ct = default)
    {
        if (results == null || results.Count == 0) return;
        try
        {
            foreach (var r in results)
            {
                db.NotificationLogs.Add(new NotificationLog
                {
                    SentAt = nowUtc,
                    Category = category,
                    RuleCode = note.RuleCode,
                    Level = note.Level.ToString(),
                    Recipient = r.Recipient,
                    Subject = Trunc(r.Subject, 300),
                    ObjectType = note.ObjectType,
                    ObjectName = Trunc(note.ObjectName, 200),
                    Success = r.Success,
                    Error = Trunc(r.Error, 500),
                });
            }
            await db.SaveChangesAsync(ct);
        }
        catch { /* 发送记录写入失败不影响主流程 */ }
    }

    private static string? Trunc(string? s, int max) => string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max);
}
