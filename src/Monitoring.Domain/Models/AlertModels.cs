using Monitoring.Domain.Enums;

namespace Monitoring.Domain.Models;

/// <summary>阈值比较方向。> 类用于容量/连接/延迟，&lt; 类用于磁盘/内存剩余。</summary>
public enum ThresholdComparison
{
    GreaterThan,
    GreaterOrEqual,
    LessThan,
    LessOrEqual
}

/// <summary>预警决策结果。</summary>
public enum AlertDecision
{
    /// <summary>正常，无活动预警。</summary>
    NoChange,

    /// <summary>已突破阈值但未达到持续时间，暂不触发。</summary>
    Pending,

    /// <summary>新触发或等级变化，需要通知。</summary>
    Triggered,

    /// <summary>同等级持续且静默期已满，再次通知。</summary>
    ReNotified,

    /// <summary>同等级持续但处于静默期，不通知。</summary>
    Suppressed,

    /// <summary>指标恢复，预警解除。</summary>
    Resolved
}

/// <summary>
/// 预警规则定义。对应设计文档 11.1 / alert_rule 表。
/// 用强类型阈值表达「yellow/red 条件」，避免运行时解析任意表达式。
/// </summary>
public sealed class AlertRuleDefinition
{
    public string RuleCode { get; init; } = string.Empty;
    public string RuleName { get; init; } = string.Empty;

    /// <summary>对象范围：Server、Site、DB、WebApp。</summary>
    public string ScopeType { get; init; } = string.Empty;

    /// <summary>指标名称，对应聚合指标字段。</summary>
    public string MetricName { get; init; } = string.Empty;

    public ThresholdComparison Comparison { get; init; } = ThresholdComparison.GreaterThan;

    public double? YellowThreshold { get; init; }
    public double? RedThreshold { get; init; }

    /// <summary>持续时间（分钟），等价于连续评估周期数（评估周期 1 分钟）。0 表示出现即触发。</summary>
    public int DurationMinutes { get; init; }

    /// <summary>静默周期（分钟），同等级在此期间不重复通知。</summary>
    public int SilenceMinutes { get; init; } = 30;

    /// <summary>恢复确认周期数，连续 N 个周期低于黄色阈值才解除（11.4，默认 3）。</summary>
    public int RecoveryPeriods { get; init; } = 3;

    public bool Enabled { get; init; } = true;

    /// <summary>规则单位（用于展示，如 ms、%、GB、count）。</summary>
    public string Unit { get; init; } = string.Empty;
}

/// <summary>
/// 某个 (规则, 对象) 的运行时状态，用于持续时间、静默与恢复判定。
/// 由调用方（Worker）按对象持久化或缓存。
/// </summary>
public sealed class AlertRuntimeState
{
    public int ConsecutiveBreachPeriods { get; set; }
    public int ConsecutiveNormalPeriods { get; set; }

    /// <summary>当前已激活的预警等级；null 表示无激活预警。</summary>
    public AlertLevel? ActiveLevel { get; set; }

    public AlertStatus Status { get; set; } = AlertStatus.Resolved;
    public DateTime? FirstTriggeredUtc { get; set; }
    public DateTime? LastNotifiedUtc { get; set; }
}

/// <summary>预警评估输出。</summary>
public sealed record AlertEvaluationResult(
    AlertDecision Decision,
    AlertLevel? Level,
    bool ShouldNotify);
