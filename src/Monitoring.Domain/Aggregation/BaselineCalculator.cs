namespace Monitoring.Domain.Aggregation;

/// <summary>一条指标采样,带时间戳。</summary>
public readonly record struct MetricSample(DateTime SampledAtUtc, double Value);

/// <summary>「同时段基线」 - 按周几 + 小时聚合。</summary>
public readonly record struct TimeOfWeekBaseline(int DayOfWeek, int Hour, double Median, double P95, int SampleCount);

/// <summary>
/// 同时段基线计算(设计文档 21.1 BaselineCalculationJob)。
/// 文档预警规则中「IIS Current Connections > 同时段基线 2 倍」要求按 (周几, 小时) 聚合历史数据求中位数与 P95。
/// 30 天滚动窗口,每个 (day, hour) 桶至少 5 个样本才算有效基线。
/// </summary>
public sealed class BaselineCalculator
{
    public const int MinimumSamplesForBaseline = 5;

    /// <summary>对给定指标的所有样本聚合为 7*24=168 个时段基线。</summary>
    public IReadOnlyList<TimeOfWeekBaseline> Compute(IEnumerable<MetricSample> samples)
    {
        if (samples is null) return Array.Empty<TimeOfWeekBaseline>();

        var groups = samples
            .GroupBy(s => ((int)s.SampledAtUtc.DayOfWeek, s.SampledAtUtc.Hour))
            .Select(g =>
            {
                var sorted = g.Select(x => x.Value).OrderBy(v => v).ToArray();
                if (sorted.Length == 0) return new TimeOfWeekBaseline(g.Key.Item1, g.Key.Hour, 0, 0, 0);
                var median = sorted[sorted.Length / 2];
                var p95Idx = (int)Math.Ceiling(sorted.Length * 0.95) - 1;
                if (p95Idx < 0) p95Idx = 0;
                if (p95Idx >= sorted.Length) p95Idx = sorted.Length - 1;
                return new TimeOfWeekBaseline(g.Key.Item1, g.Key.Hour, median, sorted[p95Idx], sorted.Length);
            })
            .Where(b => b.SampleCount >= MinimumSamplesForBaseline)
            .ToList();

        return groups;
    }

    /// <summary>查找指定时刻 (周几+小时) 对应的基线。</summary>
    public TimeOfWeekBaseline? Lookup(IReadOnlyList<TimeOfWeekBaseline> baselines, DateTime momentUtc)
    {
        var dow = (int)momentUtc.DayOfWeek;
        var hour = momentUtc.Hour;
        foreach (var b in baselines)
        {
            if (b.DayOfWeek == dow && b.Hour == hour) return b;
        }
        return null;
    }

    /// <summary>判断当前值是否超过基线 N 倍。</summary>
    public bool ExceedsMultiple(double currentValue, TimeOfWeekBaseline baseline, double multiple)
    {
        if (baseline.Median <= 0 || baseline.SampleCount < MinimumSamplesForBaseline) return false;
        return currentValue > baseline.Median * multiple;
    }
}
