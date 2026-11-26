using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Monitoring.Infrastructure.Entities;

/// <summary>agent_token 表（设计文档 15.2）。每个 Agent 独立 Token，中心存 hash。</summary>
[Table("agent_token")]
public class AgentToken
{
    [Key] public long Id { get; set; }
    [MaxLength(100)] public string AgentId { get; set; } = string.Empty;
    /// <summary>该 Token 被授权代表的唯一 server_node。旧数据允许为空，心跳按 AgentId 完成一次性绑定。</summary>
    public long? ServerNodeId { get; set; }
    [MaxLength(128)] public string TokenHash { get; set; } = string.Empty;
    [MaxLength(50)] public string? ServerRole { get; set; }
    public bool Enabled { get; set; } = true;
    public DateTime? ExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>audit_log 表（设计文档 15.4）。规则修改、预警确认/关闭、配置修改等审计。</summary>
[Table("audit_log")]
public class AuditLog
{
    [Key] public long Id { get; set; }
    [MaxLength(200)] public string Actor { get; set; } = string.Empty;
    [MaxLength(100)] public string Action { get; set; } = string.Empty;
    [MaxLength(50)] public string? ObjectType { get; set; }
    [MaxLength(100)] public string? ObjectId { get; set; }
    public string? Detail { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>ingest_batch 表（设计文档 8.3 / 13.1）。batch_id 幂等去重。</summary>
[Table("ingest_batch")]
public class IngestBatch
{
    [Key] public long Id { get; set; }
    [MaxLength(100)] public string BatchId { get; set; } = string.Empty;
    [MaxLength(100)] public string? AgentId { get; set; }
    public DateTime ReceivedAt { get; set; }
    public int RecordCount { get; set; }
}

/// <summary>
/// notification_setting 表（单行「DB 覆盖层」，仿 archive_storage_setting）。
/// 邮件通知的 SMTP/收件人/开关可在「通知设置」页在线编辑，覆盖 appsettings 的 Monitoring:Notification 默认；
/// 留空字段回退配置默认。Worker 每轮评估实时读取本表，改动即时生效、无需重启。
/// 密码存库但页面只读掩码、不回显（PUT 留空=保留原值）。
/// </summary>
[Table("notification_setting")]
public class NotificationSetting
{
    [Key] public long Id { get; set; }
    public bool? Enabled { get; set; }
    [MaxLength(200)] public string? SmtpHost { get; set; }
    public int? SmtpPort { get; set; }
    public bool? UseSsl { get; set; }
    [MaxLength(200)] public string? Username { get; set; }
    [MaxLength(500)] public string? Password { get; set; }       // 存库；GET 掩码、不回显
    [MaxLength(200)] public string? FromAddress { get; set; }
    [MaxLength(200)] public string? FromName { get; set; }
    [MaxLength(500)] public string? PlatformUrl { get; set; }
    public string? RecipientsJson { get; set; }                  // JSON 数组：[{email,displayName,minLevel,objectTypeFilter,escalateAfterMinutes}]
    [MaxLength(200)] public string? UpdatedBy { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

/// <summary>
/// notification_log 表：每封通知邮件的发送记录（含失败），逐收件人一行，用于审计与排查。
/// 由预警/事件/测试发送路径写入；按 sent_at 倒序查询。
/// </summary>
[Table("notification_log")]
public class NotificationLog
{
    [Key] public long Id { get; set; }
    public DateTime SentAt { get; set; }
    [MaxLength(20)] public string? Category { get; set; }   // Alert | Recovery | Event | Test | Digest
    [MaxLength(50)] public string? RuleCode { get; set; }
    [MaxLength(10)] public string? Level { get; set; }      // Red | Yellow
    [MaxLength(200)] public string? Recipient { get; set; }
    [MaxLength(300)] public string? Subject { get; set; }
    [MaxLength(50)] public string? ObjectType { get; set; }
    [MaxLength(200)] public string? ObjectName { get; set; }
    public bool Success { get; set; }
    [MaxLength(500)] public string? Error { get; set; }
}
