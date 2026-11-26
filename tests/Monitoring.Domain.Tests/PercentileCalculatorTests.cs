using Monitoring.Domain.Aggregation;
using Monitoring.Domain.Enums;

namespace Monitoring.Domain.Tests;

public class PercentileCalculatorTests
{
    private readonly PercentileCalculator _calc = new();

    [Fact]
    public void Compute_NearestRank_For1To100()
    {
        var samples = Enumerable.Range(1, 100).ToList();
        var r = _calc.Compute(samples);

        // nearest-rank: P95 = ceil(100*0.95)=95 -> 第95个值=95；P99 -> 99
        Assert.Equal(95, r.P95Ms);
        Assert.Equal(99, r.P99Ms);
        Assert.Equal(100, r.MaxMs);
        Assert.Equal(50.5, r.AvgMs);
        Assert.Equal(100, r.Count);
        Assert.Equal(PercentileQuality.Exact, r.Quality);
    }

    [Fact]
    public void Compute_SingleValue()
    {
        var r = _calc.Compute(new[] { 1500 });
        Assert.Equal(1500, r.P95Ms);
        Assert.Equal(1500, r.P99Ms);
        Assert.Equal(1500, r.MaxMs);
        Assert.Equal(1500, r.AvgMs);
    }

    [Fact]
    public void Compute_Empty_ReturnsZero()
    {
        var r = _calc.Compute(Array.Empty<int>());
        Assert.Equal(0, r.Count);
        Assert.Equal(0, r.P95Ms);
    }

    [Fact]
    public void Compute_Unsorted_StillCorrect()
    {
        var r = _calc.Compute(new[] { 100, 1, 50, 9, 2 });
        // 排序 1,2,9,50,100；P95 rank=ceil(5*0.95)=5 -> 100
        Assert.Equal(100, r.P95Ms);
        Assert.Equal(100, r.MaxMs);
    }

    [Fact]
    public void Compute_AboveThreshold_MarksApproximate()
    {
        var samples = Enumerable.Repeat(1000, 11).ToList();
        var r = _calc.Compute(samples, approximateThreshold: 10);
        Assert.Equal(PercentileQuality.Approximate, r.Quality);
        // 近似路径 avg/max 仍精确
        Assert.Equal(1000, r.MaxMs);
        Assert.Equal(1000, r.AvgMs);
    }

    [Fact]
    public void ValueAtRank_ClampsBounds()
    {
        var sorted = new[] { 10, 20, 30 };
        Assert.Equal(10, PercentileCalculator.ValueAtRank(sorted, 0.0));
        Assert.Equal(30, PercentileCalculator.ValueAtRank(sorted, 1.0));
    }
}
