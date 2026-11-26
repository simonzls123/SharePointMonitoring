using Archive.Core.Scheduling;

namespace Archive.Core.Tests;

/// <summary>
/// PRD v3 R6：执行窗口与单轮护栏（文件数/容量/时长）。
/// 关键不变量：窗口/护栏只能"少做"，不能"多做"；配置非法时按全天执行（避免凭空停摆）。
/// </summary>
public class SchedulingTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("全天")]
    [InlineData("00:00-24:00")]
    public void Window_EmptyOrAllDay_IsUnrestricted(string? text)
    {
        var w = ExecutionWindow.Parse(text);
        Assert.True(w.IsUnrestricted);
        Assert.True(w.IsOpen(new DateTime(2026, 9, 19, 3, 0, 0)));
        Assert.Equal(TimeSpan.Zero, w.TimeUntilNextOpen(new DateTime(2026, 9, 19, 3, 0, 0)));
    }

    [Theory]
    [InlineData("23:00", true)]     // 窗口内
    [InlineData("02:00", true)]     // 跨夜另一侧
    [InlineData("06:00", false)]    // 右开区间
    [InlineData("12:00", false)]
    public void Window_OvernightRange(string time, bool expected)
    {
        var w = ExecutionWindow.Parse("22:00-06:00");
        var now = DateTime.Today.Add(TimeSpan.Parse(time));
        Assert.Equal(expected, w.IsOpen(now));
    }

    [Theory]
    [InlineData("12:00", true)]
    [InlineData("13:00", false)]
    [InlineData("22:30", true)]
    [InlineData("07:00", false)]
    public void Window_MultipleRanges(string time, bool expected)
    {
        var w = ExecutionWindow.Parse("22:00-06:00,12:00-13:00");
        Assert.Equal(expected, w.IsOpen(DateTime.Today.Add(TimeSpan.Parse(time))));
    }

    [Fact]
    public void Window_TimeUntilNextOpen_ComputesForwardDelta()
    {
        var w = ExecutionWindow.Parse("22:00-06:00");
        var now = DateTime.Today.AddHours(7);          // 07:00 关闭，下一次 22:00
        Assert.Equal(TimeSpan.FromHours(15), w.TimeUntilNextOpen(now));
    }

    [Theory]
    [InlineData("99:00-06:00")]
    [InlineData("22到06")]
    [InlineData("22:00")]
    public void Window_InvalidConfig_FallsBackToUnrestricted_WithReason(string text)
    {
        var w = ExecutionWindow.Parse(text);
        Assert.True(w.IsUnrestricted);
        Assert.NotNull(w.ParseError);
    }

    [Fact]
    public void Budget_Unlimited_NeverExhausts()
    {
        var b = RunBudget.FromOptions(0, 0, 0);
        Assert.False(b.IsExhausted(1_000_000, long.MaxValue / 2, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow));
        Assert.Null(b.Explain(1_000_000, long.MaxValue / 2, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow));
    }

    [Fact]
    public void Budget_StopsOnFilesBytesAndMinutes()
    {
        var started = new DateTime(2026, 9, 19, 0, 0, 0, DateTimeKind.Utc);

        var byFiles = RunBudget.FromOptions(3, 0, 0);
        Assert.False(byFiles.IsExhausted(2, 0, started, started));
        Assert.True(byFiles.IsExhausted(3, 0, started, started));
        Assert.Contains("文件数上限", byFiles.Explain(3, 0, started, started));

        var byBytes = RunBudget.FromOptions(0, 1000, 0);
        Assert.False(byBytes.IsExhausted(0, 999, started, started));
        Assert.True(byBytes.IsExhausted(0, 1000, started, started));
        Assert.Contains("容量上限", byBytes.Explain(0, 1000, started, started));

        var byMinutes = RunBudget.FromOptions(0, 0, 60);
        Assert.False(byMinutes.IsExhausted(0, 0, started, started.AddMinutes(59)));
        Assert.True(byMinutes.IsExhausted(0, 0, started, started.AddMinutes(60)));
        Assert.Contains("时长上限", byMinutes.Explain(0, 0, started, started.AddMinutes(60)));
    }
}
