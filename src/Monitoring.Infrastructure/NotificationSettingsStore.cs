using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;
using Monitoring.Domain.Notifications;

namespace Monitoring.Infrastructure;

/// <summary>
/// 通知配置解析：有效配置 = appsettings(Monitoring:Notification) 默认，叠加 DB 覆盖层(notification_setting) 非空字段。
/// 供 API（配置页 / 测试发送）与 Worker（每轮预警评估实时读取）共用 —— 单一真相源 + 改动即时生效。
/// 不依赖 IConfiguration：调用方先把 appsettings 绑成 NotificationOptions 传入（保持分层）。
/// </summary>
public static class NotificationSettingsStore
{
    private sealed record RecipientDto(string? Email, string? DisplayName, string? MinLevel, string? ObjectTypeFilter, int? EscalateAfterMinutes);

    /// <summary>有效配置 = defaults（来自 appsettings）叠加 DB 行非空字段。不修改传入的 defaults。</summary>
    public static async Task<NotificationOptions> ResolveAsync(MonitoringDbContext db, NotificationOptions defaults, CancellationToken ct = default)
    {
        var opts = Clone(defaults);
        var row = await db.NotificationSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        if (row == null) return opts;

        if (row.Enabled.HasValue) opts.Enabled = row.Enabled.Value;
        if (!string.IsNullOrWhiteSpace(row.SmtpHost)) opts.SmtpHost = row.SmtpHost!;
        if (row.SmtpPort is > 0) opts.SmtpPort = row.SmtpPort!.Value;
        if (row.UseSsl.HasValue) opts.UseSsl = row.UseSsl.Value;
        if (!string.IsNullOrWhiteSpace(row.Username)) opts.Username = row.Username;
        if (!string.IsNullOrWhiteSpace(row.Password)) opts.Password = row.Password;
        if (!string.IsNullOrWhiteSpace(row.FromAddress)) opts.FromAddress = row.FromAddress!;
        if (!string.IsNullOrWhiteSpace(row.FromName)) opts.FromName = row.FromName!;
        if (!string.IsNullOrWhiteSpace(row.PlatformUrl)) opts.PlatformUrl = row.PlatformUrl!;

        var recips = ParseRecipients(row.RecipientsJson);
        if (recips != null) opts.Recipients = recips;   // DB 配了收件人就整份覆盖（"[]" = 显式清空）
        return opts;
    }

    /// <summary>解析收件人 JSON。null/空白 → null（回退默认）；合法数组 → 列表。</summary>
    public static List<NotificationRecipient>? ParseRecipients(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var dtos = JsonSerializer.Deserialize<List<RecipientDto>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (dtos == null) return null;
            var list = new List<NotificationRecipient>();
            foreach (var d in dtos)
            {
                if (string.IsNullOrWhiteSpace(d.Email)) continue;
                list.Add(new NotificationRecipient
                {
                    Email = d.Email!.Trim(),
                    DisplayName = d.DisplayName,
                    ObjectTypeFilter = string.IsNullOrWhiteSpace(d.ObjectTypeFilter) ? null : d.ObjectTypeFilter,
                    EscalateAfterMinutes = d.EscalateAfterMinutes ?? 0,
                    MinLevel = Enum.TryParse<AlertLevel>(d.MinLevel, true, out var lvl) ? lvl : AlertLevel.Yellow,
                });
            }
            return list;
        }
        catch { return null; }
    }

    private static NotificationOptions Clone(NotificationOptions s) => new()
    {
        Enabled = s.Enabled,
        SmtpHost = s.SmtpHost,
        SmtpPort = s.SmtpPort,
        UseSsl = s.UseSsl,
        Username = s.Username,
        Password = s.Password,
        FromAddress = s.FromAddress,
        FromName = s.FromName,
        PlatformUrl = s.PlatformUrl,
        MaxSendAttempts = s.MaxSendAttempts,
        Recipients = new List<NotificationRecipient>(s.Recipients),
    };
}
