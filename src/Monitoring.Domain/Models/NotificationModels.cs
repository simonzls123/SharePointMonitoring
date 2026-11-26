using Monitoring.Domain.Enums;

namespace Monitoring.Domain.Models;

/// <summary>预警通知内容（设计文档 11.2 / 17.2）。</summary>
public sealed class AlertNotification
{
    public string RuleName { get; set; } = string.Empty;
    public string RuleCode { get; set; } = string.Empty;
    public AlertLevel Level { get; set; }
    public string? ObjectType { get; set; }
    public string? ObjectName { get; set; }
    public string? CurrentValue { get; set; }
    public string? Threshold { get; set; }
    public DateTime FirstTriggeredUtc { get; set; }
    public DateTime LastTriggeredUtc { get; set; }
    public string? Summary { get; set; }
    public string? Detail { get; set; }
    public string Environment { get; set; } = "PROD";
    public string? LinkUrl { get; set; }

    /// <summary>是否为恢复通知（指标回落、预警自动解除）。</summary>
    public bool IsRecovery { get; set; }
}

/// <summary>通知接收人。</summary>
public sealed class NotificationRecipient
{
    public string Email { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public AlertLevel MinLevel { get; set; } = AlertLevel.Yellow;
    public string? ObjectTypeFilter { get; set; } // null = 全部

    /// <summary>
    /// 升级层级：预警持续未恢复达到此分钟数后才通知此接收人（设计文档：未确认则升级）。
    /// 0 = 一线（立即通知）；30 = 二线/经理（持续 30 分钟仍未恢复才介入）。
    /// </summary>
    public int EscalateAfterMinutes { get; set; } = 0;
}

/// <summary>单次发送结果（供上层落"发送记录"）。</summary>
public sealed record NotificationSendResult(string Recipient, string Subject, bool Success, string? Error);
