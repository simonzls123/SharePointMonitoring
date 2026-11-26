using Monitoring.Domain.Aggregation;

namespace Monitoring.Domain.Tests;

public class WaitDeltaCalculatorTests
{
    private readonly WaitDeltaCalculator _calc = new();

    [Fact]
    public void ComputeDeltas_FirstCollection_DeltaEqualsCurrent()
    {
        var current = new[] { new WaitStatsSample("PAGEIOLATCH_SH", 100, 5000, 200) };
        var deltas = _calc.ComputeDeltas(current, previous: null);

        Assert.Single(deltas);
        Assert.Equal(5000, deltas[0].WaitTimeMsDelta);
        Assert.False(deltas[0].ResetDetected);
    }

    [Fact]
    public void ComputeDeltas_Normal_SubtractsPrevious()
    {
        var current = new[] { new WaitStatsSample("WRITELOG", 150, 8000, 300) };
        var previous = new Dictionary<string, WaitStatsSample>
        {
            ["WRITELOG"] = new WaitStatsSample("WRITELOG", 100, 5000, 200)
        };

        var deltas = _calc.ComputeDeltas(current, previous);
        Assert.Equal(50, deltas[0].WaitingTasksDelta);
        Assert.Equal(3000, deltas[0].WaitTimeMsDelta);
        Assert.Equal(100, deltas[0].SignalWaitTimeMsDelta);
        Assert.False(deltas[0].ResetDetected);
    }

    [Fact]
    public void ComputeDeltas_Restart_DetectsResetAndUsesCurrent()
    {
        // 当前累计值小于上次 => SQL 重启/计数器重置
        var current = new[] { new WaitStatsSample("LCK_M_X", 10, 500, 20) };
        var previous = new Dictionary<string, WaitStatsSample>
        {
            ["LCK_M_X"] = new WaitStatsSample("LCK_M_X", 1000, 90000, 4000)
        };

        var deltas = _calc.ComputeDeltas(current, previous);
        Assert.True(deltas[0].ResetDetected);
        Assert.Equal(500, deltas[0].WaitTimeMsDelta); // 以当前值为增量
    }

    [Fact]
    public void DetectGlobalReset_WhenTotalDropped()
    {
        var current = new[]
        {
            new WaitStatsSample("A", 1, 100, 10),
            new WaitStatsSample("B", 1, 100, 10),
        };
        var previous = new Dictionary<string, WaitStatsSample>
        {
            ["A"] = new WaitStatsSample("A", 100, 50000, 1000),
            ["B"] = new WaitStatsSample("B", 100, 50000, 1000),
        };

        Assert.True(WaitDeltaCalculator.DetectGlobalReset(current, previous));
    }

    [Fact]
    public void TopByWaitTime_OrdersDescending()
    {
        var deltas = new[]
        {
            new WaitDeltaResult("A", 1, 100, 1, false),
            new WaitDeltaResult("B", 1, 9000, 1, false),
            new WaitDeltaResult("C", 1, 3000, 1, false),
        };

        var top = WaitDeltaCalculator.TopByWaitTime(deltas, 2);
        Assert.Equal("B", top[0].WaitType);
        Assert.Equal("C", top[1].WaitType);
    }
}
