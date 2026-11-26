using System;

namespace Archive.Core.Access
{
    /// <summary>
    /// 访问热度条件判定（PRD v3 R2/R3）。核心规则：
    ///  - 未配置访问条件 → Match（不影响其他条件）；
    ///  - **可信起点缺失或晚于所需窗口 → InsufficientData**（按"不自动归档"处理，绝不能把"没数据"当成"没访问"）；
    ///  - 可信窗口内无任何记录 → 视为未访问（NeverAccessedOnly / LastAccessDays 均命中）；
    ///  - 有记录时按"最近访问时间"和"窗口内次数上限"判定。
    /// </summary>
    public static class AccessConditionEvaluator
    {
        public static AccessDecision Evaluate(AccessConditionSpec spec, DocAccessSummary? summary,
            DateTime nowUtc, DateTime? trustedSinceUtc)
        {
            if (spec == null || !spec.HasAny) return AccessDecision.Match("未配置访问条件");

            var windowDays = spec.EffectiveWindowDays;
            var windowStart = nowUtc.AddDays(-windowDays);

            if (!trustedSinceUtc.HasValue)
                return AccessDecision.Insufficient("无访问数据可信起点（站点审计未开启且无 IIS 日志），无法判断访问热度");
            if (trustedSinceUtc.Value > windowStart)
                return AccessDecision.Insufficient(
                    $"访问数据自 {trustedSinceUtc.Value:yyyy-MM-dd} 起可信，不足以判断 {windowDays} 天窗口");

            // 可信窗口内没有任何访问记录 = 未访问过
            if (summary == null || summary.LastAccessUtc == null)
            {
                if (spec.NeverAccessedOnly) return AccessDecision.Match("从未访问（可信窗口内无记录）");
                if (spec.LastAccessDays is int d1) return AccessDecision.Match($"超过 {d1} 天未访问（无访问记录）");
                if (spec.MaxAccessCountInWindow is int m1 && m1 >= 0) return AccessDecision.Match($"{windowDays} 天内访问 0 次");
                return AccessDecision.Match("无访问记录");
            }

            if (spec.NeverAccessedOnly)
                return AccessDecision.NoMatch($"存在访问记录（最近 {summary.LastAccessUtc:yyyy-MM-dd}）");

            if (spec.LastAccessDays is int days)
            {
                var idle = (nowUtc - summary.LastAccessUtc.Value).TotalDays;
                if (idle < days)
                    return AccessDecision.NoMatch($"最近 {days} 天内有访问（{summary.LastAccessUtc:yyyy-MM-dd}，{idle:F1} 天前）");
            }

            if (spec.MaxAccessCountInWindow is int max)
            {
                var count = summary.CountForWindow(windowDays);
                if (count > max) return AccessDecision.NoMatch($"{windowDays} 天内访问 {count} 次，超过上限 {max}");
            }

            return AccessDecision.Match("满足访问热度条件");
        }
    }
}
