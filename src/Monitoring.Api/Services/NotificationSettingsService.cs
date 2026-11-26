using System.Text.Json;
using Archive.Core.Abstractions;
using Microsoft.EntityFrameworkCore;
using Monitoring.Api.Contracts;
using Monitoring.Domain.Notifications;
using Monitoring.Infrastructure;
using Monitoring.Infrastructure.Entities;

namespace Monitoring.Api.Services;

/// <summary>
/// 邮件通知设置服务：有效配置 = DB 覆盖层(notification_setting) ?? appsettings(Monitoring:Notification)。
/// 配置页读写（密码掩码、PUT 留空保留原值）+ 发送测试邮件（绕过启用开关，便于开启前先验）。
/// Worker 侧用 NotificationSettingsStore.ResolveAsync 实时读同一份，改动即时生效、无需重启。
/// </summary>
public sealed class NotificationSettingsService
{
    private readonly MonitoringDbContext _db;
    private readonly IConfiguration _cfg;
    private readonly AuditService _audit;
    private readonly IClock _clock;
    private readonly ILogger<NotificationSettingsService>? _logger;

    public NotificationSettingsService(MonitoringDbContext db, IConfiguration cfg, AuditService audit, IClock clock,
        ILogger<NotificationSettingsService>? logger = null)
    { _db = db; _cfg = cfg; _audit = audit; _clock = clock; _logger = logger; }

    private static string? Nz(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private NotificationOptions Defaults()
    {
        var o = new NotificationOptions();
        _cfg.GetSection("Monitoring:Notification").Bind(o);
        return o;
    }

    public Task<NotificationOptions> GetEffectiveAsync() => NotificationSettingsStore.ResolveAsync(_db, Defaults());

    /// <summary>配置页读取：有效值 + 密码掩码（仅 passwordSet 标志，不回显）+ 覆盖来源。</summary>
    public async Task<object> GetForEditAsync()
    {
        var e = await GetEffectiveAsync();
        var row = await _db.NotificationSettings.AsNoTracking().FirstOrDefaultAsync();
        return new
        {
            enabled = e.Enabled,
            smtpHost = e.SmtpHost,
            smtpPort = e.SmtpPort,
            useSsl = e.UseSsl,
            username = e.Username,
            passwordSet = !string.IsNullOrEmpty(e.Password),
            fromAddress = e.FromAddress,
            fromName = e.FromName,
            platformUrl = e.PlatformUrl,
            recipients = e.Recipients.Select(r => new
            {
                email = r.Email,
                displayName = r.DisplayName,
                minLevel = r.MinLevel.ToString(),
                objectTypeFilter = r.ObjectTypeFilter,
                escalateAfterMinutes = r.EscalateAfterMinutes
            }),
            overridden = row != null,
            updatedBy = row?.UpdatedBy,
            updatedAt = row?.UpdatedAt,
            note = "改动即时生效（Worker 每轮预警评估实时读取本表，无需重启）；密码只读、不回显，保存时留空=保留原密码。"
        };
    }

    /// <summary>更新覆盖层。密码留空=保留原值；收件人整份覆盖。仅 SystemAdmin，写审计。</summary>
    public async Task UpdateAsync(NotificationSettingsRequest req, string actor)
    {
        var row = await _db.NotificationSettings.FirstOrDefaultAsync();
        if (row == null) { row = new NotificationSetting(); _db.NotificationSettings.Add(row); }
        row.Enabled = req.Enabled;
        row.SmtpHost = Nz(req.SmtpHost);
        row.SmtpPort = req.SmtpPort;
        row.UseSsl = req.UseSsl;
        row.Username = Nz(req.Username);
        if (!string.IsNullOrWhiteSpace(req.Password)) row.Password = req.Password;   // 留空=保留原密码
        row.FromAddress = Nz(req.FromAddress);
        row.FromName = Nz(req.FromName);
        row.PlatformUrl = Nz(req.PlatformUrl);
        if (req.Recipients != null)
            row.RecipientsJson = JsonSerializer.Serialize(req.Recipients.Select(r => new
            {
                email = r.Email,
                displayName = r.DisplayName,
                minLevel = r.MinLevel,
                objectTypeFilter = r.ObjectTypeFilter,
                escalateAfterMinutes = r.EscalateAfterMinutes
            }));
        row.UpdatedBy = actor;
        row.UpdatedAt = _clock.UtcNow;
        await _db.SaveChangesAsync();
        await _audit.WriteAsync(actor, "UpdateNotificationSettings", "NotificationSetting", row.Id.ToString(),
            $"enabled={row.Enabled};host={row.SmtpHost};port={row.SmtpPort};recipients={req.Recipients?.Count ?? -1}");
    }

    /// <summary>发送测试邮件（用当前有效配置，绕过 Enabled 开关，便于开启前先验证投递）。</summary>
    public async Task<(bool ok, string message)> SendTestAsync(string? to, string actor)
    {
        var e = await GetEffectiveAsync();
        if (string.IsNullOrWhiteSpace(e.SmtpHost)) return (false, "未配置 SMTP 主机");
        var target = Nz(to) ?? e.Recipients.FirstOrDefault()?.Email ?? Nz(e.FromAddress);
        if (string.IsNullOrWhiteSpace(target)) return (false, "未指定收件人，也无默认收件人/发件人地址");

        var sender = new SmtpEmailSender(e);
        const string subject = "[测试] SharePoint 监控邮件通知";
        var body = "<div style='font-family:Segoe UI,Arial,sans-serif;font-size:14px;color:#303133'>"
                 + "<h3 style='color:#409eff;margin:0 0 12px'>邮件通知配置测试成功</h3>"
                 + "<p>这是一封来自 <b>SharePoint 监测预警系统</b> 的测试邮件。</p>"
                 + $"<p>SMTP：{System.Net.WebUtility.HtmlEncode(e.SmtpHost)}:{e.SmtpPort}（SSL={e.UseSsl}）<br/>"
                 + $"发件人：{System.Net.WebUtility.HtmlEncode(e.FromAddress)}<br/>"
                 + $"触发人：{System.Net.WebUtility.HtmlEncode(actor)}</p>"
                 + "<p style='color:#909399'>收到本邮件说明 SMTP 配置可用。启用开关后，新预警/恢复及各类事件提醒将自动发送。</p></div>";
        bool ok; string? err = null;
        try { await sender.SendAsync(target, subject, body); ok = true; }
        catch (Exception ex) { ok = false; err = ex.Message; _logger?.LogWarning(ex, "测试邮件发送失败"); }

        // 落发送记录（测试也留痕）
        try
        {
            _db.NotificationLogs.Add(new NotificationLog
            {
                SentAt = _clock.UtcNow, Category = "Test", RuleCode = "TEST", Level = "Yellow",
                Recipient = target, Subject = subject, ObjectType = "Test", Success = ok,
                Error = err != null && err.Length > 500 ? err.Substring(0, 500) : err
            });
            await _db.SaveChangesAsync();
        }
        catch { /* 记录失败不影响测试结果 */ }

        await _audit.WriteAsync(actor, "SendTestNotification", "NotificationSetting", "-", $"to={target};host={e.SmtpHost};ok={ok}");
        return ok ? (true, $"测试邮件已发送至 {target}") : (false, "发送失败：" + err);
    }

    /// <summary>最近发送记录（倒序，默认 100，最多 500）。</summary>
    public async Task<object> GetLogAsync(int take = 100)
    {
        take = Math.Clamp(take, 1, 500);
        var rows = await _db.NotificationLogs.AsNoTracking()
            .OrderByDescending(l => l.Id).Take(take)
            .Select(l => new { l.Id, sentAt = l.SentAt, category = l.Category, ruleCode = l.RuleCode, level = l.Level, recipient = l.Recipient, subject = l.Subject, objectName = l.ObjectName, success = l.Success, error = l.Error })
            .ToListAsync();
        return new { items = rows };
    }
}
