namespace Monitoring.Domain.Aggregation;

/// <summary>某一天的容量快照点（用于增长预测）。</summary>
public readonly record struct SizeSnapshot(DateTime Date, long SizeBytes, bool IsAnomaly = false);

/// <summary>增长预测结果。对应 content_db_daily_snapshot 的 growth_30d_bytes / projected_90d_bytes。</summary>
public readonly record struct GrowthForecastResult(
    long GrowthBytes,
    double DailyAvgGrowthBytes,
    long ProjectedBytes,
    int SpanDays,
    int HorizonDays,
    bool BaselineInsufficient,
    double DailySlopeBytes = 0,
    long ProjectedLowerBytes = 0,
    long ProjectedUpperBytes = 0);

/// <summary>
/// Content DB / Site 容量增长预测。对应设计文档 10.3。
/// growth = current - baseline；daily_avg = growth / spanDays；
/// projected = current + max(0, daily_avg * horizon)。
/// 历史不足 7 天标记基线不足；增长为负时预测不低于当前容量；异常日期可排除。
/// </summary>
public sealed class GrowthForecaster
{
    public const int DefaultHorizonDays = 90;
    private const int MinBaselineDays = 7;

    public GrowthForecastResult Forecast(long currentBytes, long baselineBytes, int spanDays, int horizonDays = DefaultHorizonDays)
    {
        if (spanDays <= 0)
        {
            // 无有效跨度：无法预测增长，预测维持当前容量
            return new GrowthForecastResult(0, 0, currentBytes, 0, horizonDays, BaselineInsufficient: true);
        }

        var growth = currentBytes - baselineBytes;
        var daily = (double)growth / spanDays;
        var projectedDelta = daily > 0 ? daily * horizonDays : 0d;
        var projected = currentBytes + (long)Math.Round(projectedDelta);

        // 增长为负时预测不低于当前容量
        if (projected < currentBytes) projected = currentBytes;

        return new GrowthForecastResult(
            growth,
            daily,
            projected,
            spanDays,
            horizonDays,
            BaselineInsufficient: spanDays < MinBaselineDays);
    }

    /// <summary>
    /// 从历史快照序列预测。排除标记为异常（迁移/清理）的点，取最早与最新点计算跨度。
    /// </summary>
    public GrowthForecastResult ForecastFromSnapshots(IReadOnlyList<SizeSnapshot> snapshots, int horizonDays = DefaultHorizonDays)
    {
        if (snapshots is null || snapshots.Count == 0)
            return new GrowthForecastResult(0, 0, 0, 0, horizonDays, BaselineInsufficient: true);

        var valid = snapshots.Where(s => !s.IsAnomaly).OrderBy(s => s.Date).ToList();
        if (valid.Count == 0)
            return new GrowthForecastResult(0, 0, 0, 0, horizonDays, BaselineInsufficient: true);

        var earliest = valid[0];
        var latest = valid[^1];
        var spanDays = (int)Math.Round((latest.Date.Date - earliest.Date.Date).TotalDays);

        if (spanDays <= 0)
            return new GrowthForecastResult(0, 0, latest.SizeBytes, 0, horizonDays, BaselineInsufficient: true);

        return Forecast(latest.SizeBytes, earliest.SizeBytes, spanDays, horizonDays);
    }

    /// <summary>
    /// 最小二乘线性回归预测（用全序列拟合趋势，抗单点噪声，优于两点斜率法）。
    /// 用残差标准差给出 ±1σ 的预测置信带；点数不足时回退到两点法。
    /// </summary>
    public GrowthForecastResult ForecastLinear(IReadOnlyList<SizeSnapshot> snapshots, int horizonDays = DefaultHorizonDays)
    {
        if (snapshots is null) return new GrowthForecastResult(0, 0, 0, 0, horizonDays, BaselineInsufficient: true);
        var valid = snapshots.Where(s => !s.IsAnomaly).OrderBy(s => s.Date).ToList();
        if (valid.Count < 3) return ForecastFromSnapshots(snapshots, horizonDays); // 点太少，回退两点法

        var t0 = valid[0].Date.Date;
        var xs = valid.Select(s => (s.Date.Date - t0).TotalDays).ToArray();
        var ys = valid.Select(s => (double)s.SizeBytes).ToArray();
        var n = xs.Length;
        var meanX = xs.Average();
        var meanY = ys.Average();
        var sxx = xs.Sum(x => (x - meanX) * (x - meanX));
        if (sxx <= 0) return ForecastFromSnapshots(snapshots, horizonDays);

        var sxy = 0d;
        for (var i = 0; i < n; i++) sxy += (xs[i] - meanX) * (ys[i] - meanY);
        var slope = sxy / sxx;                 // 字节/天
        var intercept = meanY - slope * meanX;

        // 残差标准差 → 预测不确定性
        var sse = 0d;
        for (var i = 0; i < n; i++) { var pred = intercept + slope * xs[i]; sse += (ys[i] - pred) * (ys[i] - pred); }
        var residualStd = n > 2 ? Math.Sqrt(sse / (n - 2)) : 0d;

        var latest = valid[^1];
        var spanDays = (int)Math.Round(xs[^1]);
        var lastX = xs[^1];
        var projected = (long)Math.Round(intercept + slope * (lastX + horizonDays));
        if (projected < latest.SizeBytes && slope <= 0) projected = latest.SizeBytes; // 不增长时不低于当前

        var band = (long)Math.Round(residualStd);
        var growth = latest.SizeBytes - (long)Math.Round(intercept + slope * xs[0]);

        return new GrowthForecastResult(
            growth, slope, projected, spanDays, horizonDays,
            BaselineInsufficient: spanDays < MinBaselineDays,
            DailySlopeBytes: slope,
            ProjectedLowerBytes: Math.Max(latest.SizeBytes, projected - band),
            ProjectedUpperBytes: projected + band);
    }

    /// <summary>
    /// 按当前容量与日增长估算还有多少天触及阈值（如 200GB 红线）。
    /// 不增长或已超限返回 null。
    /// </summary>
    public static int? DaysToReach(long currentBytes, double dailyGrowthBytes, long thresholdBytes)
    {
        if (currentBytes >= thresholdBytes) return 0;
        if (dailyGrowthBytes <= 0) return null;
        var days = (thresholdBytes - currentBytes) / dailyGrowthBytes;
        if (double.IsInfinity(days) || days > 36500) return null; // 超过 100 年视为不会触及
        return (int)Math.Ceiling(days);
    }
}
