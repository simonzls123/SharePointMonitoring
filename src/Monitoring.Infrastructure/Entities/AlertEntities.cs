using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace Monitoring.Infrastructure.Entities;

/// <summary>alert_rule 表（设计文档 9.3 / 11.1）。扩展强类型阈值字段以承载内置规则。</summary>
[Table("alert_rule")]
public class AlertRule
{
    [Key] public long Id { get; set; }
    [MaxLength(100)] public string RuleCode { get; set; } = string.Empty;
    [MaxLength(200)] public string RuleName { get; set; } = string.Empty;
    [MaxLength(50)] public string ScopeType { get; set; } = string.Empty;
    [MaxLength(100)] public string MetricName { get; set; } = string.Empty;

    /// <summary>GreaterThan/GreaterOrEqual/LessThan/LessOrEqual。</summary>
    [MaxLength(30)] public string Comparison { get; set; } = "GreaterThan";
    public double? YellowThreshold { get; set; }
    public double? RedThreshold { get; set; }

    public string? YellowCondition { get; set; }
    public string? RedCondition { get; set; }
    public int DurationMinutes { get; set; }
    public int SilenceMinutes { get; set; } = 30;
    public int RecoveryPeriods { get; set; } = 3;
    [MaxLength(20)] public string? Unit { get; set; }
    public bool Enabled { get; set; } = true;
}

/// <summary>alert_event 表。含确认/解除时间戳用于 MTTA/MTTR 统计。</summary>
[Table("alert_event")]
public class AlertEvent
{
    [Key] public long Id { get; set; }
    public long RuleId { get; set; }
    [MaxLength(20)] public string AlertLevel { get; set; } = "Yellow";
    [MaxLength(50)] public string? ObjectType { get; set; }
    public long? ObjectId { get; set; }
    [MaxLength(500)] public string? ObjectName { get; set; }
    [MaxLength(200)] public string? CurrentValue { get; set; }
    [MaxLength(200)] public string? ThresholdValue { get; set; }
    public DateTime FirstTriggeredAt { get; set; }
    public DateTime LastTriggeredAt { get; set; }
    [MaxLength(30)] public string Status { get; set; } = "Open";
    [MaxLength(1000)] public string? Summary { get; set; }
    public string? Detail { get; set; }
    [MaxLength(500)] public string? AckComment { get; set; }
    [MaxLength(500)] public string? CloseReason { get; set; }

    /// <summary>首次确认时间（用于 MTTA：确认时长 = AckedAt - FirstTriggeredAt）。</summary>
    public DateTime? AckedAt { get; set; }
    /// <summary>自动解除时间（用于 MTTR：恢复时长 = ResolvedAt - FirstTriggeredAt）。</summary>
    public DateTime? ResolvedAt { get; set; }
    /// <summary>人工关闭时间。</summary>
    public DateTime? ClosedAt { get; set; }
}

/// <summary>
/// alert_runtime_state 表：预警状态机的逐 (规则,对象) 运行时状态（设计文档 11.3/11.4）。
/// 承载持续时间累计、静默去重、恢复确认所需的连续周期计数，使这些能力真正生效于 1 分钟评估循环。
/// </summary>
[Table("alert_runtime_state")]
public class AlertRuntimeStateEntity
{
    [Key] public long Id { get; set; }
    public long RuleId { get; set; }
    [MaxLength(50)] public string ObjectType { get; set; } = string.Empty;
    public long? ObjectId { get; set; }
    public int ConsecutiveBreachPeriods { get; set; }
    public int ConsecutiveNormalPeriods { get; set; }
    /// <summary>当前激活等级：Yellow/Red；null 表示无激活预警。</summary>
    [MaxLength(20)] public string? ActiveLevel { get; set; }
    [MaxLength(30)] public string Status { get; set; } = "Resolved";
    public DateTime? FirstTriggeredAt { get; set; }
    public DateTime? LastNotifiedAt { get; set; }
    /// <summary>本评估周期是否被触达（用于恢复扫描：未触达且仍激活的视为已恢复）。</summary>
    public DateTime? LastEvaluatedAt { get; set; }
}

/// <summary>
/// maintenance_window 表：计划维护窗口（设计文档运维：补丁/重启期间静默告警）。
/// 在时间段内、匹配范围的对象产生的预警会被静默（仍落库为 Suppressed，但不通知）。
/// </summary>
[Table("maintenance_window")]
public class MaintenanceWindow
{
    [Key] public long Id { get; set; }
    [MaxLength(200)] public string Name { get; set; } = string.Empty;
    /// <summary>范围对象类型：Server/DB/Site；为空表示全局。</summary>
    [MaxLength(50)] public string? ScopeObjectType { get; set; }
    /// <summary>范围对象 ID；为空且 ScopeObjectType 指定则匹配该类型全部；二者皆空为全局。</summary>
    public long? ScopeObjectId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    [MaxLength(200)] public string? CreatedBy { get; set; }
    [MaxLength(500)] public string? Reason { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>site_risk_score_daily 表。七个分项 + 总分 + 原因明细。</summary>
[Table("site_risk_score_daily")]
public class SiteRiskScoreDaily
{
    [Key] public long Id { get; set; }
    public DateTime ScoreDate { get; set; }
    public long SiteCollectionId { get; set; }
    [Precision(10, 2)] public decimal CapacityScore { get; set; }
    [Precision(10, 2)] public decimal GrowthScore { get; set; }
    [Precision(10, 2)] public decimal TrafficScore { get; set; }
    [Precision(10, 2)] public decimal SlowRequestScore { get; set; }
    [Precision(10, 2)] public decimal SqlPressureScore { get; set; }
    [Precision(10, 2)] public decimal OperationScore { get; set; }
    [Precision(10, 2)] public decimal GovernanceScore { get; set; }
    [Precision(10, 2)] public decimal TotalScore { get; set; }
    [MaxLength(100)] public string? Recommendation { get; set; }
    public string? ReasonJson { get; set; }
}
