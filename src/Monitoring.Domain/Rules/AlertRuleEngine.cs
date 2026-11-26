using Monitoring.Domain.Enums;
using Monitoring.Domain.Models;

namespace Monitoring.Domain.Rules;

/// <summary>
/// 预警规则引擎。对应设计文档 11。
/// 职责：阈值判定（黄/红）、持续时间判定、静默去重（11.3）、恢复确认（11.4）。
/// 评估为纯函数：给定规则、当前指标值、当前时间与运行时状态，输出决策并更新状态。
/// </summary>
public sealed class AlertRuleEngine
{
    /// <summary>仅按阈值判定等级，不考虑持续时间。null 表示正常。红色优先于黄色。</summary>
    public AlertLevel? EvaluateLevel(AlertRuleDefinition rule, double value)
    {
        if (rule.RedThreshold is double red && Breach(value, red, rule.Comparison))
            return AlertLevel.Red;
        if (rule.YellowThreshold is double yellow && Breach(value, yellow, rule.Comparison))
            return AlertLevel.Yellow;
        return null;
    }

    /// <summary>完整评估：阈值 + 状态机。会就地更新 state。</summary>
    public AlertEvaluationResult Evaluate(AlertRuleDefinition rule, double value, DateTime nowUtc, AlertRuntimeState state)
    {
        var breach = EvaluateLevel(rule, value);
        return Update(rule, breach, nowUtc, state);
    }

    /// <summary>
    /// 仅状态机推进（持续时间 / 静默 / 恢复确认）。给定预计算的突破等级，更新运行时状态并产出决策。
    /// 供 Worker 主链路按预计算等级（含基线倍数类）复用，而无需重新走阈值判定。
    /// </summary>
    public AlertEvaluationResult Update(AlertRuleDefinition rule, AlertLevel? breach, DateTime nowUtc, AlertRuntimeState state)
    {
        var durationPeriods = Math.Max(1, rule.DurationMinutes);

        if (breach is null)
        {
            state.ConsecutiveBreachPeriods = 0;

            if (state.ActiveLevel is not null)
            {
                state.ConsecutiveNormalPeriods++;
                if (state.ConsecutiveNormalPeriods >= rule.RecoveryPeriods)
                {
                    state.ActiveLevel = null;
                    state.Status = AlertStatus.Resolved;
                    state.FirstTriggeredUtc = null;
                    state.LastNotifiedUtc = null;
                    return new AlertEvaluationResult(AlertDecision.Resolved, null, false);
                }
                // 突破已消失但未达到恢复确认周期，保持激活、等待确认
                return new AlertEvaluationResult(AlertDecision.NoChange, state.ActiveLevel, false);
            }

            state.ConsecutiveNormalPeriods = 0;
            return new AlertEvaluationResult(AlertDecision.NoChange, null, false);
        }

        var level = breach.Value;
        state.ConsecutiveNormalPeriods = 0;
        state.ConsecutiveBreachPeriods++;

        // 持续时间未满足，暂不正式触发
        if (state.ConsecutiveBreachPeriods < durationPeriods)
            return new AlertEvaluationResult(AlertDecision.Pending, level, false);

        // 新触发或等级变化（含升级 Yellow->Red 与降级 Red->Yellow）
        if (state.ActiveLevel != level)
        {
            state.ActiveLevel = level;
            state.Status = AlertStatus.Open;
            state.FirstTriggeredUtc ??= nowUtc;
            state.LastNotifiedUtc = nowUtc;
            return new AlertEvaluationResult(AlertDecision.Triggered, level, true);
        }

        // 同等级持续：静默去重
        var silence = TimeSpan.FromMinutes(rule.SilenceMinutes);
        if (state.LastNotifiedUtc is null || state.LastNotifiedUtc.Value + silence <= nowUtc)
        {
            state.LastNotifiedUtc = nowUtc;
            state.Status = AlertStatus.Open;
            return new AlertEvaluationResult(AlertDecision.ReNotified, level, true);
        }

        state.Status = AlertStatus.Suppressed;
        return new AlertEvaluationResult(AlertDecision.Suppressed, level, false);
    }

    internal static bool Breach(double value, double threshold, ThresholdComparison comparison) => comparison switch
    {
        ThresholdComparison.GreaterThan => value > threshold,
        ThresholdComparison.GreaterOrEqual => value >= threshold,
        ThresholdComparison.LessThan => value < threshold,
        ThresholdComparison.LessOrEqual => value <= threshold,
        _ => false
    };
}
