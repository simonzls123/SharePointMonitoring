using System.Net;
using System.Net.Mail;
using System.Text;
using Microsoft.Extensions.Logging;
using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Notifications;

/// <summary>SMTP 配置（绑定自 Monitoring:Notification 节）。</summary>
public sealed class NotificationOptions
{
    public bool Enabled { get; set; } = false;
    public string SmtpHost { get; set; } = string.Empty;
    public int SmtpPort { get; set; } = 25;
    public bool UseSsl { get; set; } = false;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string FromAddress { get; set; } = "no-reply@contoso.local";
    public string FromName { get; set; } = "SharePoint Monitoring";
    public List<NotificationRecipient> Recipients { get; set; } = new();
    public string PlatformUrl { get; set; } = "http://localhost:5173";

    /// <summary>单封邮件最大发送尝试次数（含首次）。</summary>
    public int MaxSendAttempts { get; set; } = 3;
}

/// <summary>邮件发送抽象，便于测试。</summary>
public interface IEmailSender
{
    Task SendAsync(string to, string subject, string htmlBody, CancellationToken ct = default);
}

/// <summary>SMTP 实现。</summary>
public sealed class SmtpEmailSender : IEmailSender
{
    private readonly NotificationOptions _options;
    public SmtpEmailSender(NotificationOptions options) => _options = options;

    public async Task SendAsync(string to, string subject, string htmlBody, CancellationToken ct = default)
    {
        using var client = new SmtpClient(_options.SmtpHost, _options.SmtpPort)
        {
            EnableSsl = _options.UseSsl,
            Credentials = string.IsNullOrEmpty(_options.Username)
                ? CredentialCache.DefaultNetworkCredentials
                : new NetworkCredential(_options.Username, _options.Password)
        };
        using var msg = new MailMessage
        {
            From = new MailAddress(_options.FromAddress, _options.FromName, Encoding.UTF8),
            Subject = subject,
            Body = htmlBody,
            IsBodyHtml = true,
            SubjectEncoding = Encoding.UTF8,
            BodyEncoding = Encoding.UTF8
        };
        msg.To.Add(to);
        await client.SendMailAsync(msg, ct).ConfigureAwait(false);
    }
}

/// <summary>记录发送的内存假实现，用于测试。</summary>
public sealed class CapturingEmailSender : IEmailSender
{
    public List<(string To, string Subject, string Body)> Sent { get; } = new();
    public Task SendAsync(string to, string subject, string htmlBody, CancellationToken ct = default)
    { Sent.Add((to, subject, htmlBody)); return Task.CompletedTask; }
}

/// <summary>
/// 通知服务（设计文档 11 / 17.2）。
/// - 按 Recipient 的 MinLevel/ObjectTypeFilter 路由
/// - HTML 邮件含规则、对象、当前值、阈值、平台链接
/// - 发送失败按退避重试，最终失败记日志但不影响预警主流程
/// - 用 IEmailSender 抽象 SMTP，使逻辑可测
/// </summary>
public sealed class NotificationService
{
    private readonly NotificationOptions _options;
    private readonly IEmailSender _sender;
    private readonly ILogger<NotificationService>? _logger;

    public NotificationService(NotificationOptions options, IEmailSender sender, ILogger<NotificationService>? logger = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _logger = logger;
    }

    /// <summary>发送并返回每个收件人的结果（用于上层落"发送记录"）。未启用/无收件人时返回空列表。</summary>
    public async Task<IReadOnlyList<NotificationSendResult>> NotifyAsync(AlertNotification alert, CancellationToken ct = default)
    {
        var results = new List<NotificationSendResult>();
        if (!_options.Enabled) return results;

        var recipients = SelectRecipients(alert);
        if (recipients.Count == 0) return results;

        var subject = BuildSubject(alert);
        var body = BuildHtmlBody(alert);

        foreach (var r in recipients)
        {
            var (ok, error) = await SendWithRetryAsync(r.Email, subject, body, ct).ConfigureAwait(false);
            results.Add(new NotificationSendResult(r.Email, subject, ok, error));
        }
        return results;
    }

    private async Task<(bool ok, string? error)> SendWithRetryAsync(string to, string subject, string body, CancellationToken ct)
    {
        var maxAttempts = Math.Max(1, _options.MaxSendAttempts);
        string? lastError = null;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                await _sender.SendAsync(to, subject, body, ct).ConfigureAwait(false);
                return (true, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return (false, "已取消");
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                lastError = ex.Message;
                _logger?.LogWarning(ex, "通知邮件发送失败（第 {Attempt}/{Max} 次），将退避重试：{To} | {Subject}", attempt, maxAttempts, to, subject);
                try { await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return (false, "已取消"); }
            }
            catch (Exception ex)
            {
                // SMTP 最终失败不影响预警主流程，但必须留下痕迹便于排查
                lastError = ex.Message;
                _logger?.LogError(ex, "通知邮件发送最终失败：{To} | {Subject}", to, subject);
            }
        }
        return (false, lastError);
    }

    internal List<NotificationRecipient> SelectRecipients(AlertNotification alert)
    {
        // 升级判定：预警已持续多久（最近触发 - 首次触发）。恢复通知不参与升级抑制。
        var ageMinutes = (alert.LastTriggeredUtc - alert.FirstTriggeredUtc).TotalMinutes;
        var list = new List<NotificationRecipient>();
        foreach (var r in _options.Recipients)
        {
            if (alert.Level < r.MinLevel) continue;
            if (!string.IsNullOrEmpty(r.ObjectTypeFilter) &&
                !string.Equals(r.ObjectTypeFilter, alert.ObjectType, StringComparison.OrdinalIgnoreCase))
                continue;
            // 升级层级：未达到该接收人的升级时长则跳过（恢复通知豁免，以便闭环通知到所有相关人）
            if (!alert.IsRecovery && r.EscalateAfterMinutes > 0 && ageMinutes < r.EscalateAfterMinutes)
                continue;
            list.Add(r);
        }
        return list;
    }

    internal static string BuildSubject(AlertNotification a)
        => a.IsRecovery
            ? $"[已恢复] {a.Environment} | {a.RuleName} | {a.ObjectName ?? a.ObjectType}"
            : $"[{a.Level}] {a.Environment} | {a.RuleName} | {a.ObjectName ?? a.ObjectType}";

    internal string BuildHtmlBody(AlertNotification a)
    {
        var color = a.IsRecovery ? "#67c23a"
            : a.Level switch { AlertLevel.Red => "#f56c6c", AlertLevel.Yellow => "#e6a23c", _ => "#909399" };
        var heading = a.IsRecovery ? $"[已恢复] {WebUtility.HtmlEncode(a.RuleName)}" : $"[{a.Level}] {WebUtility.HtmlEncode(a.RuleName)}";
        var sb = new StringBuilder();
        sb.Append("<div style='font-family:Segoe UI,Helvetica,Arial,sans-serif;font-size:14px;color:#303133'>");
        sb.Append($"<h3 style='color:{color};margin:0 0 12px'>{heading}</h3>");
        sb.Append("<table cellpadding='6' cellspacing='0' border='0' style='border-collapse:collapse'>");
        AppendRow(sb, "规则代码", a.RuleCode);
        AppendRow(sb, "环境", a.Environment);
        AppendRow(sb, "对象类型", a.ObjectType);
        AppendRow(sb, "对象", a.ObjectName);
        AppendRow(sb, "当前值", a.CurrentValue);
        AppendRow(sb, "阈值", a.Threshold);
        AppendRow(sb, "首次触发", a.FirstTriggeredUtc.ToString("yyyy-MM-dd HH:mm:ss") + " UTC");
        AppendRow(sb, "最近触发", a.LastTriggeredUtc.ToString("yyyy-MM-dd HH:mm:ss") + " UTC");
        AppendRow(sb, "摘要", a.Summary);
        sb.Append("</table>");
        if (!string.IsNullOrEmpty(a.Detail))
            sb.Append($"<p style='color:#606266'>{WebUtility.HtmlEncode(a.Detail)}</p>");
        sb.Append($"<p><a href='{WebUtility.HtmlEncode(a.LinkUrl ?? _options.PlatformUrl)}'>进入平台查看</a></p>");
        sb.Append("</div>");
        return sb.ToString();
    }

    private static void AppendRow(StringBuilder sb, string label, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        sb.Append("<tr>")
          .Append($"<td style='color:#909399;padding-right:12px'>{label}</td>")
          .Append($"<td>{WebUtility.HtmlEncode(value)}</td>")
          .Append("</tr>");
    }
}
