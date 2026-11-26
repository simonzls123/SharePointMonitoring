using Monitoring.Domain.Aggregation;

namespace Monitoring.Domain.Tests;

public class GrowthForecasterTests
{
    private const long GB = 1024L * 1024 * 1024;
    private readonly GrowthForecaster _forecaster = new();

    [Fact]
    public void Forecast_LinearGrowth_Projects90Days()
    {
        // 30 天增长 30GB => 日均 1GB => 90 天预测 = 130 + 90 = 220GB
        var r = _forecaster.Forecast(currentBytes: 130 * GB, baselineBytes: 100 * GB, spanDays: 30, horizonDays: 90);

        Assert.Equal(30 * GB, r.GrowthBytes);
        Assert.Equal((double)GB, r.DailyAvgGrowthBytes, 1e6);
        Assert.Equal(220 * GB, r.ProjectedBytes);
        Assert.False(r.BaselineInsufficient);
    }

    [Fact]
    public void Forecast_NegativeGrowth_NotBelowCurrent()
    {
        var r = _forecaster.Forecast(currentBytes: 90 * GB, baselineBytes: 100 * GB, spanDays: 30);
        Assert.Equal(90 * GB, r.ProjectedBytes); // 预测不低于当前容量
    }

    [Fact]
    public void Forecast_InsufficientBaseline_Flagged()
    {
        var r = _forecaster.Forecast(currentBytes: 110 * GB, baselineBytes: 100 * GB, spanDays: 5);
        Assert.True(r.BaselineInsufficient);
    }

    [Fact]
    public void Forecast_ZeroSpan_ReturnsCurrent()
    {
        var r = _forecaster.Forecast(currentBytes: 100 * GB, baselineBytes: 100 * GB, spanDays: 0);
        Assert.True(r.BaselineInsufficient);
        Assert.Equal(100 * GB, r.ProjectedBytes);
    }

    [Fact]
    public void ForecastFromSnapshots_UsesEarliestAndLatest()
    {
        var baseDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var snapshots = new[]
        {
            new SizeSnapshot(baseDate, 100 * GB),
            new SizeSnapshot(baseDate.AddDays(15), 115 * GB),
            new SizeSnapshot(baseDate.AddDays(30), 130 * GB),
        };

        var r = _forecaster.ForecastFromSnapshots(snapshots, horizonDays: 90);
        Assert.Equal(30, r.SpanDays);
        Assert.Equal(220 * GB, r.ProjectedBytes);
    }

    [Fact]
    public void ForecastFromSnapshots_ExcludesAnomalies()
    {
        var baseDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var snapshots = new[]
        {
            new SizeSnapshot(baseDate, 100 * GB),
            new SizeSnapshot(baseDate.AddDays(10), 5 * GB, IsAnomaly: true), // 迁移/清理，应被排除
            new SizeSnapshot(baseDate.AddDays(30), 130 * GB),
        };

        var r = _forecaster.ForecastFromSnapshots(snapshots);
        Assert.Equal(30 * GB, r.GrowthBytes);
    }

    [Fact]
    public void ForecastLinear_FitsTrendOverNoisySeries()
    {
        // 含噪声但整体日均 ~1GB 的序列，线性回归应给出接近 1GB/天的斜率
        var baseDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var snaps = new List<SizeSnapshot>();
        for (var d = 0; d <= 30; d++)
        {
            var noise = (d % 3 - 1) * (long)(0.3 * GB); // ±0.3GB 抖动
            snaps.Add(new SizeSnapshot(baseDate.AddDays(d), 100 * GB + d * GB + noise));
        }
        var r = _forecaster.ForecastLinear(snaps, horizonDays: 90);

        Assert.InRange(r.DailySlopeBytes, 0.85 * GB, 1.15 * GB);
        Assert.True(r.ProjectedUpperBytes >= r.ProjectedBytes);
        Assert.True(r.ProjectedLowerBytes <= r.ProjectedBytes);
    }

    [Fact]
    public void DaysToReach_EstimatesTimeToThreshold()
    {
        // 当前 130GB，日增 1GB，到 200GB 约 70 天
        Assert.Equal(70, GrowthForecaster.DaysToReach(130 * GB, GB, 200 * GB));
        // 已超限 => 0
        Assert.Equal(0, GrowthForecaster.DaysToReach(210 * GB, GB, 200 * GB));
        // 不增长 => null
        Assert.Null(GrowthForecaster.DaysToReach(130 * GB, 0, 200 * GB));
    }
}
